using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Lab.Accounts.Application;

namespace Lab.Accounts.Infrastructure;

/// <summary>
/// KYC documents in their own bucket of the same S3-compatible store that holds statement exports. The bucket is separate because its
/// lifecycle is different: an export expires after days, while a KYC document stays. No lifecycle rule aborts the multipart uploads left
/// incomplete, because MinIO refuses AbortIncompleteMultipartUpload; the KYC worker aborts them when it expires their row. Like the export
/// store, the writer talks to ObjectStore:Endpoint and the signer signs for ObjectStore:PublicEndpoint.
/// </summary>
public sealed class S3KycObjectStore : IKycObjectStore, IDisposable
{
    private readonly ObjectStoreOptions _options;
    private readonly AmazonS3Client _writer;
    private readonly AmazonS3Client _signer;
    private readonly Protocol _publicProtocol;
    private Task? _bucket;

    public S3KycObjectStore(ObjectStoreOptions options)
    {
        _options = options;
        var credentials = new BasicAWSCredentials(options.AccessKey, options.SecretKey);
        _writer = new AmazonS3Client(credentials, S3ExportObjectStore.Config(options.Endpoint, options.Region));
        _signer = new AmazonS3Client(credentials, S3ExportObjectStore.Config(options.PublicEndpoint, options.Region));
        _publicProtocol = options.PublicEndpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? Protocol.HTTP : Protocol.HTTPS;
    }

    public bool Available => true;

    public Task PrepareAsync(CancellationToken ct) => CreateBucketAsync(ct);

    /// <summary>
    /// The bucket is created on the first upload as well, because an API replica that runs no worker never calls
    /// <see cref="PrepareAsync"/>. A failed attempt is retried on the next upload.
    /// </summary>
    private Task BucketReadyAsync()
    {
        var bucket = _bucket;
        if (bucket is null || bucket.IsFaulted || bucket.IsCanceled)
        {
            _bucket = bucket = CreateBucketAsync(CancellationToken.None);
        }

        return bucket;
    }

    private async Task CreateBucketAsync(CancellationToken ct)
    {
        try
        {
            await _writer.PutBucketAsync(new PutBucketRequest { BucketName = _options.Bucket }, ct);
        }
        catch (AmazonS3Exception e) when (e.ErrorCode is "BucketAlreadyOwnedByYou" or "BucketAlreadyExists")
        {
        }
    }

    public async Task<string> StartMultipartAsync(string key, string contentType, CancellationToken ct)
    {
        await BucketReadyAsync();
        var response = await _writer.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest
        {
            BucketName = _options.Bucket,
            Key = key,
            ContentType = contentType,
        }, ct);
        return response.UploadId;
    }

    public Uri PresignPart(string key, string uploadId, int partNumber, long size, TimeSpan ttl)
    {
        var request = new GetPreSignedUrlRequest
        {
            BucketName = _options.Bucket,
            Key = key,
            Verb = HttpVerb.PUT,
            UploadId = uploadId,
            PartNumber = partNumber,
            Expires = DateTime.UtcNow.Add(ttl),
            Protocol = _publicProtocol,
        };
        request.Headers.ContentLength = size;
        return new Uri(_signer.GetPreSignedURL(request));
    }

    public async Task DeleteAsync(string key, CancellationToken ct)
    {
        try
        {
            await _writer.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _options.Bucket, Key = key }, ct);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
        }
    }

    /// <summary>
    /// Asks with the key as the prefix and keeps only exact matches. MinIO answers a listing only for an exact object key: a prefix that is
    /// not a whole key came back empty while uploads were still open.
    /// </summary>
    public async Task<IReadOnlyList<KycOpenUpload>> ListOpenUploadsAsync(string key, CancellationToken ct)
    {
        var uploads = new List<KycOpenUpload>();
        string? keyMarker = null;
        string? uploadMarker = null;
        while (true)
        {
            var page = await _writer.ListMultipartUploadsAsync(new ListMultipartUploadsRequest
            {
                BucketName = _options.Bucket,
                Prefix = key,
                KeyMarker = keyMarker,
                UploadIdMarker = uploadMarker,
            }, ct);
            uploads.AddRange((page.MultipartUploads ?? []).Where(u => u.Key == key).Select(u => new KycOpenUpload(u.Key, u.UploadId)));
            if (page.IsTruncated != true)
            {
                break;
            }

            keyMarker = page.NextKeyMarker;
            uploadMarker = page.NextUploadIdMarker;
        }

        return uploads;
    }

    public async Task<IReadOnlyList<KycUploadedPart>?> ListPartsAsync(string key, string uploadId, CancellationToken ct)
    {
        var parts = new List<KycUploadedPart>();
        int? marker = null;
        try
        {
            while (true)
            {
                var page = await _writer.ListPartsAsync(new ListPartsRequest
                {
                    BucketName = _options.Bucket,
                    Key = key,
                    UploadId = uploadId,
                    PartNumberMarker = marker?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                }, ct);
                parts.AddRange((page.Parts ?? []).Select(p => new KycUploadedPart(p.PartNumber ?? 0, p.ETag, p.Size ?? 0)));
                if (page.IsTruncated != true || page.NextPartNumberMarker is not { } next)
                {
                    break;
                }

                marker = next;
            }
        }
        catch (AmazonS3Exception e) when (e.ErrorCode == "NoSuchUpload" || e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return parts.OrderBy(p => p.PartNumber).ToList();
    }

    public async Task<bool> CompleteMultipartAsync(string key, string uploadId, IReadOnlyList<KycUploadedPart> parts, CancellationToken ct)
    {
        try
        {
            await _writer.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
            {
                BucketName = _options.Bucket,
                Key = key,
                UploadId = uploadId,
                PartETags = parts.Select(p => new PartETag(p.PartNumber, p.ETag)).ToList(),
            }, ct);
            return true;
        }
        catch (AmazonS3Exception e) when (e.ErrorCode == "NoSuchUpload" || e.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public async Task AbortMultipartAsync(string key, string uploadId, CancellationToken ct)
    {
        try
        {
            await _writer.AbortMultipartUploadAsync(new AbortMultipartUploadRequest { BucketName = _options.Bucket, Key = key, UploadId = uploadId }, ct);
        }
        catch (AmazonS3Exception e) when (e.ErrorCode == "NoSuchUpload" || e.StatusCode == HttpStatusCode.NotFound)
        {
        }
    }

    public async Task<long?> SizeAsync(string key, CancellationToken ct)
    {
        try
        {
            var head = await _writer.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = _options.Bucket, Key = key }, ct);
            return head.ContentLength;
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<byte[]> ReadPrefixAsync(string key, int bytes, CancellationToken ct)
    {
        using var response = await _writer.GetObjectAsync(new GetObjectRequest
        {
            BucketName = _options.Bucket,
            Key = key,
            ByteRange = new ByteRange(0, bytes - 1),
        }, ct);
        using var buffer = new MemoryStream();
        await response.ResponseStream.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }

    public Uri PresignGet(string key, string fileName, string contentType, TimeSpan ttl)
    {
        var request = new GetPreSignedUrlRequest
        {
            BucketName = _options.Bucket,
            Key = key,
            Verb = HttpVerb.GET,
            Expires = DateTime.UtcNow.Add(ttl),
            Protocol = _publicProtocol,
        };
        request.ResponseHeaderOverrides.ContentDisposition = $"attachment; filename=\"{fileName}\"";
        request.ResponseHeaderOverrides.ContentType = contentType;
        return new Uri(_signer.GetPreSignedURL(request));
    }

    public void Dispose()
    {
        _writer.Dispose();
        _signer.Dispose();
    }
}

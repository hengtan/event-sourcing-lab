using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Lab.Accounts.Application;

namespace Lab.Accounts.Infrastructure;

/// <summary>
/// KYC documents in their own bucket of the same S3-compatible store that holds statement exports. The bucket is separate because its
/// lifecycle is different: an export expires after days, while a KYC document stays, and only the multipart uploads left incomplete are
/// aborted. Like the export store, the writer talks to ObjectStore:Endpoint and the signer signs for ObjectStore:PublicEndpoint.
/// </summary>
public sealed class S3KycObjectStore : IKycObjectStore, IDisposable
{
    public const string LifecycleRuleId = "abort-incomplete-kyc-uploads";

    private readonly ObjectStoreOptions _options;
    private readonly AmazonS3Client _writer;
    private readonly AmazonS3Client _signer;
    private readonly Protocol _publicProtocol;

    public S3KycObjectStore(ObjectStoreOptions options)
    {
        _options = options;
        var credentials = new BasicAWSCredentials(options.AccessKey, options.SecretKey);
        _writer = new AmazonS3Client(credentials, S3ExportObjectStore.Config(options.Endpoint, options.Region));
        _signer = new AmazonS3Client(credentials, S3ExportObjectStore.Config(options.PublicEndpoint, options.Region));
        _publicProtocol = options.PublicEndpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? Protocol.HTTP : Protocol.HTTPS;
    }

    public bool Available => true;

    public async Task PrepareAsync(int abortIncompleteAfterDays, CancellationToken ct)
    {
        try
        {
            await _writer.PutBucketAsync(new PutBucketRequest { BucketName = _options.Bucket }, ct);
        }
        catch (AmazonS3Exception e) when (e.ErrorCode is "BucketAlreadyOwnedByYou" or "BucketAlreadyExists")
        {
        }

        await _writer.PutLifecycleConfigurationAsync(new PutLifecycleConfigurationRequest
        {
            BucketName = _options.Bucket,
            Configuration = new LifecycleConfiguration
            {
                Rules =
                [
                    new LifecycleRule
                    {
                        Id = LifecycleRuleId,
                        Status = LifecycleRuleStatus.Enabled,
                        Filter = new LifecycleFilter { LifecycleFilterPredicate = new LifecyclePrefixPredicate { Prefix = KycDocuments.KeyPrefix } },
                        AbortIncompleteMultipartUpload = new LifecycleRuleAbortIncompleteMultipartUpload { DaysAfterInitiation = abortIncompleteAfterDays },
                    },
                ],
            },
        }, ct);
    }

    public async Task<string> StartMultipartAsync(string key, string contentType, CancellationToken ct)
    {
        var response = await _writer.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest
        {
            BucketName = _options.Bucket,
            Key = key,
            ContentType = contentType,
        }, ct);
        return response.UploadId;
    }

    public Uri PresignPart(string key, string uploadId, int partNumber, TimeSpan ttl) =>
        new(_signer.GetPreSignedURL(new GetPreSignedUrlRequest
        {
            BucketName = _options.Bucket,
            Key = key,
            Verb = HttpVerb.PUT,
            UploadId = uploadId,
            PartNumber = partNumber,
            Expires = DateTime.UtcNow.Add(ttl),
            Protocol = _publicProtocol,
        }));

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

using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Lab.Accounts.Application;

namespace Lab.Accounts.Infrastructure;

/// <summary>
/// ObjectStore:Endpoint is where the service writes (http://minio:9000 inside Compose). ObjectStore:PublicEndpoint is the address the
/// caller downloads from, and the pre-signed URL is signed for that host, because a SigV4 signature covers the host it names.
/// </summary>
public sealed record ObjectStoreOptions(string Endpoint, string PublicEndpoint, string Bucket, string AccessKey, string SecretKey, string Region);

public sealed class S3ExportObjectStore : IExportObjectStore, IDisposable
{
    public const string LifecycleRuleId = "expire-statement-exports";
    public const string KeyPrefix = "statement-exports/";

    private readonly ObjectStoreOptions _options;
    private readonly AmazonS3Client _writer;
    private readonly AmazonS3Client _signer;
    private readonly bool _publicIsHttp;

    public S3ExportObjectStore(ObjectStoreOptions options)
    {
        _options = options;
        var credentials = new BasicAWSCredentials(options.AccessKey, options.SecretKey);
        _writer = new AmazonS3Client(credentials, Config(options.Endpoint, options.Region));
        _signer = new AmazonS3Client(credentials, Config(options.PublicEndpoint, options.Region));
        _publicIsHttp = options.PublicEndpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
    }

    public bool Available => true;

    public async Task PrepareAsync(int retentionDays, CancellationToken ct)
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
                        Filter = new LifecycleFilter { LifecycleFilterPredicate = new LifecyclePrefixPredicate { Prefix = KeyPrefix } },
                        Expiration = new LifecycleRuleExpiration { Days = retentionDays },
                    },
                ],
            },
        }, ct);
    }

    public async Task PutAsync(string key, byte[] content, string contentType, CancellationToken ct)
    {
        using var body = new MemoryStream(content, writable: false);
        await _writer.PutObjectAsync(new PutObjectRequest
        {
            BucketName = _options.Bucket,
            Key = key,
            InputStream = body,
            ContentType = contentType,
            UseChunkEncoding = false,
        }, ct);
    }

    public Uri PresignGet(string key, string fileName, TimeSpan ttl)
    {
        var request = new GetPreSignedUrlRequest
        {
            BucketName = _options.Bucket,
            Key = key,
            Verb = HttpVerb.GET,
            Expires = DateTime.UtcNow.Add(ttl),
            Protocol = _publicIsHttp ? Protocol.HTTP : Protocol.HTTPS,
        };
        request.ResponseHeaderOverrides.ContentDisposition = $"attachment; filename=\"{fileName}\"";
        request.ResponseHeaderOverrides.ContentType = "text/csv; charset=utf-8";
        return new Uri(_signer.GetPreSignedURL(request));
    }

    public void Dispose()
    {
        _writer.Dispose();
        _signer.Dispose();
    }

    internal static AmazonS3Config Config(string endpoint, string region) => new()
    {
        ServiceURL = endpoint,
        ForcePathStyle = true,
        AuthenticationRegion = region,
        UseHttp = endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase),
        RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
        ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
    };
}

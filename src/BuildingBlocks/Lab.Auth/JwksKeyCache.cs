using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace Lab.Auth;

/// <summary>Where the published JWKS document comes from: over HTTP for every service, straight from the key ring inside Identity.</summary>
public interface IJwksSource
{
    Task<string> FetchAsync(CancellationToken ct);
}

public sealed class LocalJwksSource(Es256KeyRing ring) : IJwksSource
{
    public Task<string> FetchAsync(CancellationToken ct) => Task.FromResult(ring.JwksJson());
}

public sealed class HttpJwksSource(IHttpClientFactory clients, Uri url) : IJwksSource
{
    public const string ClientName = "lab-jwks";

    public async Task<string> FetchAsync(CancellationToken ct)
    {
        using var client = clients.CreateClient(ClientName);
        using var response = await client.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct);
    }
}

public sealed record JwksCacheOptions(TimeSpan Lifetime, TimeSpan MinimumRefreshInterval)
{
    public static readonly JwksCacheOptions Default = new(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(30));
}

/// <summary>
/// Keeps the verification keys of the JWKS in memory. It refetches when the copy is older than its lifetime or when a token names a kid it does not hold,
/// but never more often than the minimum interval, so a flood of made-up kids costs Identity at most one fetch per interval.
/// A failed fetch keeps the keys it already had; with no keys at all every ES256 token is refused.
/// </summary>
public sealed class JwksKeyCache(IJwksSource source, TimeProvider time, JwksCacheOptions options, ILogger<JwksKeyCache> logger) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile Snapshot _snapshot = Snapshot.Empty;
    private int _fetches;

    public int Fetches => Volatile.Read(ref _fetches);

    public IReadOnlyCollection<string> KeyIds => [.. _snapshot.Keys.Keys];

    public void Dispose() => _gate.Dispose();

    public IReadOnlyList<SecurityKey> Find(string? kid) =>
        kid is not null && _snapshot.Keys.TryGetValue(kid, out var key) ? [key] : [];

    public async Task EnsureAsync(string? kid, CancellationToken ct)
    {
        if (!NeedsRefresh(_snapshot, kid))
        {
            return;
        }

        await _gate.WaitAsync(ct);
        try
        {
            var current = _snapshot;
            if (!NeedsRefresh(current, kid))
            {
                return;
            }

            var now = time.GetUtcNow();
            Interlocked.Increment(ref _fetches);
            try
            {
                var keys = Parse(await source.FetchAsync(ct));
                _snapshot = new Snapshot(keys, now, now);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
                || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                logger.LogWarning("The JWKS could not be fetched ({Error}); keeping {Count} cached keys.", ex.GetType().Name, current.Keys.Count);
                _snapshot = current with { LastAttempt = now };
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool NeedsRefresh(Snapshot snapshot, string? kid)
    {
        var now = time.GetUtcNow();
        var stale = snapshot.FetchedAt is not { } fetched || now - fetched >= options.Lifetime;
        var unknown = kid is not null && !snapshot.Keys.ContainsKey(kid);
        if (!stale && !unknown)
        {
            return false;
        }

        return snapshot.LastAttempt is not { } last || now - last >= options.MinimumRefreshInterval;
    }

    /// <summary>Keeps only P-256 signing keys meant for ES256. Anything else in the document, including a private scalar, is ignored.</summary>
    public static IReadOnlyDictionary<string, SecurityKey> Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("keys", out var keys) || keys.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("The JWKS has no keys array.");
        }

        var result = new Dictionary<string, SecurityKey>(StringComparer.Ordinal);
        foreach (var key in keys.EnumerateArray())
        {
            if (key.ValueKind == JsonValueKind.Object && ToKey(key) is { } parsed)
            {
                result.TryAdd(parsed.KeyId, parsed);
            }
        }

        return result;
    }

    private static ECDsaSecurityKey? ToKey(JsonElement key)
    {
        string? Text(string name) => key.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        var kid = Text("kid");
        if (Text("kty") != "EC" || Text("crv") != "P-256" || kid is null || !Es256KeyRing.ValidKeyId(kid)
            || Text("use") is { } use && use != "sig"
            || Text("alg") is { } alg && alg != SecurityAlgorithms.EcdsaSha256)
        {
            return null;
        }

        try
        {
            var x = Base64UrlEncoder.DecodeBytes(Text("x") ?? string.Empty);
            var y = Base64UrlEncoder.DecodeBytes(Text("y") ?? string.Empty);
            if (x.Length != 32 || y.Length != 32)
            {
                return null;
            }

            var ecdsa = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = x, Y = y } });
            return new ECDsaSecurityKey(ecdsa) { KeyId = kid };
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            return null;
        }
    }

    private sealed record Snapshot(IReadOnlyDictionary<string, SecurityKey> Keys, DateTimeOffset? FetchedAt, DateTimeOffset? LastAttempt)
    {
        public static readonly Snapshot Empty = new(new Dictionary<string, SecurityKey>(), null, null);
    }
}

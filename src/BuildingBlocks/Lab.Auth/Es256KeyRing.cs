using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Lab.Auth;

public sealed record Es256Key(string KeyId, ECDsaSecurityKey PrivateKey);

/// <summary>
/// The ES256 keys Identity holds: one signs, every one is published in the JWKS. Rotation is a change of configuration in three steps:
/// publish the next key, switch the active id to it, and remove the old one once the longest token it signed has expired.
/// </summary>
public sealed class Es256KeyRing
{
    public const string KeysSetting = "Auth:Es256:Keys";
    public const string ActiveKidSetting = "Auth:Es256:ActiveKid";

    private readonly Dictionary<string, Es256Key> _keys;

    public Es256KeyRing(IReadOnlyList<Es256Key> keys, string activeKeyId)
    {
        if (keys.Count == 0)
        {
            throw new InvalidOperationException($"{KeysSetting} must hold at least one key.");
        }

        _keys = new Dictionary<string, Es256Key>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (!ValidKeyId(key.KeyId))
            {
                throw new InvalidOperationException($"{KeysSetting}: a key id must be 1 to 64 letters, digits, dot, dash or underscore.");
            }

            if (!_keys.TryAdd(key.KeyId, key))
            {
                throw new InvalidOperationException($"{KeysSetting}: the key id '{key.KeyId}' appears twice.");
            }
        }

        Active = _keys.TryGetValue(activeKeyId, out var active)
            ? active
            : throw new InvalidOperationException($"{ActiveKidSetting} '{activeKeyId}' is not one of the keys in {KeysSetting}.");
    }

    public Es256Key Active { get; }

    public IReadOnlyCollection<Es256Key> Published => _keys.Values;

    /// <summary>Reads <c>Auth:Es256:Keys</c> as <c>kid:base64-pkcs8,kid:base64-pkcs8</c> and <c>Auth:Es256:ActiveKid</c>, the first key when absent. Null when no key is configured.</summary>
    public static Es256KeyRing? From(IConfiguration configuration)
    {
        var raw = configuration[KeysSetting];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var keys = new List<Es256Key>();
        foreach (var entry in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = entry.IndexOf(':', StringComparison.Ordinal);
            if (separator <= 0)
            {
                throw new InvalidOperationException($"{KeysSetting}: every entry must be kid:base64-pkcs8.");
            }

            var kid = entry[..separator];
            keys.Add(new Es256Key(kid, Import(kid, entry[(separator + 1)..])));
        }

        var active = configuration[ActiveKidSetting];
        return new Es256KeyRing(keys, string.IsNullOrWhiteSpace(active) ? keys[0].KeyId : active.Trim());
    }

    public static Es256Key Generate(string keyId) => new(keyId, new ECDsaSecurityKey(ECDsa.Create(ECCurve.NamedCurves.nistP256)) { KeyId = keyId });

    public static string ExportPkcs8(Es256Key key) => Convert.ToBase64String(key.PrivateKey.ECDsa.ExportPkcs8PrivateKey());

    /// <summary>The public half of every published key, never the private scalar.</summary>
    public string JwksJson()
    {
        var keys = _keys.Values.Select(k =>
        {
            var p = k.PrivateKey.ECDsa.ExportParameters(includePrivateParameters: false);
            return new Dictionary<string, string>
            {
                ["kty"] = "EC",
                ["use"] = "sig",
                ["alg"] = SecurityAlgorithms.EcdsaSha256,
                ["kid"] = k.KeyId,
                ["crv"] = "P-256",
                ["x"] = Base64UrlEncoder.Encode(p.Q.X),
                ["y"] = Base64UrlEncoder.Encode(p.Q.Y),
            };
        });
        return JsonSerializer.Serialize(new Dictionary<string, object> { ["keys"] = keys.ToArray() });
    }

    internal static bool ValidKeyId(string kid) =>
        kid.Length is > 0 and <= 64 && kid.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    private static bool IsP256(ECCurve curve) =>
        curve.Oid.Value == "1.2.840.10045.3.1.7" || curve.Oid.FriendlyName is "nistP256" or "ECDSA_P256" or "prime256v1" or "secp256r1";

    private static ECDsaSecurityKey Import(string kid, string base64Pkcs8)
    {
        var ecdsa = ECDsa.Create();
        try
        {
            ecdsa.ImportPkcs8PrivateKey(Convert.FromBase64String(base64Pkcs8), out _);
            if (ecdsa.KeySize != 256 || !IsP256(ecdsa.ExportParameters(false).Curve))
            {
                throw new InvalidOperationException($"{KeysSetting}: ES256 needs a P-256 key.");
            }

            return new ECDsaSecurityKey(ecdsa) { KeyId = kid };
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            ecdsa.Dispose();
            throw new InvalidOperationException($"{KeysSetting}: a key is not a base64 PKCS#8 EC private key.", ex);
        }
        catch
        {
            ecdsa.Dispose();
            throw;
        }
    }
}

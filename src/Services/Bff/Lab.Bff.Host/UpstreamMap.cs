using Lab.Bff;
using Microsoft.Extensions.Configuration;

namespace Lab.Bff.Host;

public sealed class UpstreamMap
{
    private static readonly Dictionary<string, string> Defaults = new(StringComparer.Ordinal)
    {
        ["accounts"] = "http://localhost:5080",
        ["orders"] = "http://localhost:5081",
        ["inventory"] = "http://localhost:5082",
        ["payments"] = "http://localhost:5083",
        ["invoices"] = "http://localhost:5084",
        ["notifications"] = "http://localhost:5085",
        ["antifraud"] = "http://localhost:5086",
        ["transfers"] = "http://localhost:5087",
        ["identity"] = "http://localhost:5088",
        ["ledger"] = "http://localhost:5089",
    };

    private readonly Dictionary<string, Uri> _bases = new(StringComparer.Ordinal);

    public UpstreamMap(IConfiguration configuration)
    {
        foreach (var service in ProxyRules.Services)
        {
            var raw = configuration[$"Bff:Upstreams:{service}"] ?? Defaults[service];
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Query.Length > 0 || uri.UserInfo.Length > 0)
            {
                throw new InvalidOperationException($"Bff:Upstreams:{service} must be an absolute http(s) URL without credentials or query.");
            }

            _bases[service] = new Uri(uri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/");
        }
    }

    public Uri Resolve(string service, string path, string query) =>
        new(_bases[service], path.TrimStart('/') + query);
}

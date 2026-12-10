using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace Lab.Web;

/// <summary>Who the caller is for throttling. X-Forwarded-For counts only when the connection comes from a configured trusted proxy (Proxy:TrustedProxies, Proxy:TrustedNetworks); otherwise the socket address is used and the header is ignored.</summary>
public static class ClientAddress
{
    public const string Unknown = "unknown";

    public static string Key(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address is null)
        {
            return Unknown;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? Convert.ToHexString(address.GetAddressBytes().AsSpan(0, 8))
            : address.ToString();
    }

    public static WebApplication UseLabForwardedHeaders(this WebApplication app)
    {
        var proxies = app.Configuration.GetSection("Proxy:TrustedProxies").Get<string[]>() ?? [];
        var networks = app.Configuration.GetSection("Proxy:TrustedNetworks").Get<string[]>() ?? [];
        if (proxies.Length == 0 && networks.Length == 0)
        {
            return app;
        }

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor,
            ForwardLimit = app.Configuration.GetValue("Proxy:Hops", 1),
        };
        options.KnownProxies.Clear();
        options.KnownNetworks.Clear();
        foreach (var proxy in proxies)
        {
            options.KnownProxies.Add(IPAddress.Parse(proxy));
        }

        foreach (var network in networks)
        {
            var parts = network.Split('/');
            if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var prefix) || !int.TryParse(parts[1], out var length))
            {
                throw new InvalidOperationException($"Proxy:TrustedNetworks entry '{network}' is not an address in CIDR form.");
            }

            options.KnownNetworks.Add(new Microsoft.AspNetCore.HttpOverrides.IPNetwork(prefix, length));
        }

        app.UseForwardedHeaders(options);
        return app;
    }
}

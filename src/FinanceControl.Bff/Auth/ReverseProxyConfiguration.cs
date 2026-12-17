using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace FinanceControl.Bff.Auth;

public static class ReverseProxyConfiguration
{
    public static void Configure(IConfiguration configuration, ForwardedHeadersOptions options)
    {
        // The platform switch clears the trusted-peer restrictions. This application
        // has an explicit middleware and must never enable that unrestricted path.
        if (configuration.GetValue<bool>("ASPNETCORE_FORWARDEDHEADERS_ENABLED"))
            throw new InvalidOperationException(
                "Use ReverseProxy:KnownProxies instead of ASPNETCORE_FORWARDEDHEADERS_ENABLED.");

        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.ForwardLimit = 1;

        var section = configuration.GetSection("ReverseProxy:KnownProxies");
        if (!section.Exists()) return; // Preserve the framework's loopback-only defaults.

        var values = section.Get<string[]>() ?? [];
        if (values.Length == 0)
            throw new InvalidOperationException("ReverseProxy:KnownProxies must contain explicit IP addresses.");

        var addresses = new List<IPAddress>();
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value) || !IPAddress.TryParse(value, out var address) ||
                !string.Equals(address.ToString(), value, StringComparison.OrdinalIgnoreCase) ||
                address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) ||
                address.Equals(IPAddress.None))
                throw new InvalidOperationException("ReverseProxy:KnownProxies requires canonical literal IP addresses.");
            addresses.Add(address);
        }

        // Never leave both lists empty: that would trust forwarded headers from anyone.
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        foreach (var address in addresses.Distinct()) options.KnownProxies.Add(address);
    }
}

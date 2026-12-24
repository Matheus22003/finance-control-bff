using System.Net;

namespace FinanceControl.Bff.Auth;

public static class ClientIp
{
    // Forwarded headers have already been applied when the rate limiter runs: behind a known proxy the
    // address is the right-most X-Forwarded-For entry, otherwise it is the socket peer. IPv4-mapped IPv6 is
    // folded to IPv4 so the same client never gets two buckets depending on how its address was written.
    public static string PartitionKey(IPAddress? address)
    {
        if (address is null)
        {
            return "unknown";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return address.ToString();
    }
}

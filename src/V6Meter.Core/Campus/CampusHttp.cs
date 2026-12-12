using System.Net;
using System.Net.Sockets;

namespace V6Meter.Core.Campus;

/// <summary>HTTP client for the campus gateways and the connectivity probe.</summary>
public static class CampusHttp
{
    /// <summary>
    /// No proxy (the gateways are only reachable directly), no automatic redirects (a captive-portal redirect is
    /// information, not something to follow), and IPv4 only: campus IPv6 works without logging in, so a probe
    /// that went over IPv6 would report "online" while billed IPv4 is still locked.
    /// </summary>
    public static HttpClient Create(TimeSpan timeout, Func<int?>? interfaceIndex = null)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            // A connection opened on the previous default route must never satisfy a new probe.
            PooledConnectionLifetime = interfaceIndex == null ? Timeout.InfiniteTimeSpan : TimeSpan.Zero,
            AllowAutoRedirect = false,
            ConnectCallback = async (ctx, ct) =>
            {
                var addresses = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, AddressFamily.InterNetwork, ct).ConfigureAwait(false);
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    if (interfaceIndex?.Invoke() is int index)
                    {
                        // Windows IP_UNICAST_IF expects the IPv4 interface index in network byte order.
                        const SocketOptionName unicastInterface = (SocketOptionName)31;
                        socket.SetSocketOption(SocketOptionLevel.IP, unicastInterface, IPAddress.HostToNetworkOrder(index));
                    }
                    await socket.ConnectAsync(addresses, ctx.DnsEndPoint.Port, ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
        return new HttpClient(handler) { Timeout = timeout };
    }
}

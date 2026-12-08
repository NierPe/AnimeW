using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace AnimeW.Services;

/// <summary>
/// Guardas compartidas para peticiones HTTP salientes: evita SSRF hacia red
/// privada/reservada, incluso a través de redirecciones o DNS rebinding.
/// </summary>
public static class NetworkSafety
{
    public static SocketsHttpHandler CreateGuardedHandler(
        bool decompression = false,
        TimeSpan? connectTimeout = null,
        int maxConnectionsPerServer = 32,
        TimeSpan? pooledConnectionLifetime = null)
    {
        return new SocketsHttpHandler
        {
            AutomaticDecompression = decompression ? DecompressionMethods.All : DecompressionMethods.None,
            AllowAutoRedirect = true,
            ConnectTimeout = connectTimeout ?? TimeSpan.FromSeconds(10),
            MaxConnectionsPerServer = maxConnectionsPerServer,
            PooledConnectionLifetime = pooledConnectionLifetime ?? TimeSpan.FromMinutes(5),
            // Validar en el momento de conectar: cubre redirecciones y DNS rebinding.
            ConnectCallback = async (connectCtx, ct) =>
            {
                var addresses = await Dns.GetHostAddressesAsync(connectCtx.DnsEndPoint.Host, ct).ConfigureAwait(false);
                var allowed = addresses.Where(a => !IsPrivateOrReservedAddress(a)).ToArray();
                if (allowed.Length == 0)
                {
                    throw new HttpRequestException("El host apunta a una red privada o reservada.");
                }

                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(allowed, connectCtx.DnsEndPoint.Port, ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
    }

    public static async Task<bool> IsSafePublicHttpUriAsync(Uri uri, CancellationToken ct)
    {
        if (!uri.IsAbsoluteUri)
        {
            return false;
        }
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (uri.IsLoopback)
        {
            return false;
        }
        if (IPAddress.TryParse(uri.DnsSafeHost, out var literal))
        {
            return !IsPrivateOrReservedAddress(literal);
        }

        try
        {
            var addresses = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, ct).ConfigureAwait(false);
            return addresses.Length > 0 && addresses.All(a => !IsPrivateOrReservedAddress(a));
        }
        catch
        {
            return false;
        }
    }

    public static bool IsPrivateOrReservedAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            if (b[0] == 0 || b[0] == 10 || b[0] == 127) return true;
            if (b[0] == 169 && b[1] == 254) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] >= 224) return true;
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast) return true;
            var b = address.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return true; // fc00::/7
            if (address.Equals(IPAddress.IPv6Any)) return true;
        }

        return false;
    }
}

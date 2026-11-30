using System.Net;
using System.Net.Sockets;

namespace ApiGatewayPay.Infrastructure.Http;

/// <summary>
/// Defensa SSRF a nivel de socket: valida las IP resueltas justo antes de conectar, de modo que un
/// DNS rebinding no puede llevar la conexión a la red interna ni al endpoint de metadatos cloud.
/// </summary>
public static class SsrfGuard
{
    private static readonly IPNetwork[] BlockedNetworks =
    [
        IPNetwork.Parse("0.0.0.0/8"),
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("100.64.0.0/10"),   // CGNAT; incluye metadatos de Alibaba (100.100.100.200)
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"),  // link-local; metadatos AWS/Azure/GCP (169.254.169.254)
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.0.0.0/24"),
        IPNetwork.Parse("192.0.2.0/24"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("198.18.0.0/15"),
        IPNetwork.Parse("198.51.100.0/24"),
        IPNetwork.Parse("203.0.113.0/24"),
        IPNetwork.Parse("224.0.0.0/4"),
        IPNetwork.Parse("240.0.0.0/4"),
        IPNetwork.Parse("::/128"),
        IPNetwork.Parse("::1/128"),
        IPNetwork.Parse("64:ff9b::/96"),    // NAT64: puede mapear a IPv4 internas
        IPNetwork.Parse("2001:db8::/32"),
        IPNetwork.Parse("2002::/16"),       // 6to4
        IPNetwork.Parse("fc00::/7"),        // ULA; incluye metadatos AWS IPv6 (fd00:ec2::254)
        IPNetwork.Parse("fe80::/10"),
        IPNetwork.Parse("ff00::/8"),
    ];

    /// <summary>Únicos rangos que una integración puede abrir de forma explícita (OutboundHttpOptions.AllowedPrivateNetworks).</summary>
    private static readonly IPNetwork[] OpenablePrivateNetworks =
    [
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("fc00::/7"),
    ];

    /// <summary>Nunca se abren, aunque caigan dentro de un rango privado permitido.</summary>
    private static readonly IPNetwork[] NeverOpenable = [IPNetwork.Parse("fd00:ec2::254/128")]; // metadatos AWS IPv6

    public static bool IsBlocked(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return Contains(BlockedNetworks, address);
    }

    /// <summary>Como <see cref="IsBlocked(IPAddress)"/>, pero respetando las excepciones privadas de la integración.</summary>
    public static bool IsBlocked(IPAddress address, IReadOnlyCollection<IPNetwork> allowedPrivateNetworks)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (!IsBlocked(address)) return false;
        var opened = Contains(allowedPrivateNetworks, address) && Contains(OpenablePrivateNetworks, address) && !Contains(NeverOpenable, address);
        return !opened;
    }

    /// <summary>Valida las excepciones configuradas: solo CIDR bien formados y contenidos en un rango privado.</summary>
    public static IPNetwork[] ParseAllowedPrivateNetworks(string integration, IEnumerable<string> cidrs) =>
        cidrs.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c =>
        {
            if (!IPNetwork.TryParse(c.Trim(), out var network))
                throw new InvalidOperationException($"{integration}: AllowedPrivateNetworks contiene un CIDR inválido ({c}).");
            var insidePrivateRange = OpenablePrivateNetworks.Any(p => p.BaseAddress.AddressFamily == network.BaseAddress.AddressFamily &&
                                                                      p.Contains(network.BaseAddress) && network.PrefixLength >= p.PrefixLength);
            return insidePrivateRange ? network
                : throw new InvalidOperationException($"{integration}: AllowedPrivateNetworks solo admite rangos privados RFC 1918/ULA ({c}).");
        }).ToArray();

    private static bool Contains(IEnumerable<IPNetwork> networks, IPAddress address) =>
        networks.Any(n => n.BaseAddress.AddressFamily == address.AddressFamily && n.Contains(address));

    public static Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> CreateConnectCallback(
        bool allowPrivateNetworks, IReadOnlyCollection<IPNetwork>? allowedPrivateNetworks = null) =>
        async (context, ct) =>
        {
            var host = context.DnsEndPoint.Host;
            var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);
            if (addresses.Length == 0) throw new OutboundRequestBlockedException("sin resolución DNS");
            // Si CUALQUIER IP resuelta es interna se rechaza todo (respuestas DNS mixtas son una técnica de rebinding).
            if (!allowPrivateNetworks && addresses.Any(a => IsBlocked(a, allowedPrivateNetworks ?? [])))
                throw new OutboundRequestBlockedException("destino en red interna o reservada");

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        };
}

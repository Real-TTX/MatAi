using System.Net;
using System.Net.Sockets;

namespace MatAi.Core.Connectors.Web;

/// <summary>
/// Where an agent may go on the web: only public addresses unless <see cref="AllowLocal"/> (MatAi runs next to the home network, its NAS and its routers), only the
/// sites of <see cref="AllowedHosts"/> when it has any, never those of <see cref="BlockedHosts"/>.
/// </summary>
public sealed record WebPolicy(bool AllowLocal, IReadOnlyList<string> AllowedHosts, IReadOnlyList<string> BlockedHosts)
{
    public static readonly WebPolicy Public = new(false, [], []);
}

/// <summary>
/// The checks of the web tools (pure, unit-tested): an address must be <c>http</c> or <c>https</c> without a user name, its host allowed by the policy, and the
/// address the name resolves to public unless the policy allows the local network. The address is checked again when the connection is made
/// (<see cref="SafeWebHandler"/>), so a name that resolves to a private address later (DNS rebinding) is refused too.
/// </summary>
public static class WebGuard
{
    /// <summary>Why the address may not be opened, or null.</summary>
    public static string? Check(Uri? url, WebPolicy policy)
    {
        if (url is null || !url.IsAbsoluteUri || url.Scheme is not ("http" or "https"))
        {
            return "Only http:// and https:// addresses can be opened.";
        }

        if (!string.IsNullOrEmpty(url.UserInfo))
        {
            return "An address with a user name or password is not opened.";
        }

        var host = url.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (policy.BlockedHosts.Any(p => HostMatches(host, p)))
        {
            return $"{host} is blocked for this connector.";
        }

        if (policy.AllowedHosts.Count > 0 && !policy.AllowedHosts.Any(p => HostMatches(host, p)))
        {
            return $"{host} is not one of the sites this connector may open.";
        }

        if (!policy.AllowLocal)
        {
            if (host is "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal) || host.EndsWith(".local", StringComparison.Ordinal)
                || host.EndsWith(".internal", StringComparison.Ordinal) || host.EndsWith(".lan", StringComparison.Ordinal) || host.EndsWith(".home.arpa", StringComparison.Ordinal))
            {
                return $"{host} is in the local network, which this connector may not reach.";
            }

            if (IPAddress.TryParse(url.Host.Trim('[', ']'), out var literal) && !IsPublic(literal))
            {
                return $"{literal} is not a public address, and this connector may not reach the local network.";
            }

            if (!host.Contains('.', StringComparison.Ordinal) && !IPAddress.TryParse(url.Host.Trim('[', ']'), out _))
            {
                return $"{host} is a name of the local network, which this connector may not reach.";
            }
        }

        return null;
    }

    /// <summary>Whether a host matches a pattern of a list: <c>example.com</c> is the site and its sub-domains, <c>*.example.com</c> only the sub-domains.</summary>
    public static bool HostMatches(string host, string pattern)
    {
        var p = pattern.Trim().TrimEnd('.').ToLowerInvariant();
        if (p.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(p, UriKind.Absolute, out var asUrl))
        {
            p = asUrl.Host;
        }

        if (p.Length == 0)
        {
            return false;
        }

        if (p.StartsWith("*.", StringComparison.Ordinal))
        {
            return host.EndsWith(p[1..], StringComparison.Ordinal);
        }

        return host == p || host.EndsWith("." + p, StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether an address is on the public internet: not loopback, private (10/8, 172.16/12, 192.168/16, fc00::/7), link-local (169.254/16, fe80::/10, so no
    /// cloud metadata), shared (100.64/10), multicast, unspecified, reserved or for documentation.
    /// </summary>
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.Broadcast))
        {
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return !(b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224
                     || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                     || (b[0] == 169 && b[1] == 254)
                     || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                     || (b[0] == 192 && b[1] == 168)
                     || (b[0] == 192 && b[1] == 0 && (b[2] == 0 || b[2] == 2))
                     || (b[0] == 198 && (b[1] == 18 || b[1] == 19))
                     || (b[0] == 198 && b[1] == 51 && b[2] == 100)
                     || (b[0] == 203 && b[1] == 0 && b[2] == 113));
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = address.GetAddressBytes();
            return !(address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast
                     || (b[0] & 0xfe) == 0xfc
                     || (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8)
                     || (b[0] == 0x00 && b.Take(10).All(x => x == 0)));
        }

        return false;
    }
}

/// <summary>
/// The connection of the web tools: it resolves the name itself and connects only to an address the request's policy allows (<see cref="PolicyKey"/>), so the
/// check cannot be passed by a name that resolves differently at the second look. Redirects are not followed here: <see cref="WebReader"/> checks each one.
/// </summary>
public static class SafeWebHandler
{
    public static readonly HttpRequestOptionsKey<WebPolicy> PolicyKey = new("matai-web-policy");

    public const string ClientName = "matai-web";

    public static SocketsHttpHandler Create() => new()
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectTimeout = TimeSpan.FromSeconds(10),
        ConnectCallback = ConnectAsync,
    };

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var policy = context.InitialRequestMessage.Options.TryGetValue(PolicyKey, out var p) ? p : WebPolicy.Public;
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host.Trim('[', ']'), out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);
        var allowed = addresses.Where(a => policy.AllowLocal || WebGuard.IsPublic(a)).ToList();
        if (allowed.Count == 0)
        {
            throw new HttpRequestException(addresses.Length == 0
                ? $"{host} has no address."
                : $"{host} resolves to an address of the local network, which this connector may not reach.");
        }

        Exception? last = null;
        foreach (var address in allowed)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                last = ex;
            }
        }

        throw new HttpRequestException($"{host} did not answer.", last);
    }
}

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace SideHub.Agent.Sandbox;

/// <summary>
/// What a sandbox may reach: Internet and SideHub, never the machine nor its network. A Docker network of its own is not
/// enough: the machine's services answer on the gateway's address and on its public one. The rules are set in the
/// container's own network, by a container that has the right to and is gone before the session starts: the session, without
/// any capability, cannot take them away, and the firewall of the machine is not touched.
/// </summary>
public static class SandboxNetwork
{
    public const string Name = "sidehub-sandbox";

    /// <summary>Everything that is not a public address: private networks, the machine itself, link-local (a cloud's
    /// metadata service), carrier NAT, tests, multicast and reserved.</summary>
    private static readonly string[] NotPublic =
    [
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12", "192.0.0.0/24",
        "192.168.0.0/16", "198.18.0.0/15", "224.0.0.0/4", "240.0.0.0/4",
    ];

    /// <summary>The nftables rules. IPv6 is closed whole: Docker gives it to no container by default, and the machine's
    /// addresses would have to be told apart there too.</summary>
    /// <param name="ownAddresses">The machine's own addresses, its public one included.</param>
    /// <param name="nameServers">Asked by Docker's resolver from the container's network: a home or office one is private.</param>
    /// <param name="sideHub">SideHub's API, which may be on the local network when it is self-hosted.</param>
    public static string Rules(IEnumerable<IPAddress> ownAddresses, IEnumerable<IPAddress> nameServers, IEnumerable<IPEndPoint> sideHub)
    {
        static IEnumerable<string> V4(IEnumerable<IPAddress> addresses) => addresses
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork).Select(a => a.ToString()).Distinct();
        var blocked = NotPublic.Concat(V4(ownAddresses));
        var rules = new StringBuilder();
        rules.Append("table inet sidehub {\n");
        rules.Append("  set blocked4 { type ipv4_addr; flags interval; auto-merge; elements = { ")
            .Append(string.Join(", ", blocked)).Append(" } }\n");
        rules.Append("  chain out { type filter hook output priority 0; policy accept;\n");
        rules.Append("    oifname \"lo\" accept\n");
        rules.Append("    meta nfproto ipv6 reject\n");
        foreach (var server in V4(nameServers))
            rules.Append($"    ip daddr {server} meta l4proto {{ tcp, udp }} th dport 53 accept\n");
        foreach (var api in sideHub.Where(e => e.AddressFamily == AddressFamily.InterNetwork).Distinct())
            rules.Append($"    ip daddr {api.Address} tcp dport {api.Port} accept\n");
        rules.Append("    ip daddr @blocked4 reject with icmp admin-prohibited\n");
        rules.Append("  }\n}\n");
        return rules.ToString();
    }

    public static IReadOnlyList<IPAddress> OwnAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(i => i.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .Where(a => !IPAddress.IsLoopback(a))
            .ToList();

    /// <summary>The name servers of the machine, but those it runs itself (Docker asks these from the machine).</summary>
    public static IReadOnlyList<IPAddress> NameServers()
    {
        var servers = new List<IPAddress>();
        // systemd-resolved: resolv.conf only names its local stub, Docker reads the servers behind it.
        foreach (var file in new[] { "/etc/resolv.conf", "/run/systemd/resolve/resolv.conf" })
        {
            try { servers.AddRange(ParseNameServers(File.ReadAllText(file))); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* not on this machine */ }
        }
        return servers;
    }

    public static IEnumerable<IPAddress> ParseNameServers(string resolvConf) =>
        resolvConf.Split('\n', StringSplitOptions.TrimEntries)
            .Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(words => words.Length > 1 && words[0] == "nameserver")
            .Select(words => IPAddress.TryParse(words[1], out var address) ? address : null)
            .OfType<IPAddress>()
            .Where(a => !IPAddress.IsLoopback(a));

    /// <summary>Where SideHub's API answers; empty when its name does not resolve (it is then public or unreachable).</summary>
    public static async Task<IReadOnlyList<IPEndPoint>> SideHubAsync(string apiUrl, CancellationToken ct)
    {
        try
        {
            var uri = new Uri(apiUrl);
            return (await Dns.GetHostAddressesAsync(uri.DnsSafeHost, ct))
                .Where(a => !IPAddress.IsLoopback(a))
                .Select(a => new IPEndPoint(a, uri.Port)).ToList();
        }
        catch (Exception ex) when (ex is SocketException or UriFormatException or ArgumentException)
        {
            return [];
        }
    }
}

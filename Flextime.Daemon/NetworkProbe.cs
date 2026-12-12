using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Flextime.Daemon;

public sealed record InternetRoute(string Family, string LocalAddress, string Interface, string Kind, bool Tunnel);

public sealed record VpnService(string Name, string Status);

/// <summary>SCNetworkConnectionStatus.</summary>
public enum ConnectionStatus
{
    Invalid = -1,
    Disconnected = 0,
    Connecting = 1,
    Connected = 2,
    Disconnecting = 3,
}

// One PPP, VPN or IPSec service of the current network set on macOS,
// with the interface's display name, "VPN (com.wireguard.macos)" for
// a VPN app's.
public sealed record ConnectionService(string Name, string DisplayName, bool Enabled, ConnectionStatus Status);

// The hardware address is kept for the place hash and never shown or
// written: the diagnostic prints the place hash as Id, the value sync
// sends, which needs the user id and so a login.  Domain is the DNS
// domain of the router's network, normalized and valid, or null; the
// hint is that domain unless it is a router default like localdomain.
// Metered is a network the system marks so: on macOS and Linux usually
// a phone's hotspot, which they guess; on Windows only one the user
// set as metered, or that advertises a cost.
public sealed record Router(
    string Address,
    string Interface,
    string? Id,
    [property: JsonIgnore] string? Mac = null,
    string? Domain = null,
    bool Metered = false)
{
    public string? Hint => PlaceHints.IsHint(Domain) ? Domain : null;

    /// <summary>Who made the router, from its hardware address; null when unknown.</summary>
    public string? Maker => Mac == null ? null : (RouterMakers.Find(Mac) ?? RouterMakers.FindDerived(Mac))?.Name;

    /// <summary>The address was set locally (U/L bit) and names no maker, often a random one.</summary>
    public bool RandomAddress => Mac != null && Maker == null && RouterMakers.IsLocal(Mac);

    /// <summary>The Router maker line of location and network; null without an address.</summary>
    [JsonIgnore]
    public string? MakerLine => RouterMakers.Describe(Mac) is { } text ? $"Router maker    :  {text}" : null;

    /// <summary>The Network line of location and network; null when there is nothing to say.</summary>
    [JsonIgnore]
    public string? NetworkLine => Metered
        ? Hint != null
            ? $"Network         :  Metered network, {Hint}"
            : "Network         :  Metered network"
        : Domain == null
            ? null
            : Hint != null
                ? $"Network         :  {Hint}"
                : $"Network         :  none (router default {TerminalText.Clean(Domain)})";
}

// One network service's router as configd recorded it on macOS.
public sealed record ServiceRouter(string? Interface, string Router, string? Mac);

public sealed record NetworkReport(
    InternetRoute[] Routes,
    VpnService[]? VpnServices,
    Router[] Routers);

// What flextimed can tell about where it is on the network without any
// permission prompt: the interface internet traffic leaves through,
// whether that is a VPN tunnel, and a fingerprint of the router on the
// physical network.  The network command only prints it; with location
// on, listen reads it too and records the router hash, the VPN and
// tunnel flags and the domain hint, which sync then sends.
public static partial class NetworkProbe
{
    // Public resolvers, used only to ask the routing table which way
    // internet traffic would go.  Connecting a UDP socket sends nothing.
    private static readonly IPAddress[] Targets =
    [
        IPAddress.Parse("1.1.1.1"),
        IPAddress.Parse("2606:4700:4700::1111"),
    ];

    // Interface names VPN clients create: utun (macOS, every
    // Network Extension VPN), tun/tap (OpenVPN), wg (WireGuard),
    // tailscale, zt (ZeroTier), cscotun (Cisco), gpd (GlobalProtect).
    private static readonly string[] TunnelNamePrefixes =
        ["utun", "ipsec", "ppp", "tun", "tap", "wg", "tailscale", "zt", "nordlynx", "cscotun", "gpd", "proton"];

    // Windows names adapters for people ("Ethernet 2"), so the driver
    // description is what gives a VPN away.  Some VPN adapters report
    // themselves as plain Ethernet.
    private static readonly string[] TunnelDescriptions =
    [
        "WireGuard", "Wintun", "TAP-Windows", "OpenVPN", "AnyConnect", "Secure Client", "GlobalProtect",
        "PANGP", "Fortinet", "Tailscale", "ZeroTier", "Juniper", "Pulse Secure", "Zscaler", "VPN",
    ];

    public static async Task<NetworkReport> Read()
    {
        var interfaces = NetworkInterface.GetAllNetworkInterfaces();

        var routes = Targets
            .Select(target => FindRoute(target, interfaces))
            .OfType<InternetRoute>()
            .ToArray();

        var routers = new List<Router>();

        // Read once: every gateway below is looked up in the same table.
        var (serviceRouters, domains, metered) = OperatingSystem.IsMacOS() ? ReadServices() : ([], null, []);

        if (OperatingSystem.IsLinux())
        {
            metered = await ReadMeteredOnLinux();
        }

        foreach (var nic in interfaces)
        {
            if (nic.OperationalStatus != OperationalStatus.Up
                || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback
                || IsTunnel(nic.Name, nic.NetworkInterfaceType, nic.Description))
            {
                continue;
            }

            foreach (var gateway in nic.GetIPProperties().GatewayAddresses)
            {
                var address = gateway.Address;

                if (address.AddressFamily != AddressFamily.InterNetwork || address.Equals(IPAddress.Any))
                {
                    continue;
                }

                var mac = await GatewayMac(address, nic.Name, InterfaceIndex(nic), serviceRouters);

                var domain = domains != null ? domains.GetValueOrDefault(nic.Name) : SuffixDomain(nic, routes);

                var isMetered = OperatingSystem.IsWindows() ? MeteredOnWindows(address, nic.Name) : metered.Contains(nic.Name);

                routers.Add(new Router(address.ToString(), nic.Name, null, mac, domain, isMetered));
            }
        }

        var services = await ReadVpnServices();

        return new NetworkReport(routes, services, routers.ToArray());
    }

    // The route in words.  Only the route: the router comes from a
    // physical interface, so a VPN on this computer never changes the
    // place.
    public static string DescribeRoute(InternetRoute[] routes, VpnService[]? services)
    {
        if (routes.Length == 0)
        {
            return "No route to the internet.";
        }

        var tunnel = routes.FirstOrDefault(route => route.Tunnel);

        if (tunnel != null)
        {
            return $"Internet traffic goes through {tunnel.Interface}, a VPN or other tunnel.";
        }

        var direct = routes[0].Interface;
        var connected = services?.Where(service => service.Status == "Connected").Select(service => service.Name).ToArray() ?? [];

        // A split-tunnel VPN carries only its own networks; traffic to
        // the internet still leaves from where the computer is.
        return connected.Length > 0
            ? $"Internet traffic leaves through {direct} directly. {string.Join(", ", connected)} carries only its own networks."
            : $"Internet traffic leaves through {direct} directly.";
    }

    public static bool IsTunnel(string name, NetworkInterfaceType type, string description)
    {
        if (type is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp)
        {
            return true;
        }

        return TunnelNamePrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
               || TunnelDescriptions.Any(text => description.Contains(text, StringComparison.OrdinalIgnoreCase));
    }

    // The first hardware address in arp output, normalized to
    // lowercase, colon separated, two digits a part.  macOS drops
    // leading zeros (0:1a:...), Windows separates with dashes.
    public static string? ParseMac(string text)
    {
        var match = MacPattern().Match(text);

        if (!match.Success)
        {
            return null;
        }

        var parts = match.Value.Split(':', '-').Select(part => part.PadLeft(2, '0').ToLowerInvariant()).ToArray();

        return parts.All(part => part == "00") ? null : string.Join(':', parts);
    }

    /// <summary>
    /// The VPNs among the connection services, as <c>scutil --nc
    /// list</c> showed them and the probe took them from its output:
    /// those whose interface it called <c>VPN (type)</c>, with the
    /// status in its words.  A PPP modem or IPSec service is left out.
    /// </summary>
    public static VpnService[] ToVpnServices(IEnumerable<ConnectionService> services) =>
        services
            .Where(service => VpnDisplayName().IsMatch(service.DisplayName))
            .Select(service => new VpnService(service.Name.Trim(), StatusText(service.Status)))
            .ToArray();

    // nc_status_string in scutil.
    private static string StatusText(ConnectionStatus status) => status switch
    {
        ConnectionStatus.Invalid => "Invalid",
        ConnectionStatus.Disconnected => "Disconnected",
        ConnectionStatus.Connecting => "Connecting",
        ConnectionStatus.Connected => "Connected",
        ConnectionStatus.Disconnecting => "Disconnecting",
        _ => "Unknown",
    };

    // A service's IPv4 dictionary in configd, where it keeps the router
    // it resolved and that router's hardware address.  The keys are not
    // documented; NetworkSignature has carried the address for many
    // releases because macOS recognises known networks by it.  A tunnel
    // service has no router, or one without a hardware address.
    public static ServiceRouter? ParseServiceRouter(IReadOnlyDictionary<string, string> ipv4)
    {
        if (!ipv4.TryGetValue("Router", out var router) || string.IsNullOrWhiteSpace(router))
        {
            return null;
        }

        ipv4.TryGetValue("InterfaceName", out var interfaceName);

        string? mac = null;

        // The resolved address belongs to whichever IP address configd
        // resolved, which is the router unless it says otherwise.
        if (ipv4.TryGetValue("ARPResolvedHardwareAddress", out var resolved)
            && (!ipv4.TryGetValue("ARPResolvedIPAddress", out var resolvedFor) || resolvedFor == router))
        {
            mac = ParseMac(resolved);
        }

        if (mac == null && ipv4.TryGetValue("NetworkSignature", out var signature))
        {
            var parts = signature
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(part => part.Split('=', 2))
                .Where(pair => pair.Length == 2)
                .ToLookup(pair => pair[0], pair => pair[1]);

            if (parts["IPv4.Router"].FirstOrDefault() is not { } signed || signed == router)
            {
                mac = parts["IPv4.RouterHardwareAddress"].Select(ParseMac).FirstOrDefault(item => item != null);
            }
        }

        return new ServiceRouter(interfaceName, router, mac);
    }

    // `nmcli -t -f NAME,TYPE,ACTIVE connection show` on Linux, where a
    // colon inside a name is escaped as \:.
    public static VpnService[] ParseNmcli(string text) =>
        text.Split('\n')
            .Select(line => NmcliSeparator().Split(line.TrimEnd('\r')))
            .Where(fields => fields.Length == 3 && fields[1] is "vpn" or "wireguard")
            .Select(fields => new VpnService(fields[0].Replace(@"\:", ":"), fields[2] == "yes" ? "Connected" : "Disconnected"))
            .ToArray();

    private static InternetRoute? FindRoute(IPAddress target, NetworkInterface[] interfaces)
    {
        try
        {
            using var socket = new Socket(target.AddressFamily, SocketType.Dgram, ProtocolType.Udp);

            socket.Connect(new IPEndPoint(target, 53));

            if (socket.LocalEndPoint is not IPEndPoint local)
            {
                return null;
            }

            var nic = interfaces.FirstOrDefault(candidate =>
                candidate.GetIPProperties().UnicastAddresses.Any(unicast => unicast.Address.Equals(local.Address)));

            var family = target.AddressFamily == AddressFamily.InterNetwork ? "IPv4" : "IPv6";

            if (nic == null)
            {
                return new InternetRoute(family, local.Address.ToString(), "unknown", "Unknown", false);
            }

            var tunnel = IsTunnel(nic.Name, nic.NetworkInterfaceType, nic.Description);

            return new InternetRoute(family, local.Address.ToString(), nic.Name, Kind(nic.NetworkInterfaceType, tunnel), tunnel);
        }
        catch (SocketException)
        {
            // No route for this address family.
            return null;
        }
    }

    // The IPv4 index Windows numbers the interface by, as its neighbour
    // table does; null where there is none or it cannot be read.
    private static int? InterfaceIndex(NetworkInterface nic)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            return nic.GetIPProperties().GetIPv4Properties()?.Index;
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }

    private static string Kind(NetworkInterfaceType type, bool tunnel) => type switch
    {
        NetworkInterfaceType.Wireless80211 => "Wi-Fi",
        NetworkInterfaceType.Ethernet when !tunnel => "Ethernet",
        NetworkInterfaceType.Ppp => "PPP",
        _ when tunnel => "Tunnel",
        _ => type.ToString(),
    };

    // The neighbour cache forgets an idle router after a minute or so.
    // When it has, one datagram to the router makes the system look its
    // hardware address up again; the router discards the datagram.
    private static async Task<string?> GatewayMac(IPAddress address, string interfaceName, int? interfaceIndex, ServiceRouter[] serviceRouters)
    {
        // macOS hides the neighbour cache from programs without the
        // Local Network permission, but configd records the router's
        // hardware address with each network service, and anyone may
        // read that.
        var known = serviceRouters.FirstOrDefault(service =>
                        service.Router == address.ToString() && service.Interface == interfaceName && service.Mac != null)
                    ?? serviceRouters.FirstOrDefault(service =>
                        service.Router == address.ToString() && service.Mac != null);

        if (known?.Mac != null)
        {
            return known.Mac;
        }

        var mac = await CachedMac(address, interfaceIndex);

        if (mac != null)
        {
            return mac;
        }

        try
        {
            using var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);

            await socket.SendToAsync(new byte[1], new IPEndPoint(address, 9));
        }
        catch (SocketException)
        {
            return null;
        }

        await Task.Delay(TimeSpan.FromMilliseconds(300));

        return await CachedMac(address, interfaceIndex);
    }

    /// <summary>
    /// The DNS domain of each interface's network service, normalized,
    /// from configd's per-service dictionaries: the IPv4 one names the
    /// interface, the DNS one with the same service id holds
    /// <c>DomainName</c>.  Interfaces without a valid one are left out.
    /// </summary>
    public static Dictionary<string, string> ParseServiceDomains(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> values)
    {
        var domains = new Dictionary<string, string>();

        foreach (var (key, ipv4) in values)
        {
            if (!key.EndsWith("/IPv4", StringComparison.Ordinal)
                || !ipv4.TryGetValue("InterfaceName", out var interfaceName)
                || !values.TryGetValue($"{key[..^"/IPv4".Length]}/DNS", out var dns)
                || PlaceHints.Normalize(dns.GetValueOrDefault("DomainName")) is not { } domain)
            {
                continue;
            }

            domains.TryAdd(interfaceName, domain);
        }

        return domains;
    }

    // Where configd cannot be read, the interface's own DNS suffix.  On
    // Windows that is the adapter's; elsewhere .NET reads it from
    // /etc/resolv.conf for every interface alike, and while a tunnel
    // carries the traffic that is likely the VPN's domain, not the
    // network the router is on — no hint then.
    private static string? SuffixDomain(NetworkInterface nic, InternetRoute[] routes)
    {
        if (!OperatingSystem.IsWindows() && routes.Any(route => route.Tunnel))
        {
            return null;
        }

        try
        {
            return PlaceHints.Normalize(nic.GetIPProperties().DnsSuffix);
        }
        catch (Exception exception) when (exception is PlatformNotSupportedException or NetworkInformationException)
        {
            return null;
        }
    }

    /// <summary>
    /// The interfaces configd marks as expensive, from their
    /// <c>State:/Network/Interface/&lt;name&gt;/Link</c> dictionaries.
    /// macOS marks an iPhone's hotspot so, and a cellular modem.
    /// </summary>
    public static HashSet<string> ParseMeteredInterfaces(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> values)
    {
        const string prefix = "State:/Network/Interface/";
        const string suffix = "/Link";

        return values
            .Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal)
                           && pair.Key.EndsWith(suffix, StringComparison.Ordinal)
                           && pair.Key.Length > prefix.Length + suffix.Length
                           && pair.Value.GetValueOrDefault("Expensive") == "true")
            .Select(pair => pair.Key[prefix.Length..^suffix.Length])
            .ToHashSet();
    }

    /// <summary>
    /// The devices NetworkManager calls metered, from <c>nmcli -t -f
    /// GENERAL.DEVICE,GENERAL.METERED device show</c>: a
    /// <c>GENERAL.DEVICE:name</c> line, then <c>GENERAL.METERED:</c>
    /// "yes", or "yes (guessed)" when it took the network's word for it,
    /// as an Android hotspot gives.  Run in the C locale, so the words
    /// are never translated.
    /// </summary>
    public static HashSet<string> ParseNmcliMetered(string output)
    {
        var metered = new HashSet<string>();
        string? device = null;

        foreach (var line in output.Split('\n'))
        {
            var text = line.Trim();

            if (text.StartsWith("GENERAL.DEVICE:", StringComparison.Ordinal))
            {
                device = text["GENERAL.DEVICE:".Length..];
            }
            else if (text.StartsWith("GENERAL.METERED:", StringComparison.Ordinal))
            {
                if (!string.IsNullOrEmpty(device) && text["GENERAL.METERED:".Length..].StartsWith("yes", StringComparison.Ordinal))
                {
                    metered.Add(device);
                }

                device = null;
            }
        }

        return metered;
    }

    private static readonly MeteredMemory WindowsMetered = new();

    // Per router: the cost of the first hop to it.  Windows marks a
    // network metered only when the user sets it or the network
    // advertises a cost; a phone's hotspot is unrestricted otherwise.
    [SupportedOSPlatform("windows")]
    private static bool MeteredOnWindows(IPAddress router, string interfaceName)
    {
        bool? metered;

        try
        {
            metered = NetworkCost.Read(router) is { } cost ? NetworkCost.IsMetered(cost) : null;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            metered = null;
        }

        return WindowsMetered.Update($"{interfaceName} {router}", metered);
    }

    // One call for every device: a call per router would add up to the
    // tool timeout each, and a timeout would flip the metered flag and
    // record a place change that never happened.
    private static async Task<HashSet<string>> ReadMeteredOnLinux()
    {
        var nmcli = FindNmcli();

        if (nmcli == null)
        {
            return [];
        }

        var output = await Run(nmcli, ["-t", "-f", "GENERAL.DEVICE,GENERAL.METERED", "device", "show"], ToolTimeout, cLocale: true);

        return output == null ? [] : ParseNmcliMetered(output);
    }

    // NetworkManager installs nmcli in /usr/bin; a distribution without
    // it has no VPN list or metered flag to give.
    private static string? FindNmcli() =>
        new[] { "/usr/bin/nmcli", "/bin/nmcli", "/usr/local/bin/nmcli" }.FirstOrDefault(File.Exists);

    // configd's routers, DNS domains and metered interfaces; no domains
    // (null) when the store cannot be read, so the caller falls back to
    // the DNS suffix.
    private static (ServiceRouter[] routers, Dictionary<string, string>? domains, HashSet<string> metered) ReadServices()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return ([], null, []);
        }

        var values = SystemConfiguration.ReadValues(
            SystemConfiguration.ServiceIPv4Pattern,
            SystemConfiguration.ServiceDnsPattern,
            SystemConfiguration.InterfaceLinkPattern);

        if (values == null)
        {
            return ([], null, []);
        }

        var routers = values
            .Where(pair => pair.Key.EndsWith("/IPv4", StringComparison.Ordinal))
            .Select(pair => ParseServiceRouter(pair.Value))
            .OfType<ServiceRouter>()
            .ToArray();

        return (routers, ParseServiceDomains(values), ParseMeteredInterfaces(values));
    }

    private static async Task<string?> CachedMac(IPAddress address, int? interfaceIndex)
    {
        if (OperatingSystem.IsLinux())
        {
            // IP address, HW type, Flags, HW address, Mask, Device.
            const string table = "/proc/net/arp";

            if (!File.Exists(table))
            {
                return null;
            }

            var line = (await File.ReadAllLinesAsync(table))
                .Skip(1)
                .FirstOrDefault(entry => entry.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() == address.ToString());

            return line == null ? null : ParseMac(line);
        }

        if (OperatingSystem.IsMacOS())
        {
            try
            {
                return NeighbourCache.Find(address);
            }
            catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
            {
                return null;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            // In-process, where arp.exe was a process of its own, twice
            // when the router had to be looked up again.
            try
            {
                return NeighbourTable.Find(address, interfaceIndex);
            }
            catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
            {
                return null;
            }
        }

        var output = await Run("/usr/sbin/arp", "-n", address.ToString());

        return output == null ? null : ParseMac(output);
    }

    private static async Task<VpnService[]?> ReadVpnServices()
    {
        if (OperatingSystem.IsMacOS())
        {
            try
            {
                return ToVpnServices(SystemConfiguration.ReadConnectionServices());
            }
            catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
            {
                // As when scutil failed: no list, and no VPN flag.
                return null;
            }
        }

        if (OperatingSystem.IsLinux())
        {
            var nmcli = FindNmcli();

            if (nmcli == null)
            {
                return null;
            }

            // ACTIVE is "yes" or "no", or a translation of them outside
            // the C locale.
            var output = await Run(nmcli, ["-t", "-f", "NAME,TYPE,ACTIVE", "connection", "show"], ToolTimeout, cLocale: true);

            return output == null ? null : ParseNmcli(output);
        }

        // Windows lists only its built-in VPN connections; the adapter
        // check above is what finds third-party clients there.
        return null;
    }

    // These tools answer in milliseconds.  One that hangs would hold up
    // the measurement waiting for its place, so past this it is killed
    // and counts as no answer.
    public static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(5);

    // System tools are named by full path where they have a fixed home:
    // a bare name is looked up in the application's own folder first.
    private static Task<string?> Run(string fileName, params string[] arguments) =>
        Run(fileName, arguments, ToolTimeout);

    public static async Task<string?> Run(string fileName, string[] arguments, TimeSpan timeout, bool cLocale = false)
    {
        var info = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        if (cLocale)
        {
            // Untranslated words; LC_ALL overrides LANG and LC_MESSAGES.
            info.Environment["LC_ALL"] = "C";
        }

        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(info);

            if (process == null)
            {
                return null;
            }

            // Closed here, timed out or not: once they are read from,
            // disposing the process leaves them open, and only the
            // finalizer closed them.  Listen runs this every minute and
            // rarely collects, so it held pipe after pipe.
            using var standardOutput = process.StandardOutput;
            using var standardError = process.StandardError;

            var output = standardOutput.ReadToEndAsync();
            var error = standardError.ReadToEndAsync();

            try
            {
                await Task.WhenAll(output, error, process.WaitForExitAsync()).WaitAsync(timeout);
            }
            catch (TimeoutException)
            {
                Kill(process);

                return null;
            }

            return process.ExitCode == 0 ? output.Result : null;
        }
        catch (Win32Exception)
        {
            // Not installed here, like nmcli without NetworkManager.
            return null;
        }
    }

    // The whole tree: a child left behind would keep the output open.
    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or AggregateException)
        {
            // It exited meanwhile, or a child could not be killed; either
            // way there is no answer to wait for.
        }
    }

    [GeneratedRegex(@"(?<![0-9a-f])([0-9a-f]{1,2}[:-]){5}[0-9a-f]{1,2}(?![0-9a-f])", RegexOptions.IgnoreCase)]
    private static partial Regex MacPattern();

    // The display name part of the pattern that read scutil's lines.
    [GeneratedRegex(@"^VPN\s+\([^)]*\)$")]
    private static partial Regex VpnDisplayName();

    [GeneratedRegex(@"(?<!\\):")]
    private static partial Regex NmcliSeparator();
}

public static class PrintNetwork
{
    public static async Task<int> Invoke(bool json)
    {
        var report = await NetworkProbe.Read();

        // The id is the place hash sync sends with location on, so what
        // is printed here can be matched against what the server gets.
        var userId = await Location.ReadUserId();

        report = report with
        {
            Routers = [.. report.Routers.Select(router => router with
            {
                Id = router.Mac == null || userId == null ? null : Location.Hex(Location.ClientHash(userId, router.Mac))
            })]
        };

        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(report, NetworkSourceGenerationContext.Default.NetworkReport));

            return 0;
        }

        foreach (var family in new[] { "IPv4", "IPv6" })
        {
            var route = report.Routes.FirstOrDefault(candidate => candidate.Family == family);

            Console.WriteLine(route == null
                ? $"Internet ({family}) :  No route"
                : $"Internet ({family}) :  {TerminalText.Clean(route.Interface)}, {route.Kind}, local address {route.LocalAddress}");
        }

        if (report.VpnServices == null)
        {
            Console.WriteLine("VPN services    :  Not listed on this platform");
        }
        else if (report.VpnServices.Length == 0)
        {
            Console.WriteLine("VPN services    :  None");
        }
        else
        {
            for (var i = 0; i < report.VpnServices.Length; i++)
            {
                var service = report.VpnServices[i];

                Console.WriteLine($"{(i == 0 ? "VPN services    :  " : "                   ")}{TerminalText.Clean(service.Name)}, {TerminalText.Clean(service.Status)}");
            }
        }

        if (report.Routers.Length == 0)
        {
            Console.WriteLine("Router          :  None found");
        }

        foreach (var router in report.Routers)
        {
            Console.WriteLine(router.Mac == null
                ? $"Router          :  {router.Address} on {TerminalText.Clean(router.Interface)}, hardware address not known yet"
                : router.Id == null
                    ? $"Router          :  {router.Address} on {TerminalText.Clean(router.Interface)}"
                    : $"Router          :  {router.Address} on {TerminalText.Clean(router.Interface)} (hashed id {router.Id})");

            if (router.NetworkLine is { } line)
            {
                Console.WriteLine(line);
            }

            if (router.MakerLine is { } maker)
            {
                Console.WriteLine(maker);
            }
        }

        Console.WriteLine($"Route           :  {TerminalText.Clean(NetworkProbe.DescribeRoute(report.Routes, report.VpnServices))}");

        if (userId != null)
        {
            Console.WriteLine();
            Console.WriteLine("The hashed id represents the router's MAC address. With location on,");
            Console.WriteLine("sync sends it, the network and the VPN state; nothing else here is sent.");
        }

        return 0;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(NetworkReport))]
internal partial class NetworkSourceGenerationContext : JsonSerializerContext;

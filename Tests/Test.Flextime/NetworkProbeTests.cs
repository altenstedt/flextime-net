using System.Diagnostics;
using System.Net.NetworkInformation;
using Flextime.Daemon;

namespace Test.Flextime;

public class NetworkProbeTests
{
    [Theory]
    [InlineData("? (192.168.4.1) at 0:1a:2b:c:d4:e5 on en0 ifscope [ethernet]", "00:1a:2b:0c:d4:e5")]
    [InlineData("  192.168.4.1           00-1a-2b-0c-d4-e5     dynamic", "00:1a:2b:0c:d4:e5")]
    [InlineData("192.168.4.1      0x1         0x2         00:1A:2B:0C:D4:E5     *        wlp2s0", "00:1a:2b:0c:d4:e5")]
    [InlineData("192.168.4.1      0x1         0x0         00:00:00:00:00:00     *        wlp2s0", null)]
    [InlineData("? (192.168.4.1) at (incomplete) on en0 ifscope [ethernet]", null)]
    public void ParseMac(string text, string? expected)
    {
        Assert.Equal(expected, NetworkProbe.ParseMac(text));
    }

    [Fact]
    public void ToVpnServices_keeps_what_scutil_listed_as_a_vpn()
    {
        // As read here on 2026-12-04, scutil --nc list showing the same:
        // a PPP modem, an IPSec service and VPN apps.
        ConnectionService[] services =
        [
            new("Monitor Controls", "PPP --> Monitor Controls", true, ConnectionStatus.Disconnected),
            new("Office", "VPN (com.wireguard.macos)", true, ConnectionStatus.Connected),
            new("A name long enough that scutil cut it off", "VPN (com.example.vpn)", true, ConnectionStatus.Disconnected),
            new("Old office", "IPSec", true, ConnectionStatus.Connected),
            new("Switched off", "VPN (io.tailscale.ipn.macos)", false, ConnectionStatus.Invalid),
            new("Odd", "VPN (com.example.vpn) 2", true, ConnectionStatus.Connected),
        ];

        Assert.Equal(
            [
                new VpnService("Office", "Connected"),
                new VpnService("A name long enough that scutil cut it off", "Disconnected"),
                new VpnService("Switched off", "Invalid"),
            ],
            NetworkProbe.ToVpnServices(services));
    }

    [Theory]
    [InlineData(ConnectionStatus.Connecting, "Connecting")]
    [InlineData(ConnectionStatus.Disconnecting, "Disconnecting")]
    [InlineData((ConnectionStatus)7, "Unknown")]
    public void ToVpnServices_names_the_status_as_scutil_did(ConnectionStatus status, string expected)
    {
        Assert.Equal(expected, NetworkProbe.ToVpnServices([new("Office", "VPN (com.wireguard.macos)", true, status)]).Single().Status);
    }

    // The string values configd holds for a Wi-Fi service, as
    // SCDynamicStoreCopyValue returns them (Addresses and the other
    // arrays are left out by the reader).
    private static Dictionary<string, string> WiFi() => new()
    {
        ["ARPResolvedHardwareAddress"] = "0:1a:2b:c:d4:e5",
        ["ARPResolvedIPAddress"] = "192.168.4.1",
        ["ConfirmedInterfaceName"] = "en0",
        ["InterfaceName"] = "en0",
        ["NetworkSignature"] = "IPv4.Router=192.168.4.1;IPv4.RouterHardwareAddress=0:1a:2b:c:d4:e5",
        ["Router"] = "192.168.4.1",
    };

    [Fact]
    public void ParseServiceRouter()
    {
        Assert.Equal(
            new ServiceRouter("en0", "192.168.4.1", "00:1a:2b:0c:d4:e5"),
            NetworkProbe.ParseServiceRouter(WiFi()));
    }

    [Fact]
    public void ParseServiceRouter_falls_back_to_the_network_signature()
    {
        var ipv4 = WiFi();

        ipv4.Remove("ARPResolvedHardwareAddress");
        ipv4.Remove("ARPResolvedIPAddress");

        Assert.Equal("00:1a:2b:0c:d4:e5", NetworkProbe.ParseServiceRouter(ipv4)?.Mac);
    }

    [Fact]
    public void ParseServiceRouter_ignores_an_address_resolved_for_another_host()
    {
        var ipv4 = WiFi();

        ipv4["ARPResolvedIPAddress"] = "192.168.4.7";
        ipv4["ARPResolvedHardwareAddress"] = "aa:bb:cc:dd:ee:ff";

        Assert.Equal("00:1a:2b:0c:d4:e5", NetworkProbe.ParseServiceRouter(ipv4)?.Mac);
    }

    [Fact]
    public void ParseServiceRouter_router_not_resolved_yet()
    {
        var ipv4 = new Dictionary<string, string>
        {
            ["InterfaceName"] = "en0",
            ["Router"] = "192.168.4.1",
        };

        Assert.Equal(new ServiceRouter("en0", "192.168.4.1", null), NetworkProbe.ParseServiceRouter(ipv4));
    }

    [Fact]
    public void ParseServiceRouter_tunnel_has_no_router()
    {
        var ipv4 = new Dictionary<string, string>
        {
            ["InterfaceName"] = "utun4",
        };

        Assert.Null(NetworkProbe.ParseServiceRouter(ipv4));
    }

    [Fact]
    public void ParseServiceRouter_tunnel_router_has_no_hardware_address()
    {
        // Some VPN clients name a router for their tunnel; there is no
        // link layer behind it, so no hardware address either.
        var ipv4 = new Dictionary<string, string>
        {
            ["InterfaceName"] = "utun4",
            ["Router"] = "10.8.0.1",
        };

        Assert.Null(NetworkProbe.ParseServiceRouter(ipv4)?.Mac);
    }

    [Fact]
    public void ParseNmcli()
    {
        const string text = "Home Wi-Fi:802-11-wireless:yes\nOffice\\: Stockholm:vpn:no\nwg0:wireguard:yes\n";

        var services = NetworkProbe.ParseNmcli(text);

        Assert.Equal(
            [new VpnService("Office: Stockholm", "Disconnected"), new VpnService("wg0", "Connected")],
            services);
    }

    [Fact]
    public void ParseMeteredInterfaces_reads_expensive_links()
    {
        // As configd answered on an iPhone's hotspot, 2026-11-04.
        var values = new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            ["State:/Network/Interface/en0/Link"] = new Dictionary<string, string> { ["Active"] = "true", ["Expensive"] = "true" },
            ["State:/Network/Interface/en5/Link"] = new Dictionary<string, string> { ["Active"] = "true", ["Expensive"] = "false" },
            ["State:/Network/Interface/en6/Link"] = new Dictionary<string, string> { ["Active"] = "true" },
            ["State:/Network/Service/A/IPv4"] = new Dictionary<string, string> { ["Expensive"] = "true" },
        };

        Assert.Equal(["en0"], NetworkProbe.ParseMeteredInterfaces(values));
    }

    [Fact]
    public void ParseNmcliMetered_reads_every_device()
    {
        const string text =
            "GENERAL.DEVICE:wlp2s0\nGENERAL.METERED:yes (guessed)\n\n" +
            "GENERAL.DEVICE:enp0s31f6\nGENERAL.METERED:no (guessed)\n\n" +
            "GENERAL.DEVICE:wwan0\nGENERAL.METERED:yes\n\n" +
            "GENERAL.DEVICE:lo\nGENERAL.METERED:unknown\n" +
            "GENERAL.METERED:yes\n";

        Assert.Equal(["wlp2s0", "wwan0"], NetworkProbe.ParseNmcliMetered(text).Order());
    }

    [Theory]
    [InlineData("utun4", NetworkInterfaceType.Unknown, "utun4", true)]
    [InlineData("en0", NetworkInterfaceType.Wireless80211, "en0", false)]
    [InlineData("wg0", NetworkInterfaceType.Unknown, "wg0", true)]
    [InlineData("tailscale0", NetworkInterfaceType.Unknown, "tailscale0", true)]
    [InlineData("wlp2s0", NetworkInterfaceType.Wireless80211, "wlp2s0", false)]
    [InlineData("Ethernet 2", NetworkInterfaceType.Ethernet, "Cisco AnyConnect Secure Mobility Client Virtual Miniport Adapter", true)]
    [InlineData("Ethernet", NetworkInterfaceType.Ethernet, "Intel(R) Ethernet Connection I219-LM", false)]
    [InlineData("Local Area Connection", NetworkInterfaceType.Ppp, "WAN Miniport (PPTP)", true)]
    public void IsTunnel(string name, NetworkInterfaceType type, string description, bool expected)
    {
        Assert.Equal(expected, NetworkProbe.IsTunnel(name, type, description));
    }

    [Fact]
    public void DescribeRoute_names_the_tunnel()
    {
        var text = NetworkProbe.DescribeRoute(
            [new InternetRoute("IPv4", "10.0.0.2", "utun4", "Tunnel", true)], null);

        Assert.Equal("Internet traffic goes through utun4, a VPN or other tunnel.", text);
    }

    [Fact]
    public void DescribeRoute_names_a_split_tunnel_vpn()
    {
        var text = NetworkProbe.DescribeRoute(
            [new InternetRoute("IPv4", "192.168.4.20", "en0", "Wi-Fi", false)],
            [new VpnService("Tailscale", "Connected")]);

        Assert.Contains("Tailscale carries only its own networks", text);
    }

    [Fact]
    public void DescribeRoute_offline()
    {
        Assert.Equal("No route to the internet.", NetworkProbe.DescribeRoute([], null));
    }

    [Fact]
    public void ParseServiceDomains_joins_the_dns_domain_to_the_interface_by_service()
    {
        var values = new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            ["State:/Network/Service/A/IPv4"] = new Dictionary<string, string> { ["InterfaceName"] = "en0", ["Router"] = "192.168.4.1" },
            ["State:/Network/Service/A/DNS"] = new Dictionary<string, string> { ["DomainName"] = "Omegapoint.se." },
            ["State:/Network/Service/B/IPv4"] = new Dictionary<string, string> { ["InterfaceName"] = "utun4" },
            ["State:/Network/Service/B/DNS"] = new Dictionary<string, string> { ["DomainName"] = "vpn.example" },
            ["State:/Network/Service/C/IPv4"] = new Dictionary<string, string> { ["InterfaceName"] = "en5" },
            ["State:/Network/Service/C/DNS"] = new Dictionary<string, string> { ["DomainName"] = "bad domain" },
            ["State:/Network/Service/D/IPv4"] = new Dictionary<string, string> { ["InterfaceName"] = "en6" },
        };

        Assert.Equal(
            new Dictionary<string, string> { ["en0"] = "omegapoint.se", ["utun4"] = "vpn.example" },
            NetworkProbe.ParseServiceDomains(values));
    }

    [Fact]
    public async Task A_tool_that_answers_in_time_is_read()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "No /bin/sh on Windows.");

        Assert.Equal("yes\n", await NetworkProbe.Run("/bin/sh", ["-c", "echo yes"], TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task A_tool_that_hangs_is_killed_with_its_children()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "No /bin/sh on Windows.");

        var file = Path.Combine(Path.GetTempPath(), $"flextime-probe-tests-{Guid.NewGuid():N}");

        try
        {
            // A child that holds the output open, as a hung helper might.
            var started = Stopwatch.StartNew();
            var output = await NetworkProbe.Run("/bin/sh", ["-c", $"sleep 60 & echo $! > '{file}'; wait"], TimeSpan.FromMilliseconds(500));

            Assert.Null(output);
            Assert.InRange(started.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));

            var child = int.Parse(await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));

            // Killed, but the kernel may take a moment to say so.
            var deadline = Stopwatch.StartNew();

            while (IsRunning(child) && deadline.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }

            Assert.False(IsRunning(child));
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static bool IsRunning(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);

            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}

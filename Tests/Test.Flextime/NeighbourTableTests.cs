using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Flextime.Daemon;

namespace Test.Flextime;

/// <summary>
/// The neighbour table on Windows, read in-process where arp.exe was
/// started: the same address in the same form, so places keep their hash.
/// </summary>
public class NeighbourTableTests
{
    private static readonly IPAddress Router = IPAddress.Parse("192.168.1.1");

    private static NeighbourTable.Row Row(IPAddress address, byte[] mac, int state = NeighbourTable.Reachable, ushort family = NeighbourTable.AddressFamilyInet, uint interfaceIndex = 0)
    {
        var row = new NeighbourTable.Row
        {
            Address = new NeighbourTable.SocketAddress { Family = family, Ipv4Address = BitConverter.ToUInt32(address.GetAddressBytes()) },
            InterfaceIndex = interfaceIndex,
            PhysicalAddressLength = (uint)mac.Length,
            State = state,
        };

        mac.CopyTo(row.PhysicalAddress);

        return row;
    }

    private static readonly byte[] Mac = [0x6E, 0x63, 0xF8, 0x07, 0x93, 0xB6];

    [Fact]
    public void The_row_has_the_layout_of_MIB_IPNET_ROW2()
    {
        // netioapi.h: the same on 32 and 64 bits, the NET_LUID aligned to 8
        // on both.
        Assert.Equal(88, Marshal.SizeOf<NeighbourTable.Row>());
        Assert.Equal(28, Marshal.SizeOf<NeighbourTable.SocketAddress>());
        Assert.Equal(0, (int)Marshal.OffsetOf<NeighbourTable.Row>(nameof(NeighbourTable.Row.Address)));
        Assert.Equal(28, (int)Marshal.OffsetOf<NeighbourTable.Row>(nameof(NeighbourTable.Row.InterfaceIndex)));
        Assert.Equal(32, (int)Marshal.OffsetOf<NeighbourTable.Row>(nameof(NeighbourTable.Row.InterfaceLuid)));
        Assert.Equal(40, (int)Marshal.OffsetOf<NeighbourTable.Row>(nameof(NeighbourTable.Row.PhysicalAddress)));
        Assert.Equal(72, (int)Marshal.OffsetOf<NeighbourTable.Row>(nameof(NeighbourTable.Row.PhysicalAddressLength)));
        Assert.Equal(76, (int)Marshal.OffsetOf<NeighbourTable.Row>(nameof(NeighbourTable.Row.State)));
        Assert.Equal(80, (int)Marshal.OffsetOf<NeighbourTable.Row>(nameof(NeighbourTable.Row.Flags)));
        Assert.Equal(84, (int)Marshal.OffsetOf<NeighbourTable.Row>(nameof(NeighbourTable.Row.ReachabilityTime)));
        Assert.Equal(4, (int)Marshal.OffsetOf<NeighbourTable.SocketAddress>(nameof(NeighbourTable.SocketAddress.Ipv4Address)));
        Assert.Equal(8, NeighbourTable.TableRowsOffset);
    }

    [Fact]
    public void The_address_is_written_as_the_arp_output_was_parsed()
    {
        // As arp -a printed it on Windows: what places were hashed from.
        var parsed = NetworkProbe.ParseMac("  192.168.1.1           6e-63-f8-07-93-b6     dynamic   ");

        Assert.Equal("6e:63:f8:07:93:b6", parsed);
        Assert.Equal(parsed, NeighbourTable.Format(Mac));
        Assert.Equal(parsed, NeighbourTable.Pick([Row(Router, Mac)], Router));
    }

    [Theory]
    [InlineData(NeighbourTable.Probe, true)]
    [InlineData(NeighbourTable.Delay, true)]
    [InlineData(NeighbourTable.Stale, true)]
    [InlineData(NeighbourTable.Reachable, true)]
    [InlineData(NeighbourTable.Permanent, true)]
    [InlineData(NeighbourTable.Incomplete, false)]
    [InlineData(NeighbourTable.Unreachable, false)]
    public void Only_a_state_that_holds_an_address_counts(int state, bool found)
    {
        Assert.Equal(found, NeighbourTable.Pick([Row(Router, Mac, state)], Router) != null);
    }

    [Fact]
    public void Other_addresses_families_and_lengths_are_passed_over()
    {
        Assert.Null(NeighbourTable.Pick([Row(IPAddress.Parse("192.168.1.2"), Mac)], Router));
        Assert.Null(NeighbourTable.Pick([Row(Router, Mac, family: 23)], Router));
        Assert.Null(NeighbourTable.Pick([Row(Router, Mac[..4])], Router));
        Assert.Equal("6e:63:f8:07:93:b6", NeighbourTable.Pick([Row(IPAddress.Parse("10.0.0.1"), [1, 2, 3, 4, 5, 6]), Row(Router, Mac)], Router));
    }

    private static readonly byte[] OtherMac = [0x02, 0x11, 0x22, 0x33, 0x44, 0x55];

    [Fact]
    public void The_row_on_the_probed_interface_is_taken_first()
    {
        // Two adapters, each with a router at 192.168.1.1: a docked
        // laptop on Ethernet and Wi-Fi in two networks, say.
        NeighbourTable.Row[] rows = [Row(Router, OtherMac, interfaceIndex: 7), Row(Router, Mac, interfaceIndex: 12)];

        Assert.Equal("6e:63:f8:07:93:b6", NeighbourTable.Pick(rows, Router, 12));
        Assert.Equal("02:11:22:33:44:55", NeighbourTable.Pick(rows, Router, 7));
    }

    [Fact]
    public void Without_a_row_on_the_interface_the_first_row_is_taken()
    {
        NeighbourTable.Row[] rows = [Row(Router, OtherMac, interfaceIndex: 7), Row(Router, Mac, interfaceIndex: 12)];

        // As arp -a did: no index, or one with no row for the router.
        Assert.Equal("02:11:22:33:44:55", NeighbourTable.Pick(rows, Router));
        Assert.Equal("02:11:22:33:44:55", NeighbourTable.Pick(rows, Router, 3));

        // An unusable row on the interface does not hide a usable one elsewhere.
        Assert.Equal("6e:63:f8:07:93:b6", NeighbourTable.Pick([Row(Router, OtherMac, NeighbourTable.Incomplete, interfaceIndex: 3), Row(Router, Mac, interfaceIndex: 12)], Router, 3));
    }

    [Fact]
    public void All_zeros_and_broadcast_name_no_router()
    {
        Assert.Null(NeighbourTable.Pick([Row(Router, [0, 0, 0, 0, 0, 0])], Router));
        Assert.Null(NeighbourTable.Pick([Row(Router, [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF])], Router));
    }

    [Fact]
    public void The_table_gives_what_arp_gives()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "GetIpNetTable2 is Windows.");

        var gateway = NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.OperationalStatus == OperationalStatus.Up)
            .SelectMany(nic => nic.GetIPProperties().GatewayAddresses)
            .Select(gateway => gateway.Address)
            .FirstOrDefault(address => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !address.Equals(IPAddress.Any));

        Assert.SkipWhen(gateway == null, "No IPv4 gateway.");

        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "arp.exe"), ["-a", gateway!.ToString()]) { RedirectStandardOutput = true };
        using var arp = Process.Start(info)!;
        var output = arp.StandardOutput.ReadToEnd();
        arp.WaitForExit();
        var expected = NetworkProbe.ParseMac(output);

        Assert.SkipWhen(expected == null, "arp has no entry for the gateway.");
        Assert.Equal(expected, NeighbourTable.Find(gateway));
    }
}

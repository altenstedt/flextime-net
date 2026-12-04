using System.Buffers.Binary;
using System.Net;
using Flextime.Daemon;

namespace Test.Flextime;

public class NeighbourCacheTests
{
    private static readonly IPAddress Router = IPAddress.Parse("192.168.4.1");

    // One RTM_GET message of a NET_RT_FLAGS dump as macOS writes it: the
    // 92-byte rt_msghdr, a 16-byte sockaddr_inarp, then a sockaddr_dl
    // with the interface name before the hardware address.
    private static byte[] Entry(string address, byte[] hardware, string name = "en0", byte destinationLength = 16)
    {
        var link = new List<byte> { 0, 18, 14, 0, 6, (byte)name.Length, (byte)hardware.Length, 0 };
        link.AddRange(name.Select(c => (byte)c));
        link.AddRange(hardware);

        while (link.Count < 20 || link.Count % 4 != 0)
        {
            link.Add(0);
        }

        link[0] = (byte)link.Count;

        var destinationSize = destinationLength == 0 ? 4 : 1 + ((destinationLength - 1) | 3);
        var message = new byte[92 + destinationSize + link.Count];

        BinaryPrimitives.WriteUInt16LittleEndian(message, (ushort)message.Length);
        message[2] = 5;
        message[3] = 4;
        message[92] = destinationLength;
        message[93] = 2;
        IPAddress.Parse(address).GetAddressBytes().CopyTo(message, 96);
        link.CopyTo(message, 92 + destinationSize);

        return message;
    }

    private static byte[] Dump(params byte[][] entries) => entries.SelectMany(entry => entry).ToArray();

    private static readonly byte[] Mac = [0x00, 0x1a, 0x2b, 0x0c, 0xd4, 0xe5];

    [Fact]
    public void Finds_the_routers_address()
    {
        var dump = Dump(
            Entry("192.168.4.20", [0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xff]),
            Entry("192.168.4.1", Mac),
            Entry("192.168.4.28", [0x11, 0x22, 0x33, 0x44, 0x55, 0x66]));

        Assert.Equal("00:1a:2b:0c:d4:e5", NeighbourCache.FindMac(dump, Router));
    }

    [Fact]
    public void Passes_over_an_incomplete_entry_as_arp_printed_it()
    {
        // arp printed "(incomplete)" for the first and the address of the
        // second, scoped one; the probe took the first address printed.
        var dump = Dump(Entry("192.168.4.1", []), Entry("192.168.4.1", Mac, "en5"));

        Assert.Equal("00:1a:2b:0c:d4:e5", NeighbourCache.FindMac(dump, Router));
    }

    [Fact]
    public void An_incomplete_entry_alone_is_no_address()
    {
        Assert.Null(NeighbourCache.FindMac(Entry("192.168.4.1", []), Router));
    }

    [Fact]
    public void No_entry_is_no_address()
    {
        Assert.Null(NeighbourCache.FindMac(Entry("192.168.4.20", Mac), Router));
        Assert.Null(NeighbourCache.FindMac([], Router));
    }

    [Fact]
    public void An_address_of_zeros_is_none_and_decides()
    {
        var dump = Dump(Entry("192.168.4.1", [0, 0, 0, 0, 0, 0]), Entry("192.168.4.1", Mac, "en5"));

        Assert.Null(NeighbourCache.FindMac(dump, Router));
    }

    [Fact]
    public void A_longer_address_gives_its_first_six_bytes_as_arp_output_did()
    {
        Assert.Equal("00:1a:2b:0c:d4:e5", NeighbourCache.FindMac(Entry("192.168.4.1", [.. Mac, 0x01, 0x02]), Router));
    }

    [Fact]
    public void A_shorter_destination_is_rounded_up_to_four_bytes()
    {
        // The kernel trims trailing zero bytes off a sockaddr; arp's
        // SA_SIZE rounds what is left up to four.
        Assert.Equal("00:1a:2b:0c:d4:e5", NeighbourCache.FindMac(Entry("192.168.4.1", Mac, destinationLength: 8), Router));
    }

    [Fact]
    public void A_cut_off_dump_is_no_address()
    {
        var dump = Dump(Entry("192.168.4.20", Mac), Entry("192.168.4.1", Mac));

        Assert.Null(NeighbourCache.FindMac(dump.AsSpan(0, dump.Length - 30), Router));

        var wrongVersion = Entry("192.168.4.1", Mac);
        wrongVersion[2] = 4;

        Assert.Null(NeighbourCache.FindMac(wrongVersion, Router));
    }

    [Fact]
    public void Matches_the_live_table_on_macOS()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "The sysctl dump is read on macOS only.");

        // Not an address on any network: no entry, and no exception.
        Assert.Null(NeighbourCache.Find(IPAddress.Parse("203.0.113.77")));
        Assert.Null(NeighbourCache.Find(IPAddress.Parse("2001:db8::1")));
    }
}

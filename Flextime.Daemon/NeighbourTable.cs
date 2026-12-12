using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Flextime.Daemon;

/// <summary>
/// The IPv4 neighbour table on Windows, read in-process with
/// GetIpNetTable2, the table <c>arp -a</c> prints.  Listen started
/// arp.exe for it, twice when the router had to be looked up again.
/// </summary>
/// <remarks>
/// Only read: ResolveIpNetEntry2 would send its own ARP request and can
/// block, where the probe already sends one datagram to the router and
/// reads again.  The layouts are those of netioapi.h and ws2ipdef.h.
/// </remarks>
public static class NeighbourTable
{
    /// <summary>
    /// The hardware address <c>arp -a <paramref name="address"/></c>
    /// would have given, formatted as <see cref="NetworkProbe.ParseMac"/>
    /// formats it; null when there is no usable entry or the table cannot
    /// be read.  The row on <paramref name="interfaceIndex"/> first, when
    /// given: two adapters can each have a router at the same address.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static string? Find(IPAddress address, int? interfaceIndex = null)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return null;
        }

        if (GetIpNetTable2(AddressFamilyInet, out var table) != 0 || table == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var count = Marshal.ReadInt32(table);
            var rows = new Row[count];

            for (var i = 0; i < count; i++)
            {
                rows[i] = Marshal.PtrToStructure<Row>(table + TableRowsOffset + i * RowSize);
            }

            return Pick(rows, address, interfaceIndex);
        }
        finally
        {
            FreeMibTable(table);
        }
    }

    /// <summary>
    /// The hardware address of <paramref name="address"/> among
    /// <paramref name="rows"/>: an IPv4 row for it in a state that holds a
    /// known address, six bytes long, neither all zeros nor broadcast.
    /// The one on <paramref name="interfaceIndex"/> if there is one, else
    /// the first, as <c>arp -a</c> printed it.
    /// </summary>
    public static string? Pick(IEnumerable<Row> rows, IPAddress address, int? interfaceIndex = null)
    {
        var wanted = BitConverter.ToUInt32(address.GetAddressBytes());
        string? first = null;

        foreach (var row in rows)
        {
            if (row.Address.Family != AddressFamilyInet
                || row.Address.Ipv4Address != wanted
                || row.PhysicalAddressLength != 6
                || row.State is not (Probe or Delay or Stale or Reachable or Permanent))
            {
                continue;
            }

            if (Format(row.PhysicalAddress[..6]) is not { } mac)
            {
                continue;
            }

            if (interfaceIndex == null || row.InterfaceIndex == interfaceIndex)
            {
                return mac;
            }

            first ??= mac;
        }

        return first;
    }

    /// <summary>
    /// Lowercase hex pairs joined by colons, as ParseMac gives them, so a
    /// place keeps its hash whichever way the address was read; null for
    /// all zeros or broadcast, which name no router.
    /// </summary>
    public static string? Format(ReadOnlySpan<byte> bytes)
    {
        if (!bytes.ContainsAnyExcept((byte)0) || !bytes.ContainsAnyExcept((byte)0xFF))
        {
            return null;
        }

        return string.Join(':', bytes.ToArray().Select(part => part.ToString("x2")));
    }

    public const ushort AddressFamilyInet = 2;

    // NL_NEIGHBOR_STATE.
    public const int Unreachable = 0;
    public const int Incomplete = 1;
    public const int Probe = 2;
    public const int Delay = 3;
    public const int Stale = 4;
    public const int Reachable = 5;
    public const int Permanent = 6;

    // MIB_IPNET_TABLE2: ULONG NumEntries, then the rows, aligned for the
    // NET_LUID in each.
    public const int TableRowsOffset = 8;
    public static int RowSize => Marshal.SizeOf<Row>();

    /// <summary>SOCKADDR_INET: a 28-byte union of SOCKADDR_IN and SOCKADDR_IN6.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 28)]
    public struct SocketAddress
    {
        [FieldOffset(0)] public ushort Family;

        // SOCKADDR_IN: family, port, then the address in network order.
        [FieldOffset(4)] public uint Ipv4Address;
    }

    [InlineArray(32)]
    public struct PhysicalAddressBytes
    {
        private byte first;
    }

    /// <summary>MIB_IPNET_ROW2, 88 bytes on 32 and 64 bits alike.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Row
    {
        public SocketAddress Address;
        public uint InterfaceIndex;
        public ulong InterfaceLuid;
        public PhysicalAddressBytes PhysicalAddress;
        public uint PhysicalAddressLength;
        public int State;
        public byte Flags;
        public uint ReachabilityTime;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int GetIpNetTable2(ushort family, out IntPtr table);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern void FreeMibTable(IntPtr memory);
}

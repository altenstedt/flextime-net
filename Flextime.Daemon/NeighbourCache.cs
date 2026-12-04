using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Flextime.Daemon;

/// <summary>
/// The IPv4 neighbour cache on macOS, read the way <c>arp -n</c> reads it:
/// a routing-table dump of the link-layer entries (sysctl NET_RT_FLAGS
/// with RTF_LLINFO).  Listen started arp for it, twice when the router
/// had to be looked up again.
/// </summary>
/// <remarks>
/// search() and print_lladdr() in arp.tproj/arp.c of
/// apple-oss-distributions/network_cmds; the layouts are those of
/// net/route.h and net/if_dl.h.
/// </remarks>
public static unsafe partial class NeighbourCache
{
    // sizeof(struct rt_msghdr): fixed by RTM_VERSION 5, the version every
    // macOS release has used.
    private const int MessageHeaderLength = 92;
    private const byte RouteMessageVersion = 5;

    /// <summary>
    /// The hardware address <c>arp -n <paramref name="address"/></c>
    /// would have given, normalized as <see cref="NetworkProbe.ParseMac"/>
    /// does; null when there is no entry, it is incomplete, or the table
    /// cannot be read.
    /// </summary>
    [SupportedOSPlatform("macos")]
    public static string? Find(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return null;
        }

        var dump = ReadDump();

        return dump == null ? null : FindMac(dump, address);
    }

    /// <summary>
    /// What arp printed for the entries of <paramref name="address"/> in
    /// a dump, read as the probe read its output: the first entry with a
    /// hardware address decides, and one of all zeros counts as none.
    /// </summary>
    public static string? FindMac(ReadOnlySpan<byte> dump, IPAddress address)
    {
        Span<byte> wanted = stackalloc byte[4];

        if (!address.TryWriteBytes(wanted, out var written) || written != 4)
        {
            return null;
        }

        var offset = 0;

        while (dump.Length - offset >= MessageHeaderLength)
        {
            var message = dump[offset..];
            var length = BinaryPrimitives.ReadUInt16LittleEndian(message);

            // A dump the kernel wrote is whole; anything else is not read
            // on from, and counts as no entry.
            if (length < MessageHeaderLength || length > message.Length || message[2] != RouteMessageVersion)
            {
                return null;
            }

            offset += length;

            var entry = message[..length];

            if (LinkAddress(entry, wanted) is { } text)
            {
                return NetworkProbe.ParseMac(text);
            }
        }

        return null;
    }

    // The entry's hardware address as arp prints it, "%x" a byte joined
    // by colons, when it is for the address and has one; arp printed
    // "(incomplete)" for an entry without, which the probe passed over.
    private static string? LinkAddress(ReadOnlySpan<byte> entry, ReadOnlySpan<byte> wanted)
    {
        // struct sockaddr_inarp: sin_len, sin_family, sin_port, sin_addr.
        var destination = entry[MessageHeaderLength..];

        if (destination.Length < 8 || !destination.Slice(4, 4).SequenceEqual(wanted))
        {
            return null;
        }

        // struct sockaddr_dl follows, at the destination's length
        // rounded up to four bytes: sdl_len, sdl_family, sdl_index,
        // sdl_type, sdl_nlen, sdl_alen, sdl_slen, then sdl_data with the
        // name before the address.
        var link = destination[RoundUp(destination[0])..];

        if (link.Length < 8)
        {
            return null;
        }

        int nameLength = link[5];
        int addressLength = link[6];

        // Fewer than six bytes printed no address the probe took.
        if (addressLength < 6 || 8 + nameLength + addressLength > link.Length)
        {
            return null;
        }

        var builder = new StringBuilder(addressLength * 3);

        foreach (var part in link.Slice(8 + nameLength, addressLength))
        {
            if (builder.Length > 0)
            {
                builder.Append(':');
            }

            builder.Append(part.ToString("x", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    // SA_SIZE in arp.c: a length of zero still takes four bytes.
    private static int RoundUp(int length) => length == 0 ? 4 : 1 + ((length - 1) | 3);

    [SupportedOSPlatform("macos")]
    private static byte[]? ReadDump()
    {
        // CTL_NET, PF_ROUTE, 0, AF_INET, NET_RT_FLAGS, RTF_LLINFO.
        ReadOnlySpan<int> name = [4, 17, 0, 2, 2, 0x400];

        // The table can grow between asking its size and reading it.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            nuint size = 0;

            fixed (int* names = name)
            {
                if (sysctl(names, (uint)name.Length, null, &size, null, 0) != 0)
                {
                    return null;
                }

                var buffer = new byte[(int)size + 4096];

                size = (nuint)buffer.Length;

                fixed (byte* pointer = buffer)
                {
                    if (sysctl(names, (uint)name.Length, pointer, &size, null, 0) == 0)
                    {
                        return buffer[..(int)size];
                    }
                }

                // ENOMEM: it grew past the slack.
                if (Marshal.GetLastPInvokeError() != 12)
                {
                    return null;
                }
            }
        }

        return null;
    }

    [LibraryImport("/usr/lib/libSystem.B.dylib", SetLastError = true)]
    private static partial int sysctl(int* name, uint nameLength, void* oldValue, nuint* oldLength, void* newValue, nuint newLength);
}

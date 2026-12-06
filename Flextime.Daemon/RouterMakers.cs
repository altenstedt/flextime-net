namespace Flextime.Daemon;

public enum MakerKind
{
    // Office or home network equipment, which stays where it is.
    Network,

    // A phone maker: often a hotspot, which travels with the computer.
    Phone,

    // A router made to be carried.
    Travel,

    // Wi-Fi on board a train, bus or plane: each vehicle is a place.
    OnBoard,

    // The network of a virtual machine, the same wherever the host is.
    Virtual,
}

/// <summary>
/// Who made a router, from the first three bytes of its hardware
/// address.  Only shown on this computer: sync sends the hashed id and
/// never the address or the maker.  The list is built in and short on
/// purpose (tools/router-makers.py), so most makers read as unknown.
/// </summary>
public static partial class RouterMakers
{
    private static readonly Lazy<byte[]> Table = new(() => Convert.FromBase64String(Packed));

    /// <summary>The maker of a lowercase, colon-separated address, or null when not in the list.</summary>
    public static (string Name, MakerKind Kind)? Find(string mac) =>
        Prefix(mac) is { } prefix ? Find(prefix) : null;

    private static (string Name, MakerKind Kind)? Find(int prefix)
    {
        var table = Table.Value;
        var low = 0;
        var high = table.Length / 4 - 1;

        while (low <= high)
        {
            var middle = (low + high) / 2;
            var at = middle * 4;
            var candidate = (table[at] << 16) | (table[at + 1] << 8) | table[at + 2];

            if (candidate == prefix)
            {
                return Makers[table[at + 3]];
            }

            if (candidate < prefix)
            {
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return null;
    }

    // The two flag bits of the first byte.  I/G, the lowest, marks a
    // group (multicast) address, which no router answers with.  U/L,
    // the next, marks an address set locally instead of one the maker
    // was assigned: a phone's random hotspot address, or one a router
    // made for a bridge or VLAN by setting the bit on its own address.
    private const int GroupBit = 0x010000;
    private const int LocalBit = 0x020000;

    /// <summary>The I/G bit is set: a group address, never a router's own.</summary>
    public static bool IsGroup(string mac) => Prefix(mac) is { } prefix && (prefix & GroupBit) != 0;

    /// <summary>The U/L bit is set: the address was set locally and names no maker by itself.</summary>
    public static bool IsLocal(string mac) => Prefix(mac) is { } prefix && (prefix & LocalBit) != 0;

    /// <summary>
    /// The maker of network equipment whose assigned address this is
    /// with the U/L bit set, as UniFi gateways answer on their LAN; null
    /// otherwise.  Only network makers count: a phone's random hotspot
    /// address lands on a listed prefix about once in 750 (5,553 of the
    /// 2^22 prefixes), and naming a network maker then misleads less
    /// than naming a phone maker for a router that stays put.
    /// </summary>
    public static (string Name, MakerKind Kind)? FindDerived(string mac)
    {
        if (Prefix(mac) is not { } prefix || (prefix & (GroupBit | LocalBit)) != LocalBit)
        {
            return null;
        }

        return Find(prefix & ~LocalBit) is { Kind: MakerKind.Network } maker ? maker : null;
    }

    /// <summary>The text after "Router maker :", or null when the address is not known.</summary>
    public static string? Describe(string? mac)
    {
        if (mac == null)
        {
            return null;
        }

        if (IsGroup(mac))
        {
            return "Unknown, I/G bit 1 (group address)";
        }

        // QEMU's prefix is locally administered too, so look it up first.
        if (Find(mac) is { } maker)
        {
            return maker.Kind switch
            {
                MakerKind.Phone => $"{maker.Name}, often a phone's hotspot that travels with you",
                MakerKind.Travel => $"{maker.Name}, a travel router that goes where you go",
                MakerKind.OnBoard => $"{maker.Name}, Wi-Fi on board a train, bus or plane",
                MakerKind.Virtual => $"{maker.Name}, a virtual machine's network",
                _ => maker.Name,
            };
        }

        if (FindDerived(mac) is { } derived)
        {
            return $"{derived.Name}, with U/L bit 1 (locally administered) read as 0";
        }

        return IsLocal(mac) ? "Unknown, U/L bit 1 (locally administered)" : "Unknown";
    }

    private static int? Prefix(string mac)
    {
        var parts = mac.Split(':');

        if (parts.Length < 3)
        {
            return null;
        }

        var prefix = 0;

        foreach (var part in parts.AsSpan(0, 3))
        {
            if (!byte.TryParse(part, System.Globalization.NumberStyles.HexNumber, null, out var value))
            {
                return null;
            }

            prefix = (prefix << 8) | value;
        }

        return prefix;
    }
}

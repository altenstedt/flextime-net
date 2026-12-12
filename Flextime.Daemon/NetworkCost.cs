using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Flextime.Daemon;

/// <summary>
/// Whether Windows calls the network to a router metered: the cost the
/// Network List Manager gives the first hop to that address, which is
/// what the "Metered connection" switch sets.
/// </summary>
/// <remarks>
/// INetworkCostManager is a plain IUnknown interface (netlistmgr.idl),
/// called through its vtable and released at once: no runtime wrapper.
/// The other Network List Manager interfaces are IDispatch duals, which
/// the COM source generator cannot declare.  No COM initialization: the
/// process is in the multithreaded apartment.
/// </remarks>
public static unsafe class NetworkCost
{
    // NLM_CONNECTION_COST: the level in the low 16 bits, flags above.
    public const uint Unknown = 0;
    public const uint Unrestricted = 1;
    public const uint Fixed = 2;
    public const uint Variable = 4;
    public const uint LevelMask = 0xFFFF;

    /// <summary>
    /// Metered for a fixed or variable cost, not for an unrestricted one,
    /// whatever the flags (roaming, over the limit) say; null for an
    /// unknown cost, as right after joining a network.
    /// </summary>
    public static bool? IsMetered(uint cost) => (cost & LevelMask) switch
    {
        Unknown => null,
        var level => (level & (Fixed | Variable)) != 0,
    };

    /// <summary>
    /// The cost of reaching <paramref name="destination"/>, an IPv4
    /// address; null when it cannot be read.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static uint? Read(IPAddress destination) => Read(destination, out _);

    /// <summary>
    /// <see cref="Read(IPAddress)"/>, saying which step failed when it
    /// gives null, with its HRESULT: for a test on a machine where it does.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static uint? Read(IPAddress destination, out string? failure)
    {
        failure = null;

        if (destination.AddressFamily != AddressFamily.InterNetwork)
        {
            failure = "not an IPv4 address";
            return null;
        }

        var clsid = NetworkListManager;
        var iid = INetworkCostManager;

        var created = CoCreateInstance(&clsid, IntPtr.Zero, ClassContextAll, &iid, out var manager);

        if (created < 0 || manager == IntPtr.Zero)
        {
            failure = $"CoCreateInstance 0x{created:x8}";
            return null;
        }

        var vtable = *(IntPtr**)manager;

        try
        {
            var address = SocketAddress(destination);
            uint cost;

            // Slot 3, after IUnknown's three: HRESULT GetCost(DWORD*, NLM_SOCKADDR*).
            var getCost = (delegate* unmanaged[Stdcall]<IntPtr, uint*, NlmSocketAddress*, int>)vtable[3];

            var result = getCost(manager, &cost, &address);

            if (result != 0)
            {
                failure = $"GetCost 0x{result:x8}";
                return null;
            }

            return cost;
        }
        finally
        {
            // Slot 2: IUnknown::Release.
            ((delegate* unmanaged[Stdcall]<IntPtr, uint>)vtable[2])(manager);
        }
    }

    /// <summary>
    /// An NLM_SOCKADDR holding a SOCKADDR_IN: AF_INET, port 0, then the
    /// address in network order.
    /// </summary>
    public static NlmSocketAddress SocketAddress(IPAddress address)
    {
        var result = new NlmSocketAddress();
        Span<byte> bytes = result.Data;

        bytes[0] = (byte)AddressFamily.InterNetwork;
        address.GetAddressBytes().CopyTo(bytes[4..]);

        return result;
    }

    /// <summary>NLM_SOCKADDR: 128 bytes, a SOCKADDR_IN or SOCKADDR_IN6 at the start.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NlmSocketAddress
    {
        public SocketAddressBytes Data;
    }

    [System.Runtime.CompilerServices.InlineArray(128)]
    public struct SocketAddressBytes
    {
        private byte first;
    }

    private const uint ClassContextAll = 0x17;

    private static readonly Guid NetworkListManager = new("dcb00c01-570f-4a9b-8d69-199fdba5723b");
    private static readonly Guid INetworkCostManager = new("dcb00008-570f-4a9b-8d69-199fdba5723b");

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(Guid* classId, IntPtr outer, uint context, Guid* interfaceId, out IntPtr instance);
}

/// <summary>
/// The last metered answer for each router, so that a read that fails,
/// or gives an unknown cost, keeps the flag rather than recording a place
/// change that never happened.  A router never read is not metered, as
/// Windows treats a network it knows nothing of.
/// </summary>
public sealed class MeteredMemory
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, bool> known = [];

    public bool Update(string router, bool? metered)
    {
        lock (gate)
        {
            if (metered is { } value)
            {
                known[router] = value;
                return value;
            }

            return known.GetValueOrDefault(router);
        }
    }
}

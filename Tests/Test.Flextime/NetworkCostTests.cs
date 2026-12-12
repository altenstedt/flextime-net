using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Flextime.Daemon;

namespace Test.Flextime;

/// <summary>
/// Metered networks on Windows: the cost the Network List Manager gives
/// the first hop to the router, and the last answer kept when it gives
/// none.
/// </summary>
public class NetworkCostTests
{
    [Theory]
    [InlineData(NetworkCost.Unrestricted, false)]
    [InlineData(NetworkCost.Fixed, true)]
    [InlineData(NetworkCost.Variable, true)]
    [InlineData(NetworkCost.Unrestricted | 0x40000, false)] // roaming
    [InlineData(NetworkCost.Fixed | 0x10000, true)] // over the data limit
    public void Fixed_and_variable_costs_are_metered(uint cost, bool metered)
    {
        Assert.Equal(metered, NetworkCost.IsMetered(cost));
    }

    [Theory]
    [InlineData(NetworkCost.Unknown)]
    [InlineData(0x20000u)] // congested, at an unknown cost
    public void An_unknown_cost_says_nothing(uint cost)
    {
        Assert.Null(NetworkCost.IsMetered(cost));
    }

    [Fact]
    public void The_address_has_the_layout_of_NLM_SOCKADDR()
    {
        Assert.Equal(128, Marshal.SizeOf<NetworkCost.NlmSocketAddress>());

        var address = NetworkCost.SocketAddress(IPAddress.Parse("192.168.1.1"));
        ReadOnlySpan<byte> bytes = address.Data;

        // SOCKADDR_IN: AF_INET, port 0, the address in network order.
        Assert.Equal([2, 0, 0, 0, 192, 168, 1, 1], bytes[..8].ToArray());
        Assert.False(bytes[8..].ContainsAnyExcept((byte)0));
    }

    [Fact]
    public void An_unknown_answer_keeps_the_last_known_one()
    {
        var memory = new MeteredMemory();

        Assert.False(memory.Update("Wi-Fi 192.168.1.1", null));
        Assert.True(memory.Update("Wi-Fi 192.168.1.1", true));
        Assert.True(memory.Update("Wi-Fi 192.168.1.1", null));
        Assert.False(memory.Update("Wi-Fi 192.168.1.1", false));
        Assert.False(memory.Update("Wi-Fi 192.168.1.1", null));
    }

    [Fact]
    public void Each_router_is_remembered_apart()
    {
        var memory = new MeteredMemory();

        memory.Update("Wi-Fi 192.168.1.1", true);

        Assert.False(memory.Update("Ethernet 192.168.1.1", null));
        Assert.True(memory.Update("Wi-Fi 192.168.1.1", null));
    }

    [Fact]
    public void The_cost_of_the_gateway_can_be_read()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The Network List Manager is Windows.");

        var gateway = NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.OperationalStatus == OperationalStatus.Up)
            .SelectMany(nic => nic.GetIPProperties().GatewayAddresses)
            .Select(gateway => gateway.Address)
            .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && !address.Equals(IPAddress.Any));

        Assert.SkipWhen(gateway == null, "No IPv4 gateway.");

        var cost = NetworkCost.Read(gateway!, out var failure);

        // CI's Windows Server VM may have no cost to give; flextimed then
        // takes the network as not metered.  A laptop must give one.
        Assert.SkipWhen(cost == null && IsWindowsServer(), $"No network cost on Windows Server: {failure}.");
        Assert.True(cost != null, $"No network cost: {failure}.");
        Assert.NotEqual(NetworkCost.Unknown, cost!.Value & NetworkCost.LevelMask);
    }

    // "Client" on Windows 10 and 11; "Server" or "Server Core" otherwise.
    private static bool IsWindowsServer() =>
        OperatingSystem.IsWindows()
        && Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "InstallationType", null) is string type
        && type.StartsWith("Server", StringComparison.OrdinalIgnoreCase);
}

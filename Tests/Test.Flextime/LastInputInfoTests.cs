using System.Runtime.InteropServices;
using Flextime.Monitor;

namespace Test.Flextime;

public class LastInputInfoTests
{
    [Theory]
    // Shortly after boot.
    [InlineData(5_000u, 4_000u, 1_000u)]
    [InlineData(5_000u, 5_000u, 0u)]
    // Across the point where the counter turns negative as an int.
    [InlineData(2_147_483_648u, 2_147_483_000u, 648u)]
    [InlineData(2_147_484_648u, 2_147_483_000u, 1_648u)]
    // The 32-bit counter wraps to 0 after 49.7 days; the input came before.
    [InlineData(0u, uint.MaxValue, 1u)]
    [InlineData(500u, uint.MaxValue - 499, 1_000u)]
    // Just before the counter wraps.
    [InlineData(uint.MaxValue, uint.MaxValue - 60_000, 60_000u)]
    public void Elapsed_wraps_like_the_tick_counter(uint tickCount, uint lastInput, uint expected)
    {
        Assert.Equal(expected, LastInputInfo.Elapsed(tickCount, lastInput));
    }

    // A tick count that leaves sleep out, like Environment.TickCount on
    // .NET 11, read idle as longer than the computer had been up once it
    // had slept.  Only a computer that has slept shows it.
    [Fact]
    public void Idle_is_never_longer_than_the_uptime()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "GetLastInputInfo is Windows only.");

        var idle = LastInputInfo.GetIdleTimeSinceLastInputInMilliSeconds();

        Assert.SkipWhen(idle == null, "No input to read in this session.");

        Assert.InRange(idle!.Value, 0ul, GetTickCount64());
    }

    // Counts sleep, as GetTickCount does; Environment.TickCount64 does
    // not on .NET 11.
    [DllImport("Kernel32.dll")]
    private static extern ulong GetTickCount64();
}

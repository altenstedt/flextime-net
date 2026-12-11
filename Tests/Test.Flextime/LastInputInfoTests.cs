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
}

using Flextime.Daemon;

namespace Test.Flextime;

// Which runs may end before the host is built: only the scheduled sync.
public class ScheduledSyncTests
{
    private static bool Applies(string[] args, bool inputRedirected = true, bool outputRedirected = true, string? logLevel = null) =>
        ScheduledSync.Applies(Colour.CommandFirst(args), inputRedirected, outputRedirected, logLevel);

    [Theory]
    [InlineData("sync", "--once")]
    [InlineData("sync", "--once", "--no-color")]
    [InlineData("sync", "--no-color", "--once")]
    [InlineData("--no-color", "sync", "--once")]
    public void The_scheduled_sync_may_end_early(params string[] args)
    {
        Assert.True(Applies(args));
    }

    [Theory]
    [InlineData]
    [InlineData("sync")]
    [InlineData("sync", "--every", "1m")]
    [InlineData("sync", "--once", "--every", "1m")]
    [InlineData("sync", "--once", "--once")]
    [InlineData("sync", "--once", "--")]
    [InlineData("sync", "--once", "extra")]
    [InlineData("sync", "--once", "--help")]
    [InlineData("sync", "--help")]
    [InlineData("sync", "--ONCE")]
    [InlineData("sync", "--once", "--NO-COLOR")]
    [InlineData("Sync", "--once")]
    [InlineData("--once", "sync")]
    [InlineData("status")]
    [InlineData("listen")]
    [InlineData("--version")]
    [InlineData("--help")]
    [InlineData("synk", "--once")]
    public void Nothing_else_does(params string[] args)
    {
        Assert.False(Applies(args));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void A_sync_with_a_terminal_on_either_side_always_asks(bool inputRedirected, bool outputRedirected)
    {
        Assert.False(Applies(["sync", "--once"], inputRedirected, outputRedirected));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("Information", true)]
    [InlineData("Warning", true)]
    [InlineData("None", true)]
    [InlineData("nonsense", true)]
    [InlineData("Debug", false)]
    [InlineData("Trace", false)]
    // Read as Program reads it: a name in another case is no level, and
    // the default, information, holds.
    [InlineData("debug", true)]
    public void A_log_level_that_would_show_more_goes_the_usual_way(string? logLevel, bool applies)
    {
        Assert.Equal(applies, Applies(["sync", "--once"], logLevel: logLevel));
    }

    [Fact]
    public void A_sync_made_for_the_check_makes_no_client()
    {
        Assert.Throws<InvalidOperationException>(() => ScheduledSync.NoClients.Instance.CreateClient("ApiHttpClient"));
    }
}

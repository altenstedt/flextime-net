using System.Diagnostics;
using System.Reflection;
using Flextime.Daemon;

namespace Test.Flextime;

public class VersionHelperTests
{
    [Theory]
    [InlineData("7.28.14+509c959", "7.28.14+509c959abcdef0123456789", true)]
    [InlineData("7.28.14+aaaaaaa", "7.28.14+bbbbbbb", true)]
    [InlineData("7.28.14", "7.28.14+509c959", true)]
    [InlineData("7.28.13+71535ee", "7.28.14+509c959", false)]
    [InlineData("7.28.1", "7.28.14", false)]
    [InlineData(null, "7.28.14", false)]
    [InlineData("7.28.14", null, false)]
    [InlineData("", "", false)]
    public void Same_release_ignores_the_commit(string? one, string? other, bool same)
    {
        Assert.Equal(same, VersionHelper.SameRelease(one, other));
    }

    [Fact]
    public void The_launcher_is_built_as_the_same_release()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The launcher is for Windows.");

        // What install compares before it registers the tasks.
        var launcher = FileVersionInfo.GetVersionInfo(Path.Combine(AppContext.BaseDirectory, "flextimedw.exe")).ProductVersion;
        var daemon = typeof(VersionHelper).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        Assert.True(VersionHelper.SameRelease(launcher, daemon), $"{launcher} and {daemon}");
    }
}

using Flextime.Daemon;

namespace Test.Flextime;

public class StateFilesTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), $"flextime-state-files-tests-{Guid.NewGuid():N}");

    public StateFilesTests()
    {
        Directory.CreateDirectory(folder);
    }

    public void Dispose()
    {
        Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public void A_fresh_temporary_file_means_a_replace_is_under_way()
    {
        var path = Path.Combine(folder, "location.txt");

        Assert.False(StateFiles.BeingReplaced(path));

        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temporary, "on");

        Assert.True(StateFiles.BeingReplaced(path));

        // Left by a writer that died: no longer a replace.
        File.SetLastWriteTimeUtc(temporary, DateTime.UtcNow.AddMinutes(-1));

        Assert.False(StateFiles.BeingReplaced(path));
    }

    [Fact]
    public void Another_file_s_temporary_file_is_not_this_one_s()
    {
        File.WriteAllText(Path.Combine(folder, $"location-clear.txt.{Guid.NewGuid():N}.tmp"), "1");

        Assert.False(StateFiles.BeingReplaced(Path.Combine(folder, "location.txt")));
    }

    [Fact]
    public void A_missing_file_is_null_at_once()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();

        Assert.Null(StateFiles.TryRead(Path.Combine(folder, "location.txt")));
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(50), $"{watch.Elapsed.TotalMilliseconds} ms");
    }

    [Fact]
    public async Task A_file_missing_while_its_replacement_is_written_is_read_once_there()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows leaves the name missing during a replace.");

        var path = Path.Combine(folder, "location.txt");
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";

        File.WriteAllText(temporary, "on\n");

        var rename = Task.Run(async () =>
        {
            await Task.Delay(30);
            File.Move(temporary, path);
        });

        Assert.Equal(new[] { "on" }, StateFiles.TryRead(path));

        await rename;
    }

    [Fact]
    public void ReplaceAndReadRoundTrips()
    {
        var path = Path.Combine(folder, "listen.txt");

        StateFiles.Replace(path, "Europe/Stockholm");

        Assert.Equal(new[] { "Europe/Stockholm" }, StateFiles.TryRead(path));
    }

    [Fact]
    public void ReplaceReplacesPreviousContent()
    {
        var path = Path.Combine(folder, "install.txt");

        StateFiles.Replace(path, "00:20:00", "2026-08-13");
        StateFiles.Replace(path, "00:10:00");

        Assert.Equal(new[] { "00:10:00" }, StateFiles.TryRead(path));
    }

    [Fact]
    public void MissingFileReadsAsNull()
    {
        Assert.Null(StateFiles.TryRead(Path.Combine(folder, "missing.txt")));
    }

    [Fact]
    public void ReplaceCreatesMissingDirectory()
    {
        var path = Path.Combine(folder, "missing", "listen.txt");

        StateFiles.Replace(path, "UTC");

        Assert.Equal(new[] { "UTC" }, StateFiles.TryRead(path));
    }

    [Fact]
    public void DeleteIsIdempotent()
    {
        var path = Path.Combine(folder, "install.txt");

        StateFiles.Replace(path, "00:20:00");

        StateFiles.Delete(path);
        StateFiles.Delete(path);

        Assert.Null(StateFiles.TryRead(path));
    }
}

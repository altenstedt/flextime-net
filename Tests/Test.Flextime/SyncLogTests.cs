using Flextime.Daemon;

namespace Test.Flextime;

public class SyncLogTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("flextime-sync-log-").FullName;

    public void Dispose() => Directory.Delete(folder, recursive: true);

    private string Log => Path.Combine(folder, SyncLog.Name);

    // The log as launchd hands it to a run: opened for appending.
    private FileStream Open() => new(Log, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

    private static int Descriptor(FileStream stream) => (int)stream.SafeFileHandle.DangerousGetHandle();

    [Fact]
    public void Moves_the_log_this_run_writes_once_over_the_limit_and_the_run_writes_on_into_it()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "launchd's log is rotated on macOS only.");

        File.WriteAllText(Log + ".1", "older");
        File.WriteAllText(Log, new string('x', 100));

        using (var stream = Open())
        {
            Assert.True(SyncLog.Rotate(Log, Descriptor(stream), limit: 99));

            stream.Write("this run\n"u8);
        }

        Assert.False(File.Exists(Log));
        Assert.Equal(new string('x', 100) + "this run\n", File.ReadAllText(Log + ".1"));
    }

    [Fact]
    public void Leaves_a_log_within_the_limit()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "launchd's log is rotated on macOS only.");

        File.WriteAllText(Log, new string('x', 100));

        using var stream = Open();

        Assert.False(SyncLog.Rotate(Log, Descriptor(stream), limit: 100));
        Assert.True(File.Exists(Log));
    }

    [Fact]
    public void Never_moves_a_newer_log_over_the_one_this_run_writes()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "launchd's log is rotated on macOS only.");

        File.WriteAllText(Log, new string('x', 100));

        using var stream = Open();

        // Another run moved it aside, and launchd opened a new one since.
        File.Move(Log, Log + ".1");
        File.WriteAllText(Log, new string('y', 200));

        Assert.False(SyncLog.Rotate(Log, Descriptor(stream), limit: 10));
        Assert.Equal(new string('y', 200), File.ReadAllText(Log));
        Assert.Equal(new string('x', 100), File.ReadAllText(Log + ".1"));
    }

    [Fact]
    public void Leaves_output_that_is_not_the_log()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "launchd's log is rotated on macOS only.");

        File.WriteAllText(Log, new string('x', 100));

        var other = Path.Combine(folder, "other.log");
        File.WriteAllText(other, new string('z', 100));

        using var stream = new FileStream(other, FileMode.Append);

        Assert.False(SyncLog.Rotate(Log, Descriptor(stream), limit: 10));
        Assert.False(SyncLog.Rotate(Path.Combine(folder, "missing.log"), Descriptor(stream), limit: 10));
        Assert.False(SyncLog.Rotate(Log, descriptor: -1, limit: 10));
        Assert.True(File.Exists(Log));
    }
}

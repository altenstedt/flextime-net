using System.Diagnostics;

namespace Test.Flextime;

/// <summary>
/// The windowless launcher the scheduled tasks run flextimed through on
/// Windows.  Run as the real executable, as Task Scheduler runs it.
/// </summary>
public class LauncherTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), $"flextime-launcher-tests-{Guid.NewGuid():N}");

    public LauncherTests()
    {
        Directory.CreateDirectory(folder);
    }

    public void Dispose()
    {
        Directory.Delete(folder, recursive: true);
    }

    private static string Launcher => Path.Combine(AppContext.BaseDirectory, "flextimedw.exe");

    private static string Cmd => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    private static Process Start(params string[] arguments)
    {
        var info = new ProcessStartInfo(Launcher) { UseShellExecute = false };

        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        return Process.Start(info)!;
    }

    private static int Run(params string[] arguments)
    {
        using var process = Start(arguments);

        Assert.True(process.WaitForExit(TimeSpan.FromSeconds(30)));

        return process.ExitCode;
    }

    [Fact]
    public void Exits_with_the_programs_exit_code()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The launcher is for Windows.");

        // Task Scheduler's last result and RestartOnFailure read it.
        Assert.Equal(3, Run(Cmd, "/c", "exit 3"));
        Assert.Equal(0, Run(Cmd, "/c", "exit 0"));
    }

    [Fact]
    public void Runs_a_program_whose_path_has_a_space()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The launcher is for Windows.");

        var spaced = Path.Combine(folder, "with space");
        Directory.CreateDirectory(spaced);
        var copy = Path.Combine(spaced, "cmd.exe");
        File.Copy(Cmd, copy);

        Assert.Equal(5, Run(copy, "/c", "exit 5"));
    }

    [Fact]
    public void A_missing_program_exits_with_file_not_found()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The launcher is for Windows.");

        Assert.Equal(2, Run(Path.Combine(folder, "missing.exe")));
    }

    [Fact]
    public void Nothing_to_run_exits_with_invalid_parameter()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The launcher is for Windows.");

        Assert.Equal(87, Run());
    }

    [Fact]
    public void A_log_gets_output_and_errors_appended()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The launcher is for Windows.");

        var log = Path.Combine(folder, "logs", "sync.log");

        Assert.Equal(0, Run("--log", log, Cmd, "/c", "echo first& echo oops 1>&2"));
        Assert.Equal(4, Run("--log", log, Cmd, "/c", "echo second& exit 4"));

        Assert.Equal(["first", "oops ", "second"], File.ReadAllLines(log));
    }

    [Fact]
    public void A_log_gives_the_program_no_input()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The launcher is for Windows.");

        // findstr reads standard input to its end: at once from NUL, never
        // from a console nobody types into.
        Assert.Equal(1, Run("--log", Path.Combine(folder, "sync.log"), Path.Combine(Environment.SystemDirectory, "findstr.exe"), "x"));
    }

    [Fact]
    public void A_log_over_the_limit_is_moved_aside_first()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The launcher is for Windows.");

        var log = Path.Combine(folder, "sync.log");
        File.WriteAllText(log + ".1", "older");
        File.WriteAllText(log, new string('x', 1024 * 1024 + 1));

        Assert.Equal(0, Run("--log", log, Cmd, "/c", "echo new"));

        Assert.Equal(["new"], File.ReadAllLines(log));
        Assert.Equal(1024 * 1024 + 1, new FileInfo(log + ".1").Length);
    }

    [Fact]
    public void A_log_without_a_program_exits_with_invalid_parameter()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The launcher is for Windows.");

        Assert.Equal(87, Run("--log", Path.Combine(folder, "sync.log")));
        Assert.Equal(87, Run("--log"));
    }

    [Fact]
    public void Ending_the_launcher_ends_the_program_and_what_it_started()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The launcher is for Windows.");

        // As schtasks /End does: the launcher alone is terminated.
        var before = Process.GetProcessesByName("PING").Select(process => process.Id).ToHashSet();

        // ping as cmd's child: what the program starts in turn must end too.
        using var launcher = Start(Cmd, "/c", "ping", "-n", "600", "127.0.0.1");

        Process? ping = null;

        for (var attempt = 0; attempt < 100 && ping == null; attempt++)
        {
            Thread.Sleep(100);
            ping = Process.GetProcessesByName("PING").FirstOrDefault(process => !before.Contains(process.Id));
        }

        Assert.NotNull(ping);

        try
        {
            launcher.Kill(entireProcessTree: false);

            Assert.True(ping.WaitForExit(TimeSpan.FromSeconds(10)), "ping outlived the launcher");
        }
        finally
        {
            if (!ping.HasExited)
            {
                ping.Kill();
            }
        }
    }
}

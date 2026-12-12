using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Flextime.Daemon;

/// <summary>
/// Installs listen and sync as user services: launchd agents on macOS,
/// systemd user units on Linux, and scheduled tasks on Windows.  Everything
/// is per user; no elevation is needed.
/// </summary>
public class Installer(DeviceCode deviceCode)
{
    private const string ListenLabel = "se.flextime.listen";
    private const string SyncLabel = "se.flextime.sync";

    private const string ListenUnit = "flextime-listen.service";
    private const string SyncUnit = "flextime-sync.service";
    private const string SyncTimer = "flextime-sync.timer";

    private const string ListenTask = "Flextime Listen";
    private const string SyncTask = "Flextime Sync";
    private const string WindowsLauncher = "flextimedw.exe";
    private static string WindowsSyncLog => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Flextime", "Logs", "sync.log");
    private static readonly TimeSpan ListenRestart = TimeSpan.FromMinutes(1);

    // How long to wait for launchd to let go of a label, and how many
    // times to try taking it back.  See Bootout below for why.
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(100);
    private const int BootoutPolls = 100;
    private const int BootstrapAttempts = 10;

    // System tools are named by full path: on Unix a bare name is looked
    // up in the application's folder and the current directory before
    // PATH, so a planted launchctl there would run instead.
    private const string Launchctl = "/bin/launchctl";

    private static string Systemctl =>
        new[] { "/usr/bin/systemctl", "/bin/systemctl" }.FirstOrDefault(File.Exists) ?? "/usr/bin/systemctl";

    private static string Schtasks => Path.Combine(Environment.SystemDirectory, "schtasks.exe");

    // Called on macOS only.  By full path, as the tools above: a bare
    // "libc" is looked for in the application's folder first, and
    // macOS's dlopen tries the current directory for a leaf name.
    [DllImport("/usr/lib/libSystem.B.dylib")]
    private static extern uint getuid();

    public async Task<int> Install(string? timeZone, TimeSpan every, bool measureOnSleep = true)
    {
        ClearPause();

        if (every <= TimeSpan.Zero)
        {
            Console.Error.WriteLine("The sync interval must be positive.");
            return 1;
        }

        if (string.IsNullOrEmpty(timeZone))
        {
            if (OperatingSystem.IsWindows())
            {
                Console.Error.WriteLine("The --time-zone option is required on Windows.");
                return 1;
            }
        }
        else if (!TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out _))
        {
            Console.Error.WriteLine($"Time zone {timeZone} not found on this system.");
            return 1;
        }

        var executable = Environment.ProcessPath;

        if (string.IsNullOrEmpty(executable))
        {
            Console.Error.WriteLine("Cannot determine the path of this executable.");
            return 1;
        }

        List<string> listenCommand = [executable, "listen"];

        if (!string.IsNullOrEmpty(timeZone))
        {
            listenCommand.AddRange(["--time-zone", timeZone]);
        }

        if (!measureOnSleep)
        {
            listenCommand.Add("--no-measure-on-sleep");
        }

        List<string> syncCommand = [executable, "sync", "--once"];

        // The service files cannot carry them; ServiceFiles refuses too.
        if (listenCommand.Any(argument => argument.Any(char.IsControl)))
        {
            Console.Error.WriteLine("The path of this executable holds control characters.");
            return 1;
        }

        int result;

        if (OperatingSystem.IsMacOS())
        {
            result = await InstallMacOS(listenCommand, syncCommand, every);
        }
        else if (OperatingSystem.IsLinux())
        {
            result = await InstallLinux(listenCommand, syncCommand, every);
        }
        else if (OperatingSystem.IsWindows())
        {
            result = await InstallWindows(listenCommand, syncCommand, every);
        }
        else
        {
            Console.Error.WriteLine($"OS {RuntimeInformation.OSDescription} is not supported.");
            return 1;
        }

        if (result == 0)
        {
            // Manifest for the info command; removed by uninstall.  A
            // fresh install starts the services, clearing any earlier stop.
            StateFiles.Replace(
                StateFiles.InstallPath,
                every.ToString(),
                DateOnly.FromDateTime(DateTime.Now).ToString("O"));
            StateFiles.Delete(StateFiles.StopPath);

            if (!deviceCode.IsAuthenticated)
            {
                Console.WriteLine("You are not logged on. Sync will not upload data until you use the login command.");
            }
        }

        return result;
    }

    // Install, start and uninstall all mean "measure as usual", so a
    // pause goes, whatever the outcome of the rest.
    private static void ClearPause()
    {
        if (PauseFile.Clear(StateFiles.PausePath) is { } failure)
        {
            Console.Error.WriteLine($"Could not remove the pause: {failure}");
        }
    }

    public async Task<int> Uninstall()
    {
        ClearPause();

        int result;

        if (OperatingSystem.IsMacOS())
        {
            result = await UninstallMacOS();
        }
        else if (OperatingSystem.IsLinux())
        {
            result = await UninstallLinux();
        }
        else if (OperatingSystem.IsWindows())
        {
            result = await UninstallWindows();
        }
        else
        {
            Console.Error.WriteLine($"OS {RuntimeInformation.OSDescription} is not supported.");
            return 1;
        }

        if (result == 0)
        {
            StateFiles.Delete(StateFiles.InstallPath);
            StateFiles.Delete(StateFiles.StopPath);
        }

        return result;
    }

    public async Task<int> Stop()
    {
        if (StateFiles.TryRead(StateFiles.InstallPath) == null)
        {
            Console.Error.WriteLine("The user services are not installed.");
            return 1;
        }

        int result;

        if (OperatingSystem.IsMacOS())
        {
            result = await StopMacOS();
        }
        else if (OperatingSystem.IsLinux())
        {
            result = await StopLinux();
        }
        else if (OperatingSystem.IsWindows())
        {
            result = await StopWindows();
        }
        else
        {
            Console.Error.WriteLine($"OS {RuntimeInformation.OSDescription} is not supported.");
            return 1;
        }

        if (result == 0)
        {
            // Marker for the info command; removed by start, install,
            // and uninstall.
            StateFiles.Replace(StateFiles.StopPath, DateOnly.FromDateTime(DateTime.Now).ToString("O"));
        }

        return result;
    }

    public async Task<int> Start()
    {
        ClearPause();

        if (StateFiles.TryRead(StateFiles.InstallPath) == null)
        {
            Console.Error.WriteLine("The user services are not installed.");
            return 1;
        }

        int result;

        if (OperatingSystem.IsMacOS())
        {
            result = await StartMacOS();
        }
        else if (OperatingSystem.IsLinux())
        {
            result = await StartLinux();
        }
        else if (OperatingSystem.IsWindows())
        {
            result = await StartWindows();
        }
        else
        {
            Console.Error.WriteLine($"OS {RuntimeInformation.OSDescription} is not supported.");
            return 1;
        }

        if (result == 0)
        {
            StateFiles.Delete(StateFiles.StopPath);
        }

        return result;
    }

    private static async Task<int> InstallMacOS(List<string> listenCommand, List<string> syncCommand, TimeSpan every)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var agents = Path.Combine(home, "Library", "LaunchAgents");
        var logs = Path.Combine(home, "Library", "Logs", "Flextime");

        Directory.CreateDirectory(agents);
        Directory.CreateDirectory(logs);

        var domain = $"gui/{getuid()}";
        var failed = false;

        foreach (var (label, command, keepAlive, interval, log, background) in new[]
                 {
                     (ListenLabel, listenCommand, true, (TimeSpan?)null, Path.Combine(logs, "listen.log"), false),
                     (SyncLabel, syncCommand, false, every, SyncLog.PathFor(home), true),
                 })
        {
            var path = Path.Combine(agents, $"{label}.plist");

            await File.WriteAllTextAsync(path, ServiceFiles.LaunchAgentPlist(label, command, log, keepAlive, interval, background));

            Console.WriteLine($"Wrote {path}");

            // Unload a previous installation first so that install doubles
            // as upgrade.  Fails harmlessly when nothing is loaded.  The
            // enable clears a persisted stop, without which bootstrap
            // refuses the label.
            await Bootout(domain, label);
            await Run(Launchctl, "enable", $"{domain}/{label}");

            var (code, error) = await Bootstrap(domain, path);

            if (code != 0)
            {
                // Keep going: leaving the other agent on its old
                // definition, or unloaded, is worse than reporting both.
                Console.Error.WriteLine($"launchctl bootstrap failed for {label}: {error}");
                failed = true;
            }
        }

        if (failed)
        {
            return 1;
        }

        Console.WriteLine($"Logs are written to {logs}");
        Console.WriteLine($"Check status with: launchctl print {domain}/{ListenLabel}");
        return 0;
    }

    private static async Task<int> UninstallMacOS()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var agents = Path.Combine(home, "Library", "LaunchAgents");
        var domain = $"gui/{getuid()}";

        foreach (var label in new[] { ListenLabel, SyncLabel })
        {
            await Bootout(domain, label);

            var path = Path.Combine(agents, $"{label}.plist");

            if (File.Exists(path))
            {
                File.Delete(path);
                Console.WriteLine($"Removed {path}");
            }
        }

        Console.WriteLine("Measurements, tokens, and logs are kept.");
        return 0;
    }

    private static async Task<int> StopMacOS()
    {
        var domain = $"gui/{getuid()}";

        // The disable persists across logons; launchd stores it outside
        // the plist, which stays in place.  Bootout fails harmlessly
        // when nothing is loaded.
        await Run(Launchctl, "disable", $"{domain}/{ListenLabel}");
        await Bootout(domain, ListenLabel);

        Console.WriteLine("Stopped listening. Sync keeps running and uploads any remaining data.");
        return 0;
    }

    private static async Task<int> StartMacOS()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var agents = Path.Combine(home, "Library", "LaunchAgents");
        var domain = $"gui/{getuid()}";

        await Run(Launchctl, "enable", $"{domain}/{ListenLabel}");

        // Unload first so that start doubles as restart.  Fails
        // harmlessly when nothing is loaded.
        await Bootout(domain, ListenLabel);

        var (code, error) = await Bootstrap(domain, Path.Combine(agents, $"{ListenLabel}.plist"));

        if (code != 0)
        {
            Console.Error.WriteLine($"launchctl bootstrap failed: {error}");
            return 1;
        }

        Console.WriteLine("Started.");
        return 0;
    }

    private static async Task<int> InstallLinux(List<string> listenCommand, List<string> syncCommand, TimeSpan every)
    {
        var units = SystemdUnitDirectory();

        Directory.CreateDirectory(units);

        foreach (var (name, content) in new[]
                 {
                     (ListenUnit, ServiceFiles.SystemdListenService(listenCommand)),
                     (SyncUnit, ServiceFiles.SystemdSyncService(syncCommand)),
                     (SyncTimer, ServiceFiles.SystemdSyncTimer(every)),
                 })
        {
            var path = Path.Combine(units, name);

            await File.WriteAllTextAsync(path, content);

            Console.WriteLine($"Wrote {path}");
        }

        var (reloadCode, reloadError) = await Run(Systemctl, "--user", "daemon-reload");

        if (reloadCode != 0)
        {
            Console.Error.WriteLine($"systemctl daemon-reload failed: {reloadError}");
            return 1;
        }

        var (code, error) = await Run(Systemctl, "--user", "enable", ListenUnit, SyncTimer);

        if (code != 0)
        {
            Console.Error.WriteLine($"systemctl enable failed: {error}");
            return 1;
        }

        // Restart rather than start, so that install doubles as upgrade:
        // start leaves a running listen alone, on the old binary and the
        // old command line.  Restart starts one that is not running.
        (code, error) = await Run(Systemctl, "--user", "restart", ListenUnit, SyncTimer);

        if (code != 0)
        {
            Console.Error.WriteLine($"systemctl restart failed: {error}");
            return 1;
        }

        Console.WriteLine($"Check status with: systemctl --user status {ListenUnit}");
        Console.WriteLine($"Logs with: journalctl --user -u {ListenUnit}");
        return 0;
    }

    private static async Task<int> UninstallLinux()
    {
        var units = SystemdUnitDirectory();

        await Run(Systemctl, "--user", "disable", "--now", ListenUnit, SyncTimer);

        foreach (var name in new[] { ListenUnit, SyncUnit, SyncTimer })
        {
            var path = Path.Combine(units, name);

            if (File.Exists(path))
            {
                File.Delete(path);
                Console.WriteLine($"Removed {path}");
            }
        }

        await Run(Systemctl, "--user", "daemon-reload");

        Console.WriteLine("Measurements and tokens are kept.");
        return 0;
    }

    private static async Task<int> StopLinux()
    {
        var (code, error) = await Run(Systemctl, "--user", "disable", "--now", ListenUnit);

        if (code != 0)
        {
            Console.Error.WriteLine($"systemctl disable failed: {error}");
            return 1;
        }

        Console.WriteLine("Stopped listening. Sync keeps running and uploads any remaining data.");
        return 0;
    }

    private static async Task<int> StartLinux()
    {
        var (code, error) = await Run(Systemctl, "--user", "enable", "--now", ListenUnit);

        if (code != 0)
        {
            Console.Error.WriteLine($"systemctl enable failed: {error}");
            return 1;
        }

        Console.WriteLine("Started.");
        return 0;
    }

    private static async Task<int> InstallWindows(List<string> listenCommand, List<string> syncCommand, TimeSpan every)
    {
        var user = $"{Environment.UserDomainName}\\{Environment.UserName}";

        // A task that runs flextimed itself opens a console window each
        // time, and closing listen's ends listen; the launcher next to
        // flextimed runs it without one.
        var launcher = Path.Combine(Path.GetDirectoryName(listenCommand[0]) ?? ".", WindowsLauncher);

        if (File.Exists(launcher))
        {
            // Copying one without the other breaks the tasks silently: an
            // older launcher takes --log for the program, and sync then
            // fails every minute without reaching the server.
            var launcherVersion = FileVersionInfo.GetVersionInfo(launcher).ProductVersion;
            var ownVersion = VersionHelper.GetVersion();

            if (!VersionHelper.SameRelease(launcherVersion, ownVersion))
            {
                Console.Error.WriteLine($"{WindowsLauncher} is {launcherVersion?.Split('+')[0] ?? "of no version"}, flextimed is {ownVersion?.Split('+')[0] ?? "of no version"}: copy both, then install again.");
                return 1;
            }

            listenCommand = [launcher, .. listenCommand];

            // A log, as on macOS, and no terminal on either side, without
            // which every scheduled sync asked the server.
            syncCommand = [launcher, "--log", WindowsSyncLog, .. syncCommand];
        }
        else
        {
            Console.Error.WriteLine($"{WindowsLauncher} is not next to flextimed, so listen and sync each show a console window.");
        }

        // Task Scheduler would put a variable's value in place of %NAME%,
        // and has no way to escape it.
        if (listenCommand.Concat(syncCommand).FirstOrDefault(ServiceFiles.IsExpandable) is { } expandable)
        {
            Console.Error.WriteLine($"A scheduled task would read {expandable} as holding an environment variable; install flextimed in a folder without percent signs.");
            return 1;
        }

        foreach (var (name, xml) in new[]
                 {
                     // Task Scheduler restarts a task only when it fails to
                     // start, never when it ends with an error, so a listen
                     // that crashed stayed down until the next logon.  Asked
                     // to start every minute, the task starts listen again
                     // within a minute; while listen runs, IgnoreNew drops
                     // the start, and a stopped listen's task is disabled.
                     (ListenTask, ServiceFiles.WindowsTaskXml("Flextime listen", user, listenCommand, ListenRestart, null)),
                     (SyncTask, ServiceFiles.WindowsTaskXml("Flextime sync", user, syncCommand, every, TimeSpan.FromHours(1))),
                 })
        {
            var path = Path.GetTempFileName();

            try
            {
                // Task Scheduler expects task XML in UTF-16.
                await File.WriteAllTextAsync(path, xml, Encoding.Unicode);

                var (code, error) = await Run(Schtasks, "/Create", "/TN", name, "/XML", path, "/F");

                if (code != 0)
                {
                    Console.Error.WriteLine($"schtasks /Create failed for {name}: {error}");
                    return 1;
                }

                Console.WriteLine($"Registered scheduled task {name}");
            }
            finally
            {
                File.Delete(path);
            }

            // A running listen goes on, on the old binary, and /Run starts
            // no second one (IgnoreNew); end it first so that install
            // doubles as upgrade.  Fails harmlessly when none is running,
            // and the new listen waits for the lock it held.
            if (name == ListenTask)
            {
                await Run(Schtasks, "/End", "/TN", name);
            }

            // The logon trigger fires at the next logon; start now as well.
            await Run(Schtasks, "/Run", "/TN", name);
        }

        Console.WriteLine($"Check status with: schtasks /Query /TN \"{ListenTask}\"");
        return 0;
    }

    private static async Task<int> UninstallWindows()
    {
        foreach (var name in new[] { ListenTask, SyncTask })
        {
            await Run(Schtasks, "/End", "/TN", name);

            var (code, _) = await Run(Schtasks, "/Delete", "/TN", name, "/F");

            if (code == 0)
            {
                Console.WriteLine($"Removed scheduled task {name}");
            }
        }

        Console.WriteLine("Measurements and tokens are kept.");
        return 0;
    }

    private static async Task<int> StopWindows()
    {
        var (code, error) = await Run(Schtasks, "/Change", "/TN", ListenTask, "/DISABLE");

        if (code != 0)
        {
            Console.Error.WriteLine($"schtasks /Change failed for {ListenTask}: {error}");
            return 1;
        }

        await Run(Schtasks, "/End", "/TN", ListenTask);

        Console.WriteLine("Stopped listening. Sync keeps running and uploads any remaining data.");
        return 0;
    }

    private static async Task<int> StartWindows()
    {
        var (code, error) = await Run(Schtasks, "/Change", "/TN", ListenTask, "/ENABLE");

        if (code != 0)
        {
            Console.Error.WriteLine($"schtasks /Change failed for {ListenTask}: {error}");
            return 1;
        }

        await Run(Schtasks, "/Run", "/TN", ListenTask);

        Console.WriteLine("Started.");
        return 0;
    }

    /// <summary>
    /// Boots the label out and waits for launchd to forget it.  Bootout
    /// returns once the job has been signalled, not once it is gone, and
    /// bootstrapping inside that window fails -- which is where a second
    /// start or install in a row used to land, leaving the agent unloaded
    /// instead of running.
    /// </summary>
    private static async Task Bootout(string domain, string label)
    {
        await Run(Launchctl, "bootout", $"{domain}/{label}");

        for (var poll = 0; poll < BootoutPolls && await IsLoaded(domain, label); poll++)
        {
            await Task.Delay(Poll);
        }
    }

    private static async Task<bool> IsLoaded(string domain, string label)
    {
        var (code, _) = await Run(Launchctl, "print", $"{domain}/{label}");

        return code == 0;
    }

    /// <summary>
    /// Bootstraps, retrying briefly: the label can leave print a moment
    /// before launchd is willing to hand it back.  A plist that is really
    /// broken still fails, a second later.
    /// </summary>
    private static async Task<(int code, string error)> Bootstrap(string domain, string path)
    {
        var result = await Run(Launchctl, "bootstrap", domain, path);

        for (var attempt = 0; attempt < BootstrapAttempts && result.code != 0; attempt++)
        {
            await Task.Delay(Poll);

            result = await Run(Launchctl, "bootstrap", domain, path);
        }

        return result;
    }

    private static string SystemdUnitDirectory()
    {
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");

        var root = string.IsNullOrEmpty(config)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config")
            : config;

        return Path.Combine(root, "systemd", "user");
    }

    private static async Task<(int code, string error)> Run(string fileName, params string[] arguments)
    {
        var info = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(info);

            if (process == null)
            {
                return (1, $"Failed to start {fileName}.");
            }

            // Disposing the process leaves streams it has handed out open.
            using var standardOutput = process.StandardOutput;
            using var standardError = process.StandardError;

            var output = standardOutput.ReadToEndAsync();
            var error = standardError.ReadToEndAsync();

            await Task.WhenAll(output, error, process.WaitForExitAsync());

            return (process.ExitCode, error.Result.Trim());
        }
        catch (Win32Exception exception)
        {
            return (1, $"Failed to start {fileName}: {exception.Message}");
        }
    }
}

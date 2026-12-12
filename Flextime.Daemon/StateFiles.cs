using System.Text;

namespace Flextime.Daemon;

/// <summary>
/// Small state files next to the measurement data.  Listen and recurring
/// sync publish their effective settings when they start, guarded by their
/// SingleInstance locks: the files are only trusted while the matching
/// lock is held, so stale content cannot lie.  The install manifest records
/// the schedule registered by the install command and is removed by
/// uninstall.  The stop marker records that the stop command disabled the
/// listen service and is removed by start, install, and uninstall.
/// </summary>
public static class StateFiles
{
    private static readonly string Folder = Path.Combine(Constants.MeasurementsFolder, "..");

    public static readonly string ListenPath = Path.Combine(Folder, "listen.txt");
    public static readonly string SyncPath = Path.Combine(Folder, "sync.txt");
    public static readonly string InstallPath = Path.Combine(Folder, "install.txt");
    public static readonly string StopPath = Path.Combine(Folder, "stop.txt");

    /// <summary>
    /// Whether the running listen measures before sleep: on, off, or
    /// failed when asked to but the watch did not start.  Written at its
    /// start and, like listen.txt, trusted only while it holds the lock.
    /// Not written on Windows, where the session lock does it.
    /// </summary>
    public static readonly string SleepPath = Path.Combine(Folder, "sleep.txt");

    /// <summary>
    /// When a scheduled sync --once last started, in Unix seconds.  The
    /// status command compares it with the newest measurement, to tell a
    /// schedule the system no longer runs.  Not guarded by a lock: it is
    /// a time, and an old one is exactly what it should show.
    /// </summary>
    public static readonly string SyncRunPath = Path.Combine(Folder, "sync-run.txt");

    /// <summary>When sync last compared every day against the server.</summary>
    public static readonly string ReconcilePath = Path.Combine(Folder, "reconcile.txt");

    /// <summary>
    /// Whether location is recorded: written by the location command,
    /// read by listen every tick.  A setting, not published state, so it
    /// is trusted without any lock.
    /// </summary>
    public static readonly string LocationPath = Path.Combine(Folder, "location.txt");

    /// <summary>
    /// The place clear marker: nothing before its time exists, locally
    /// or on the server.  Written by location clear and by sync, under
    /// <see cref="LocationClearLockPath"/>; read by listen every tick
    /// without it, which a whole-file replace makes safe.
    /// </summary>
    public static readonly string LocationClearPath = Path.Combine(Folder, "location-clear.txt");

    /// <summary>
    /// Held while the clear marker is read and rewritten and the local
    /// files are cleared to it; never across a request.  Next to the
    /// marker: see <see cref="LocationClient.MarkerLockPath"/>.
    /// </summary>
    public static readonly string LocationClearLockPath = Path.Combine(Folder, "location-clear.lock");

    /// <summary>
    /// The pause: written by the pause command, read by listen every
    /// tick, removed by resume, start, install and uninstall.  See
    /// <see cref="PauseFile"/>.
    /// </summary>
    public static readonly string PausePath = Path.Combine(Folder, "pause.txt");

    /// <summary>
    /// Not-work marks the pause command could not write to the server
    /// yet; sync retries them.  See <see cref="PendingMarks"/>.
    /// </summary>
    public static readonly string PauseMarkPath = Path.Combine(Folder, "pause-mark.txt");

    /// <summary>
    /// The hostname sync last reported and the UTC day, so a scheduled
    /// sync reports it once a day, not every run.  A cache: see
    /// <see cref="HostnameReport"/>.  Named here; the path is taken from
    /// the sync's folder.
    /// </summary>
    public const string HostnameReportName = "hostname-report.txt";

    /// <summary>
    /// When the last complete sync pass started and a fingerprint of
    /// what it read, so a scheduled sync with nothing new can end before
    /// any request.  A cache: see <see cref="SyncPass"/>.
    /// </summary>
    public const string SyncPassName = "sync-pass.txt";

    /// <summary>Held while the pending marks file is read and rewritten.</summary>
    public static readonly string PauseMarkLockPath = Path.Combine(Folder, "pause-mark.lock");

    /// <summary>
    /// Writes <paramref name="path"/> whole, through a temporary file
    /// and one rename, for a file another process may read or write at
    /// any moment: truncated first, a reader could find it empty (an
    /// empty location.txt reads as off), and on Windows a second writer,
    /// such as two syncs at once, was refused outright.
    /// </summary>
    /// <remarks>
    /// On Windows the rename replaces the file while <see cref="TryRead"/>
    /// has it open, but fails while a reader holds it without
    /// FileShare.Delete — an older version, a virus scanner — so it is
    /// tried a few times before giving up.  Windows reports that as
    /// either exception.
    /// </remarks>
    public static void Replace(string path, params string[] lines) =>
        // As File.WriteAllLines writes them: UTF-8 without a mark.
        ReplaceBytes(path, new UTF8Encoding(false).GetBytes(string.Concat(lines.Select(line => line + Environment.NewLine))));

    /// <summary>
    /// <see cref="Replace(string, string[])"/> with the file's bytes as
    /// they are, for the pause file, whose text has a format of its own.
    /// </summary>
    /// <remarks>
    /// On Windows the rename itself is refused as access denied now and
    /// then, with no process holding the file that the Restart Manager
    /// can name: Defender's real-time scan of the file just written
    /// (confirmed by excluding the process).  Most refusals last 0.2 to
    /// 0.5 s and the tries cover them; a rare one lasts over 6 s, and the
    /// caller then reports the failure.
    /// </remarks>
    public static void ReplaceBytes(string path, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(path);

        if (!string.IsNullOrEmpty(directory))
        {
            PrivateFolder.Ensure(directory);
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                PrivateFile.Replace(path, stream => stream.Write(bytes));

                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && attempt < ReplaceAttempts)
            {
                // 50 ms, doubling: about 1.5 s in all, which covers most
                // refusals seen (0.2 to 0.5 s), not the rare longer ones.
                // Only on a refusal, but then also inside listen, which
                // writes listen.txt this way when the zone changes.
                Thread.Sleep(ReplaceRetry * (1 << (attempt - 1)));
            }
        }
    }

    private const int ReplaceAttempts = 6;
    private static readonly TimeSpan ReplaceRetry = TimeSpan.FromMilliseconds(50);

    /// <summary>Returns null when the file is missing or unreadable.</summary>
    /// <remarks>
    /// Opened to share writing and deleting, so that a writer may
    /// replace the file by rename while it is read here, Windows
    /// included.
    /// On Windows a replace leaves the name missing for a moment, up to
    /// tens of milliseconds, even with a POSIX rename (seen on NTFS, with
    /// Defender on): a file found missing while a new one waits beside it
    /// is read again, so that listen never takes a file being replaced
    /// for one that is gone, such as location off for a tick.
    /// </remarks>
    public static string[]? TryRead(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);

                var lines = new List<string>();

                while (reader.ReadLine() is { } line)
                {
                    lines.Add(line);
                }

                return lines.ToArray();
            }
            catch (FileNotFoundException) when (OperatingSystem.IsWindows() && attempt < MissingAttempts && BeingReplaced(path))
            {
                Thread.Sleep(MissingRetry);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    // 10 ms each, 100 ms at most: the gaps seen last under 30 ms.
    private const int MissingAttempts = 10;
    private static readonly TimeSpan MissingRetry = TimeSpan.FromMilliseconds(10);

    // A replacement written in the last seconds: PrivateFile.Replace's
    // "<path>.<guid>.tmp".  One left by a writer that died is older, and
    // does not hold reads up.
    private static readonly TimeSpan ReplacementAge = TimeSpan.FromSeconds(2);

    /// <summary>Whether a replacement for <paramref name="path"/> is being written.</summary>
    public static bool BeingReplaced(string path)
    {
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(path));

            if (string.IsNullOrEmpty(directory))
            {
                return false;
            }

            var now = DateTime.UtcNow;

            return new DirectoryInfo(directory)
                .EnumerateFiles($"{Path.GetFileName(path)}.*.tmp")
                .Any(file => now - file.LastWriteTimeUtc < ReplacementAge);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best effort; a leftover manifest is harmless.
        }
    }
}

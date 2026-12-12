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

    public static void Write(string path, params string[] lines)
    {
        var directory = Path.GetDirectoryName(path);

        if (!string.IsNullOrEmpty(directory))
        {
            PrivateFolder.Ensure(directory);
        }

        File.WriteAllLines(path, lines);
    }

    /// <summary>
    /// Writes <paramref name="path"/> whole, through a temporary file
    /// and one rename, for a file another process reads at any moment:
    /// truncated first, as <see cref="Write"/> does, a reader could find
    /// it empty, and an empty location.txt reads as off.
    /// </summary>
    /// <remarks>
    /// On Windows the rename replaces the file while <see cref="TryRead"/>
    /// has it open, but fails while a reader holds it without
    /// FileShare.Delete — an older version, a virus scanner — so it is
    /// tried a few times before giving up.  Windows reports that as
    /// either exception.
    /// </remarks>
    public static void Replace(string path, params string[] lines)
    {
        var directory = Path.GetDirectoryName(path);

        if (!string.IsNullOrEmpty(directory))
        {
            PrivateFolder.Ensure(directory);
        }

        // As File.WriteAllLines writes them: UTF-8 without a mark.
        var bytes = new UTF8Encoding(false).GetBytes(string.Concat(lines.Select(line => line + Environment.NewLine)));

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                PrivateFile.Replace(path, stream => stream.Write(bytes));

                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && attempt < ReplaceAttempts)
            {
                Thread.Sleep(ReplaceRetry);
            }
        }
    }

    private const int ReplaceAttempts = 5;
    private static readonly TimeSpan ReplaceRetry = TimeSpan.FromMilliseconds(50);

    /// <summary>Returns null when the file is missing or unreadable.</summary>
    /// <remarks>
    /// Opened to share writing and deleting, so that a writer may
    /// replace the file by rename while it is read here, Windows
    /// included.
    /// </remarks>
    public static string[]? TryRead(string path)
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
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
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

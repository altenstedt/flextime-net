using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Flextime.Daemon;

/// <summary>
/// Lets a scheduled sync end before any request when nothing it would
/// send has changed since the last complete pass.  The scheduled sync
/// runs every minute or so, and most of those minutes the computer is
/// idle, locked or asleep, and listen writes nothing.
/// </summary>
/// <remarks>
/// <para>
/// What a pass that finds nothing new still does, and what skipping it
/// costs: it asks for the summary and compares the window's days (the
/// server holds them all, so nothing is sent); reports the hostname
/// (once a day, and not skipped while due); compares and sends places
/// (in sync too); writes waiting not-work marks (never skipped while
/// any wait).  What it can learn from the server, and a skip puts off
/// by up to <see cref="MaxAge"/>: a place history cleared from another
/// computer, adopted here; rows the server lost or had deleted, sent
/// again; a day the server refused, sent again (every scheduled run
/// sent it, being a new process); an expired sign-in, said in the log;
/// a fresher access token.  A computer the server refused warns, so that
/// pass is not complete and is never skipped after.  None of these is about this computer's
/// newest data, which is never held back: a new minute changes the
/// files.  A file the pass could not read, or a zone this computer did
/// not know, makes the pass incomplete, so the next one runs in full.
/// </para>
/// <para>
/// Fifteen minutes is the floor of the grace the status command allows
/// a day to lag the server, so a skip alone never makes a day read as
/// out of sync, and a clear from another computer still arrives within
/// the quarter of an hour.  With a sync every minute that still saves
/// fourteen passes in fifteen while nothing happens; with the default
/// 20 minutes nothing is skipped, and nothing needs to be.
/// </para>
/// <para>
/// Nothing here trusts what another process says about the
/// measurements: the record holds the fingerprint the last complete pass
/// took of the files before it read them, and this one takes its own.
/// Only the same fingerprint, from a pass less than the maximum age ago
/// by this clock, skips.  A record that is missing, broken, from another
/// version, from the future or old, or a fingerprint that cannot be
/// taken, means a full pass, as before.  Two syncs at once may each
/// write a record; either one describes files a complete pass read, and
/// if listen has written since, the fingerprints differ.
/// </para>
/// </remarks>
public static class SyncPass
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(15);

    private const string Version = "flextime sync pass 1";

    /// <summary>
    /// A digest of everything a windowed pass from <paramref name="since"/>
    /// sends or depends on here: the name, size and time of each
    /// measurement file it opens, the same of the given state files, and
    /// <paramref name="values"/>.  No file is opened.  Null when it cannot
    /// be told, which never skips.
    /// </summary>
    public static string? Fingerprint(string folder, DateOnly since, IEnumerable<string> stateFiles, params string?[] values)
    {
        try
        {
            return Fingerprint(MeasurementFiles.From(folder, MeasurementFiles.WindowStart(since)), since, stateFiles, values);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The same, of <paramref name="files"/>: what
    /// <see cref="MeasurementFiles.From"/> gave for the window.
    /// </summary>
    public static string? Fingerprint(IReadOnlyList<string> files, DateOnly since, IEnumerable<string> stateFiles, params string?[] values)
    {
        try
        {
            var text = new StringBuilder();

            Add(text, CacheFile.Format(since));

            foreach (var value in values)
            {
                Add(text, value ?? "\0");
            }

            foreach (var file in files)
            {
                Describe(text, file);
            }

            Add(text, "state");

            foreach (var file in stateFiles)
            {
                Describe(text, file);
            }

            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Length first, so no two lists of strings run together the same.
    private static void Add(StringBuilder text, string value) =>
        text.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value).Append('\n');

    private static void Describe(StringBuilder text, string path)
    {
        var info = new FileInfo(path);

        Add(text, Path.GetFileName(path));

        // Attributes tell a file from a directory from nothing at all.
        // They come with the one stat that also gives the size and time;
        // only a link, which they mark, is read for its target.
        var attributes = info.Attributes;

        Add(text, ((int)attributes).ToString(CultureInfo.InvariantCulture));
        Add(text, (attributes & FileAttributes.ReparsePoint) != 0 ? info.LinkTarget ?? "" : "");

        if (info.Exists)
        {
            Add(text, info.Length.ToString(CultureInfo.InvariantCulture));
            Add(text, info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    /// Whether <paramref name="path"/> records a complete pass with this
    /// <paramref name="fingerprint"/>, started less than
    /// <see cref="MaxAge"/> before <paramref name="now"/> and not after it.
    /// </summary>
    public static bool Unchanged(string path, string fingerprint, DateTimeOffset now) =>
        UnchangedSince(path, fingerprint, now).HasValue;

    /// <summary>When that pass started, if <see cref="Unchanged"/>; null otherwise.</summary>
    public static DateTimeOffset? UnchangedSince(string path, string fingerprint, DateTimeOffset now) =>
        Last(path) is { } last
        && last.Fingerprint == fingerprint
        && last.Started <= now
        && now - last.Started < MaxAge
            ? last.Started
            : null;

    /// <summary>The last complete pass recorded, or null.</summary>
    public static (DateTimeOffset Started, string Fingerprint)? Last(string path)
    {
        if (CacheFile.TryRead(path, Version) is not [var started, var fingerprint]
            || !long.TryParse(started, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            || fingerprint.Length == 0)
        {
            return null;
        }

        return (DateTimeOffset.FromUnixTimeSeconds(seconds), fingerprint);
    }

    /// <summary>Records a complete pass; false when it could not, which only costs the next run a full pass.</summary>
    public static bool Record(string path, DateTimeOffset started, string fingerprint) =>
        CacheFile.TryWrite(path, Version,
            started.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), fingerprint);
}

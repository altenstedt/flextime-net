using System.Globalization;
using Microsoft.Extensions.Logging;
using Spectre.Console;

namespace Flextime.Daemon;

/// <summary>
/// The scheduled sync's way out before the host is built.  launchd runs
/// sync --once every minute, and most minutes nothing has changed; the
/// decision is the one <see cref="Sync.SyncAndPrint"/> makes, but made
/// before the host, the dependency injection, the logging and the
/// command line framework are set up, which was most of what such a run
/// cost.  A run it does not end goes on as before and decides again, the
/// same way.
/// </summary>
public static class ScheduledSync
{
    public const string Command = "sync";

    public const string Once = "--once";

    /// <summary>
    /// Whether a run may end early: exactly sync --once, with the global
    /// --no-color anywhere after the command (where
    /// <see cref="Colour.CommandFirst"/> leaves it), no terminal on either
    /// side, and no log level below information, so that no line the
    /// host would have logged is missing.  Typed into a terminal, a sync
    /// always asks the server.
    /// </summary>
    public static bool Applies(string[] args, bool inputRedirected, bool outputRedirected, string? logLevel) =>
        args is [Command, .. var rest]
        && rest.Count(arg => arg == Once) == 1
        && rest.All(arg => arg is Once or Colour.Option)
        && Unattended(inputRedirected, outputRedirected)
        && (!Enum.TryParse<LogLevel>(logLevel, out var level) || level >= LogLevel.Information);

    /// <summary>
    /// Run by the service manager, with no terminal on either side; only
    /// such a sync may end without asking the server.
    /// </summary>
    public static bool Unattended(bool inputRedirected, bool outputRedirected) =>
        inputRedirected && outputRedirected;

    /// <summary>
    /// Ends the run if nothing has changed: records that it ran, says so
    /// and returns true.  False, and nothing written, otherwise; then
    /// <paramref name="start"/> is what the check took, for the pass to
    /// start from, or null.
    /// </summary>
    public static bool TryEnd(Sync sync, string runPath, out Sync.Start? start)
    {
        DateTimeOffset last;

        start = null;

        try
        {
            var unchanged = sync.UnchangedSince(out var taken);

            start = taken;

            if (unchanged is not { } since)
            {
                return false;
            }

            last = since;
        }
        catch (Exception)
        {
            // Anything at all: only a cache said no.  The run goes on the
            // usual way, which has its own handling and its own say.
            return false;
        }

        try
        {
            RecordRun(runPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // As in the command: the status row is all this costs.
        }

        AnsiConsole.WriteLine(Sync.Unchanged(last));

        return true;
    }

    /// <summary>
    /// Records that a scheduled sync --once started, for the status
    /// command; see <see cref="StateFiles.SyncRunPath"/>.
    /// </summary>
    public static void RecordRun(string path) =>
        StateFiles.Write(path, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// For a <see cref="Sync"/> made before the host: deciding whether to
    /// skip sends nothing, so it never asks for a client.
    /// </summary>
    public sealed class NoClients : IHttpClientFactory
    {
        public static NoClients Instance { get; } = new();

        public HttpClient CreateClient(string name) =>
            throw new InvalidOperationException("No HTTP client before the host is built.");
    }
}

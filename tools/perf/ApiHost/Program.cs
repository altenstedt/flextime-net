// The fake API for tools/perf: TestApi from flextime-api's tests, on a
// loopback port, logging every request it answers.
//
//   ApiHost <ready-file> <request-log>
//
// Writes the base URL to <ready-file> once it listens, then appends one
// JSON line per finished request to <request-log>: method, path, query
// and status.  Runs until SIGTERM or SIGINT.

using System.Text.Json;
using System.Text.RegularExpressions;
using Inhill.Measurements.Host.Extensions;
using Test.Unit.Measurements.Host;

var ready = args[0];
var requestLog = args[1];

var limits = new RequestLimits
{
    // The first sync uploads every day in one go; nothing here is a
    // limit being measured.
    TokenLimit = 1_000_000_000,
    TokensPerPeriod = 1_000_000,
};

await using var api = new TestApi(limits, kestrel: true);

var finished = new Regex(@"^Request finished HTTP/[\d.]+ (?<method>[A-Z]+) (?<url>\S+) - (?<status>\d{3})\b");

using var log = new StreamWriter(requestLog, append: true) { AutoFlush = true };

File.WriteAllText(ready, api.Client.BaseAddress!.ToString());
Console.WriteLine($"Listening on {api.Client.BaseAddress}");

var stop = new CancellationTokenSource();
using var term = System.Runtime.InteropServices.PosixSignalRegistration.Create(
    System.Runtime.InteropServices.PosixSignal.SIGTERM, context => { context.Cancel = true; stop.Cancel(); });
using var interrupt = System.Runtime.InteropServices.PosixSignalRegistration.Create(
    System.Runtime.InteropServices.PosixSignal.SIGINT, context => { context.Cancel = true; stop.Cancel(); });

while (!stop.IsCancellationRequested)
{
    while (api.Logs.TryDequeue(out var line))
    {
        var match = finished.Match(line);

        if (!match.Success)
        {
            continue;
        }

        var uri = new Uri(match.Groups["url"].Value);

        log.WriteLine(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["t"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["method"] = match.Groups["method"].Value,
            ["path"] = uri.AbsolutePath,
            ["query"] = uri.Query,
            ["status"] = int.Parse(match.Groups["status"].Value),
        }));
    }

    while (api.Problems.TryDequeue(out var problem))
    {
        Console.Error.WriteLine(problem);
    }

    try
    {
        await Task.Delay(50, stop.Token);
    }
    catch (OperationCanceledException)
    {
    }
}

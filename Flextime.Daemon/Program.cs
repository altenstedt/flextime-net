using Flextime;
using ConsoleAppFramework;
using Flextime.Daemon;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

Flextime.TimeZones.UseMacZoneDirectory();

var (accessToken, expires, refreshToken) = await TokenStorage.Read();

var deviceCode = new DeviceCode();
await deviceCode.Initialize();

var computer = new Computer();
await computer.Initialize();

args = Colour.CommandFirst(args);

// The scheduled sync, every minute, mostly finds nothing new; then it
// ends here, before the host is built.  See ScheduledSync.  Otherwise
// its pass starts from what this check took.
Sync.Start? syncStart = null;

// First, so that a skipped run's record and a full pass's output both
// follow the file moved aside.
if (OperatingSystem.IsMacOS()
    && args is [ScheduledSync.Command, ..]
    && ScheduledSync.Unattended(Console.IsInputRedirected, Console.IsOutputRedirected))
{
    SyncLog.Rotate(SyncLog.PathFor(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
}

if (ScheduledSync.Applies(args, Console.IsInputRedirected, Console.IsOutputRedirected,
        Environment.GetEnvironmentVariable("FLEXTIME_LOG_LEVEL"))
    && deviceCode.IsAuthenticated
    && ScheduledSync.TryEnd(new Sync(ScheduledSync.NoClients.Instance, computer), StateFiles.SyncRunPath, out syncStart))
{
    return;
}

// Read here as well as by the global option below: the console logger
// takes its colour when the host is built, before the options are.
Colour.NoColorOption = args.TakeWhile(arg => arg != "--")
    .Any(arg => arg.Equals(Colour.Option, StringComparison.OrdinalIgnoreCase));

// Configuration is read once, never reloaded.  Reloading watches the
// content root, which is the working directory: / under launchd, so
// listen kept / open and a file watcher thread woke for file activity
// anywhere on the disk.  Environment variables and an appsettings.json
// in the working directory are still read, as before.
var configuration = new ConfigurationManager();
configuration.AddInMemoryCollection([new("hostBuilder:reloadConfigOnChange", "false")]);

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    Configuration = configuration,
});

builder.Services.AddSingleton(computer);
builder.Services.AddSingleton(deviceCode);
builder.Services.AddSingleton<PolicyClient>();
builder.Services.AddSingleton<Installer>();
builder.Services.AddApiHttpClient(accessToken, expires, refreshToken);

// Every command is built with all of these, and each takes an
// HttpClient as it is made.  Lazy, so that listen, which runs for days
// and never calls the API, holds no clients, handlers or resilience
// pipelines.
// Sync starts from what the check above took, if it took anything.
builder.Services.AddSingleton(provider =>
    new Sync(provider.GetRequiredService<IHttpClientFactory>(), computer) { Taken = syncStart });
builder.Services.AddSingleton(provider => new Lazy<Sync>(provider.GetRequiredService<Sync>));
builder.Services.AddLazySingleton<PrintInfo>();
builder.Services.AddLazySingleton<PrintData>();
builder.Services.AddLazySingleton<Export>();
builder.Services.AddLazySingleton<LocationClient>();
builder.Services.AddLazySingleton<ComputerClient>();
builder.Services.AddLazySingleton<PauseCommand>();

builder.Logging.AddFilter("Flextime",
    Enum.TryParse<LogLevel>(Environment.GetEnvironmentVariable("FLEXTIME_LOG_LEVEL"), out var logLevel)
        ? logLevel
        : LogLevel.Information);

builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Warning);
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
builder.Logging.AddFilter("Polly", LogLevel.None); // We print manually instead.

builder.Logging.AddSystemdConsole();
builder.Logging.AddSimpleConsole(formatterOptions =>
{
    formatterOptions.SingleLine = true;
    formatterOptions.TimestampFormat = "HH:mm:ss ";
    formatterOptions.ColorBehavior = Colour.Wanted
        ? Microsoft.Extensions.Logging.Console.LoggerColorBehavior.Default
        : Microsoft.Extensions.Logging.Console.LoggerColorBehavior.Disabled;
});

if (OperatingSystem.IsWindows())
{
    builder.Logging.AddEventLog();
}

var app = builder.ToConsoleAppBuilder();

app.ConfigureGlobalOptions((ref ConsoleApp.GlobalOptionsBuilder options) =>
{
    // Declared for the help, and so the commands do not see it.
    return options.AddGlobalOption<bool>(Colour.Option, Colour.Description);
});

app.UseFilter<UnknownCommandFilter>();
app.Add<DaemonCommands>();

await app.RunAsync(args);

// The root help ends with the home page.  A lone --help never reaches a
// filter, and a first argument that is not an option names a command.
if (args is [var first, ..] && first.StartsWith('-') && HomePage.AskedForHelp(args))
{
    Console.WriteLine();
    Console.WriteLine(HomePage.Line);
}

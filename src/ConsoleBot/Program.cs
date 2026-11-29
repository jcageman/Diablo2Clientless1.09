using ConsoleBot.Attack;
using ConsoleBot.Bots;
using ConsoleBot.Bots.Types;
using ConsoleBot.Clients.ExternalMessagingClient;
using ConsoleBot.Escape;
using ConsoleBot.Helpers;
using ConsoleBot.Mule;
using D2NG.Core;
using D2NG.Core.D2GS.Motion;
using D2NG.Core.MonsterData;
using D2NG.Core.ObjectData;
using D2NG.Mule;
using D2NG.Pickit;
using ConsoleBot.TownManagement;
using D2NG.Navigation.Extensions;
using D2NG.Navigation.Services.MapApi;
using ConsoleBot.Exceptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Serilog;
using Serilog.Events;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

var hostBuilder = Host.CreateApplicationBuilder(args);

hostBuilder.Configuration.AddCommandLine(args);
var config = hostBuilder.Configuration;
if (config["config"] == null)
{
    Console.WriteLine("Missing config parameter");
    throw new InvalidProgramException("Missing config parameter");
}

if (config["pickitconfig"] == null)
{
    Console.WriteLine("Missing pickitconfig parameter");
    throw new InvalidProgramException("Missing pickitconfig parameter");
}

if (!File.Exists(config["config"]))
{
    Console.WriteLine("Non-existing file in config parameter");
    throw new InvalidProgramException("Non-existing file in config parameter");
}

if (!File.Exists(config["pickitconfig"]))
{
    Console.WriteLine("Non-existing file in pickitconfig parameter");
    throw new InvalidProgramException("Non-existing file in pickitconfig parameter");
}

hostBuilder.Configuration.AddJsonFile(config["config"], optional: true, reloadOnChange: true);
hostBuilder.Configuration.AddJsonFile(config["pickitconfig"], optional: false, reloadOnChange: true);

if (config["muleconfig"] != null)
{
    if (!File.Exists(config["muleconfig"]))
    {
        Console.WriteLine("Non-existing file in muleconfig parameter");
        throw new InvalidProgramException("Non-existing file in muleconfig parameter");
    }
    hostBuilder.Configuration.AddJsonFile(config["muleconfig"], optional: true, reloadOnChange: true);
}

hostBuilder.Services.AddOptions();
hostBuilder.Services.AddOptions<MuleConfiguration>()
    .Bind(config.GetSection("mule"))
    .ValidateDataAnnotations();
hostBuilder.Services.AddOptions<BotConfiguration>()
    .Bind(config.GetSection("bot"))
    .ValidateDataAnnotations();
hostBuilder.Services.AddOptions<PickitConfiguration>()
    .Bind(config.GetSection("pickit"))
    .ValidateDataAnnotations();
if (config.GetSection("externalMessaging").Exists())
{
    hostBuilder.Services.AddOptions<ExternalMessagingConfiguration>()
        .Bind(config.GetSection("externalMessaging"))
        .ValidateDataAnnotations();
    hostBuilder.Services.AddSingleton<ExternalMessagingClient>();
    hostBuilder.Services.AddSingleton<IExternalMessagingClient>(s => new StrangerWatchingMessagingClient(s.GetRequiredService<ExternalMessagingClient>()));
}
else
{
    hostBuilder.Services.AddSingleton<DummyMessagingClient>();
    hostBuilder.Services.AddSingleton<IExternalMessagingClient>(s => new StrangerWatchingMessagingClient(s.GetRequiredService<DummyMessagingClient>()));
}
var muleConnectionString = config.GetSection("mule")["connectionString"];
if (!string.IsNullOrEmpty(muleConnectionString))
{
    hostBuilder.Services.AddMuleStore(muleConnectionString);
}
hostBuilder.Services.AddSingleton<IMuleService, MuleService>();
hostBuilder.Services.AddSingleton<ITownManagementService, TownManagementService>();
hostBuilder.Services.AddSingleton<IAttackService, AttackService>();
hostBuilder.Services.AddHttpClient();
hostBuilder.Services.AddMemoryCache();
hostBuilder.Services.RegisterBotServices(config);
hostBuilder.Services.RegisterNavigationServices(config);

var logfileName = config.GetSection("bot")["logFile"];
if (string.IsNullOrEmpty(logfileName))
{
    Console.WriteLine("Missing logFile parameter in bot config");
    throw new InvalidProgramException("Missing logFile parameter in bot config");
}
File.Delete(logfileName);

var logLevelName = config.GetSection("bot")["logLevel"] ?? config["logLevel"];
var minimumLevel = LogEventLevel.Information;
if (!string.IsNullOrEmpty(logLevelName) && !Enum.TryParse(logLevelName, ignoreCase: true, out minimumLevel))
{
    Console.WriteLine($"Invalid logLevel '{logLevelName}', expected one of: {string.Join(", ", Enum.GetNames<LogEventLevel>())}");
    throw new InvalidProgramException("Invalid logLevel parameter in bot config");
}

var logConfiguration = new LoggerConfiguration()
    .MinimumLevel.Is(minimumLevel)
    .MinimumLevel.Override("System.Net.Http.HttpClient", LogEventLevel.Warning)
    // Debug and below only ever reach the file: the console cannot keep up with that volume and
    // the clients stall behind it.
    .WriteTo.Console(restrictedToMinimumLevel: LogEventLevel.Information)
    // One file per run, never rolled or capped: startup deletes it anyway, and a rolled log split a
    // run over several files that every script then had to know about.
    .WriteTo.File(logfileName, fileSizeLimitBytes: null);
if (TraceSetup.IsEnabled(config.GetSection("bot")))
{
    logConfiguration.WriteTo.Sink(new D2NG.Core.Tracing.TraceLogSink());
}

Log.Logger = logConfiguration.CreateLogger();
TraceSetup.Start(config.GetSection("bot"), logfileName);

// Optional second log holding one line per item the pickit judged, so the main log stays readable.
var pickitLogFile = config.GetSection("bot")["pickitLogFile"];
if (!string.IsNullOrEmpty(pickitLogFile))
{
    File.Delete(pickitLogFile);
    PickitAudit.Configure(new LoggerConfiguration()
        .MinimumLevel.Information()
        .WriteTo.File(pickitLogFile, fileSizeLimitBytes: null)
        .CreateLogger());
    Log.Logger.Information("Writing pickit decisions to {PickitLogFile}", pickitLogFile);
}

hostBuilder.Logging.ClearProviders();
hostBuilder.Logging.AddSerilog();
hostBuilder.Logging.SetMinimumLevel(minimumLevel switch
{
    LogEventLevel.Verbose => LogLevel.Trace,
    LogEventLevel.Debug => LogLevel.Debug,
    LogEventLevel.Warning => LogLevel.Warning,
    LogEventLevel.Error => LogLevel.Error,
    LogEventLevel.Fatal => LogLevel.Critical,
    _ => LogLevel.Information,
});
// Game data - the item tables and the monster resistances - lives in a data folder beside the run
// configs rather than in the build, so regenerating it after a realm patch does not need a rebuild.
// --datadir overrides where to look.
var dataDirectory = config["datadir"]
    ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(config["config"])), "data");
GameDataLocation.Use(dataDirectory);

// Checked here rather than on the first item that drops, because without these no item can be
// parsed at all and the failure would otherwise surface deep inside a run.
var missingData = GameDataLocation.MissingRequiredFiles();
if (missingData.Count > 0)
{
    Console.WriteLine(
        $"Missing game data file(s) {string.Join(", ", missingData)} in {string.Join(" or ", GameDataLocation.Directories())}");
    throw new InvalidProgramException("Missing game data files");
}

var monsterResists = MonsterResistTable.Empty;
if (GameDataLocation.TryResolve(GameDataLocation.MonsterResistsFile, out var monsterResistFile))
{
    monsterResists = MonsterResistTable.Load(monsterResistFile);
}
else
{
    Log.Logger.Warning(
        "No {File} in {DataDirectory}, so immunity checks fall back to the cases hardcoded in the bots. "
        + "Generate it with: MpqData --gamedir \"<Diablo 2 install>\" --out \"{DataDirectory}\"",
        GameDataLocation.MonsterResistsFile,
        dataDirectory);
}

hostBuilder.Services.AddSingleton(monsterResists);
// Every client the bot creates moves monsters along their path at their speed.
MonsterMotionSettings.DefaultMode = MonsterMotion.Simulated;
TracedSettings.Apply(config.GetSection("bot"));

// Shrine objects by class id, so a bot can pick health and mana shrines out of the map api's preset
// objects and recognise shrine world objects when they come into view.
var shrines = ShrineTable.Empty;
if (GameDataLocation.TryResolve(GameDataLocation.ShrinesFile, out var shrineFile))
{
    shrines = ShrineTable.Load(shrineFile);
}
else
{
    Log.Logger.Warning(
        "No {File} in {DataDirectory}, so shrines are not recognised. Generate it with: MpqData --gamedir \"<Diablo 2 install>\" --out \"{DataDirectory}\"",
        GameDataLocation.ShrinesFile,
        dataDirectory);
}

hostBuilder.Services.AddSingleton(shrines);

// Like the game data, the list of our own accounts sits beside the run configs; --knownaccounts
// overrides it. Without it a bot cannot tell a stranger from a mule, so it does not start.
var knownAccountsFile = config["knownaccounts"]
    ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(config["config"])), KnownAccounts.FileName);
if (!File.Exists(knownAccountsFile))
{
    Console.WriteLine($"Missing {knownAccountsFile}: the list of our own accounts, so a stranger whispering or joining can be told apart");
    throw new InvalidProgramException("Missing known accounts file");
}

var knownAccounts = KnownAccounts.Load(knownAccountsFile);
Log.Logger.Information("{Count} known accounts from {File}", knownAccounts.Count, knownAccountsFile);

hostBuilder.Services.AddSingleton<IBotFactory, BotFactory>();

var host = hostBuilder.Build();
var botFactory = host.Services.GetRequiredService<IBotFactory>();
D2NG.Pickit.Pickit.Configure(host.Services.GetRequiredService<IOptions<PickitConfiguration>>().Value);
StrangerEscape.Configure(knownAccounts, host.Services.GetRequiredService<IExternalMessagingClient>());

// Nip rules with a '[maxquantity]' count what is already on the mules, not just what the character holds.
var muleRepository = host.Services.GetService<IMuleRepository>();
if (muleRepository != null)
{
    var muleAccounts = host.Services.GetRequiredService<IOptions<MuleConfiguration>>().Value.Accounts?.Select(a => a.Username) ?? [];
    var muledItemStock = new MuledItemStock(muleRepository, muleAccounts, host.Services.GetRequiredService<ILogger<MuledItemStock>>());
    await muledItemStock.Refresh();
    D2NG.Pickit.Pickit.MuledItems = muledItemStock.Current;
}

// The bot cannot path anywhere without the map API, so check it before logging on rather than
// creating games that abort the moment they need a path.
var mapApiUrl = host.Services.GetRequiredService<IOptions<MapConfiguration>>().Value.ApiUrl;
if (!await host.Services.GetRequiredService<IMapApiService>().IsAvailable())
{
    await StopWithFatalError(
        host,
        $"Map API at {mapApiUrl} is not reachable. Start the map server (d2mapapi) first, or correct map:apiUrl in the config. Not starting the bot.",
        exception: null);
    return 1;
}

Log.Logger.Information("Map API at {MapApiUrl} is reachable", mapApiUrl);

while (true)
{
    try
    {
        var botConfiguration = host.Services.GetRequiredService<IOptions<BotConfiguration>>();
        var botInstance = botFactory.CreateBot(botConfiguration.Value.BotType);
        await botInstance.Run();
        if (StrangerEscape.StopRequested)
        {
            return await StopForStranger();
        }

        if (botInstance.RunsOnce)
        {
            await Log.CloseAndFlushAsync();
            return 0;
        }
    }
    catch (Exception e) when (StrangerEscape.StopRequested)
    {
        Log.Logger.Warning(e, "Bot ended with an exception after a stranger noticed it");
        return await StopForStranger();
    }
    catch (MapServerUnavailableException e)
    {
        // Restarting cannot help: every game would abort the same way.
        await StopWithFatalError(
            host,
            $"Map API at {mapApiUrl} went away while running. Start the map server (d2mapapi) and run the bot again. Stopping instead of restarting.",
            e);
        return 1;
    }
    catch (Exception e)
    {
        var botConfiguration = host.Services.GetRequiredService<IOptions<BotConfiguration>>();
        if (botConfiguration.Value.BotType.Equals("rush", StringComparison.OrdinalIgnoreCase)
            || botConfiguration.Value.BotType.Equals("leveling", StringComparison.OrdinalIgnoreCase))
        {
            await StopWithFatalError(host, $"{botConfiguration.Value.BotType} failed: {e.Message}", e);
            return 1;
        }

        var externalClient = host.Services.GetRequiredService<IExternalMessagingClient>();
        Log.Logger.Error(e, "Bot crashed with exception {Message}, restarting", e.Message);
        await externalClient.SendMessage($"Bot crashed with exception {e.Message}, restarting");
        await Task.Delay(TimeSpan.FromSeconds(30));
    }
}

// Nothing restarts a bot after this: starting it again is for whoever read the message.
static async Task<int> StopForStranger()
{
    Log.Logger.Fatal("Stopped because a stranger noticed the bot: {Reason}", StrangerEscape.Reason);
    await Task.WhenAny(StrangerEscape.Response, Task.Delay(TimeSpan.FromSeconds(30)));
    await Log.CloseAndFlushAsync();
    return 0;
}

static async Task StopWithFatalError(IHost host, string message, Exception exception)
{
    if (exception == null)
    {
        Log.Logger.Fatal("{Message}", message);
    }
    else
    {
        Log.Logger.Fatal(exception, "{Message}", message);
    }

    Console.WriteLine(message);
    await host.Services.GetRequiredService<IExternalMessagingClient>().SendMessage(message);
    await Log.CloseAndFlushAsync();
}

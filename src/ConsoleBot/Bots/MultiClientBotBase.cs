using ConsoleBot.Chicken;
using ConsoleBot.Bots.Types;
using ConsoleBot.Clients.ExternalMessagingClient;
using ConsoleBot.Escape;
using ConsoleBot.Helpers;
using ConsoleBot.Mule;
using D2NG.Core;
using D2NG.Core.D2GS;
using D2NG.Core.D2GS.Enums;
using D2NG.Core.D2GS.Items;
using D2NG.Core.D2GS.Packet;
using D2NG.Core.D2GS.Packet.Incoming;
using D2NG.Core.D2GS.Players;
using D2NG.Core.Tracing;
using D2NG.Navigation.Extensions;
using D2NG.Navigation.Services.Pathing;
using Microsoft.Extensions.Options;
using Serilog;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ConsoleBot.Bots;

public abstract class MultiClientBotBase : IBotInstance
{
    protected readonly BotConfiguration _config;
    protected readonly IExternalMessagingClient _externalMessagingClient;
    protected readonly IMuleService _muleService;
    protected readonly IPathingService _pathingService;
    private readonly MultiClientConfiguration _multiClientConfig;
    protected TaskCompletionSource<bool> NextGame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, ManualResetEvent> PlayersInGame = new();
    protected HashSet<string> ClientsNeedingMule = [];
    private readonly Dictionary<string, int> _muleFailuresInARow = [];
    private readonly SpatialGrid<Item> _pickitItemsOnGround = new();
    private int _picksThisGame;
    private int _givenUpThisGame;
    private readonly ConcurrentDictionary<uint, int> _pickitAttempts = new();
    private readonly ConcurrentDictionary<uint, bool> _pickedUp = new();
    private readonly ConcurrentDictionary<uint, int> _pickitReAdds = new();

    /// <summary>
    /// How many times a single item is put back on the list after a failed pickup. Enough that an
    /// item merely out of sight survives, few enough that one that genuinely cannot be taken stops
    /// the character retrying it forever instead of moving on.
    /// </summary>
    private const int MaxPickupAttempts = 3;

    /// <summary>
    /// How many times an item is put back regardless of why the pickup failed, so one that can
    /// never be reached at all is eventually left rather than retried for the whole game.
    /// </summary>
    private const int MaxPickupReAdds = 12;

    /// <summary>
    /// Close enough that a failed pickup is about the item rather than about the walk. Measured
    /// failures land in two groups: right on top of the item at nought to seven units, or fifty to
    /// a hundred and seventy away having never arrived. At five this counted the first group as
    /// walks and let them run to the loose bound - thirteen round trips for an item instead of
    /// three.
    /// </summary>
    private const double WithinReach = 12;

    /// <summary>How far a character will go for a rejuvenation, whatever its normal pickup range.</summary>
    private const double RejuvenationPickupRadius = 60;

    /// <summary>How many full rejuvenations a character will carry. They are the best thing it can
    /// be holding when something goes wrong, so they displace lesser potions rather than queue
    /// behind them.</summary>
    private const int FullRejuvenationsWanted = 6;

    /// <summary>Fifteen at most in the inventory, the user's number; anything beyond is left on the ground.</summary>
    protected const int RejuvenationsToKeep = 15;
    private readonly SpatialGrid<Item> _pickitPotionsOnGround = new();
    private readonly List<Client> _clients = [];

    /// <summary>
    /// How much closer another client has to be before a drop is left to it. Without a margin the
    /// two nearest clients hand the same item back and forth.
    /// </summary>
    private const double ItemClaimMargin = 5;

    /// <summary>
    /// How long a drop is reserved for the client nearest to it. After this it goes to whoever can
    /// reach it, because the nearest client may be one that is never going to walk over: it could
    /// be fighting, or only looting around its group.
    /// </summary>
    private static readonly TimeSpan ItemClaimGrace = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<uint, DateTime> _itemFirstSeen = new();

    public MultiClientBotBase(IOptions<BotConfiguration> config, IOptions<MultiClientConfiguration> multiClientConfig,
        IExternalMessagingClient externalMessagingClient, IMuleService muleService, IPathingService pathingService)
    {
        _config = config.Value;
        _externalMessagingClient = externalMessagingClient;
        _muleService = muleService;
        _pathingService = pathingService;
        _multiClientConfig = multiClientConfig.Value;
    }

    public abstract string GetName();

    public async Task Run()
    {
        _multiClientConfig.Validate();
        var clients = new List<Client>();
        foreach (var account in _multiClientConfig.Accounts)
        {
            var client = new Client();
            ChickenService.Attach(client, account.Chicken ?? _config.Chicken, StaysForCorpse(account));
            client.OnReceivedPacketEvent(InComingPacket.EventMessage, (packet) => HandleEventMessage(client, new EventNotifyPacket(packet)));
            client.Game.OnWorldItemEvent(i => HandleItemDrop(client.Game, i));
            _externalMessagingClient.RegisterClient(client);
            PostInitializeClient(client, account);
            PlayersInGame.TryAdd(account.Character.ToLower(), new ManualResetEvent(false));
            clients.Add(client);
            _clients.Add(client);
        }

        var firstFiller = clients.First();
        firstFiller.OnReceivedPacketEvent(InComingPacket.PlayerInGame, (packet) => PlayerInGame(firstFiller, new PlayerInGamePacket(packet).Name));
        firstFiller.OnReceivedPacketEvent(InComingPacket.AssignPlayer, (packet) => PlayerInGame(firstFiller, new AssignPlayerPacket(packet).Name));
        firstFiller.OnReceivedPacketEvent(InComingPacket.ReceiveChat, (packet) =>
        {
            var chatPacket = new ChatPacket(packet);
            if (chatPacket.Message.Contains("next") || chatPacket.Message == "ng")
            {
                Log.Information("Chat from {Character} (type {ChatType}): \"{Message}\", going to the next game", chatPacket.CharacterName, chatPacket.ChatType, chatPacket.Message);
                NextGame.TrySetResult(true);
            }
        });

        int gameCount = 1;
        var gamesRun = 0;
        var muleDuringGame = new List<Client>();
        var backgroundMules = Task.CompletedTask;
        while (true)
        {
            // A stop file beside the log is the clean way out. Killing the process leaves every
            // character in its game on the realm for minutes, and the next start cannot join them.
            var stopFile = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_config.LogFile)) ?? ".", "stop.txt");
            if (System.IO.File.Exists(stopFile))
            {
                System.IO.File.Delete(stopFile);
                RequestStop("stop file found");
            }

            if (StrangerEscape.StopRequested)
            {
                RequestStop($"a stranger noticed the bot: {StrangerEscape.Reason}");
            }

            if (StopBatch)
            {
                Log.Fatal("Ending the batch: {Reason}", StopReason);
                // The clients' listener and ping threads are foreground threads; with them still
                // connected the process outlived every batch end and had to be killed by hand.
                await LeaveGameAndDisconnectWithAllClients(clients);
                return;
            }

            // An item that went out of sight and came back is on the list under both ids.
            var leftItems = PickitItemsLeft().Where(IsRunArea).DistinctBy(i => (i.Name, i.Location)).ToList();
            var leftOnGround = leftItems.Count;
            if (_picksThisGame + leftOnGround + _givenUpThisGame > 0)
            {
                Log.Information("Run pickups: {Picked} picked up, {Left} left on the ground, {GivenUp} given up{Leftovers}",
                    _picksThisGame, leftOnGround, _givenUpThisGame,
                    leftOnGround == 0 ? "" : ": " + string.Join(", ", leftItems.Select(i => $"{i.Name} at {i.Location}")));
            }

            _picksThisGame = 0;
            _givenUpThisGame = 0;
            _pickitItemsOnGround.Clear();
            _pickitPotionsOnGround.Clear();
            _itemFirstSeen.Clear();
            _pickitAttempts.Clear();
            _pickedUp.Clear();
            _pickitReAdds.Clear();
            foreach (var playerInGame in PlayersInGame)
            {
                playerInGame.Value.Reset();
            }

            // Declared for the bots and never called: the chaos sanctuary's state ran on from game to
            // game, so a Diablo portal flag from the first game let every later benched chicken back
            // into a seal, and dead bosses from earlier games hid new ones under reused ids.
            ResetForNextRun();

            // A mule run started during the last game has to be over before its client is moved again.
            await backgroundMules;
            muleDuringGame = [];

            NextGame = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Log.Information($"Joining next game {_config.GameNamePrefix}{gameCount}");

            try
            {
                await Task.WhenAll(clients
                    .Where(c => ClientsNeedingMule.Contains(c.LoggedInUserName()) && c.Game.IsInGame())
                    .Select(c => _muleService.PrepareForMule(c)));

                var leaveAndRejoinTasks = clients.Select(async (client, index) =>
                {
                    var account = _multiClientConfig.Accounts[index];
                    return await LeaveGameAndRejoinMCPWithRetry(client, account);
                }).ToList();
                var rejoinResults = await Task.WhenAll(leaveAndRejoinTasks);
                if (rejoinResults.Any(r => !r))
                {
                    gameCount++;
                    continue;
                }

                // A client the bot can play without mules while the others play, and joins late once it is done.
                var muling = clients.Where(c => ClientsNeedingMule.Contains(c.LoggedInUserName())).ToList();
                muleDuringGame = muling.Count > 0 && muling.Count < clients.Count && !muling.Contains(firstFiller)
                    && CanRunWithout(muling, clients.Except(muling).ToList())
                    ? muling
                    : [];
                if (muleDuringGame.Count > 0)
                {
                    var during = muleDuringGame;
                    backgroundMules = Task.Run(async () =>
                    {
                        foreach (var client in during)
                        {
                            await MuleClient(client);
                        }
                    });
                }

                foreach (var client in ClientsNeedingMule.Where(name => !muleDuringGame.Exists(c => c.LoggedInUserName() == name)))
                {
                    if (StrangerEscape.StopRequested)
                    {
                        break;
                    }

                    await MuleClient(clients.Single(c => c.LoggedInUserName() == client));
                }
                if (StrangerEscape.StopRequested)
                {
                    continue;
                }

                ClientsNeedingMule.Clear();
                if(_multiClientConfig.ShouldCreateGames)
                {
                    var result = await RealmConnectHelpers.CreateGameWithRetry(gameCount, firstFiller, _config, _multiClientConfig.Accounts.First());
                    gameCount = result.Item2;
                    if (!result.Item1)
                    {
                        gameCount++;
                        await Task.Delay(TimeSpan.FromSeconds(60));
                        continue;
                    }
                }

            }
            catch (Exception e)
            {
                Log.Error($"Failed one or more creates and joins, disconnecting clients {e}");
                await LeaveGameAndDisconnectWithAllClients(clients);
                gameCount++;
                continue;
            }

            // Only the clients that can join at once hold the run back. The game server makes the rest
            // wait out its connection window, and the party waiting with them stood 17s in town a
            // game for a sixth character that made the clear 9s faster; they come in like a rejoin.
            var partyPrepared = _partyPrepared = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Clients muling during the game go last, after the rest, and join once their mule run is done.
            var order = Enumerable.Range(0, clients.Count).OrderBy(i => muleDuringGame.Contains(clients[i]) ? 1 : 0).ToList();
            var orderedClients = order.Select(i => clients[i]).ToList();
            var orderedAccounts = order.Select(i => _multiClientConfig.Accounts[i]).ToList();
            var prepareTasks = new List<Task<bool>>();
            for (int k = 0; k < orderedClients.Count; k++)
            {
                prepareTasks.Add(muleDuringGame.Contains(orderedClients[k])
                    ? JoinAfterMule(backgroundMules, orderedClients[k], orderedAccounts[k], gameCount)
                    : InternalPrepareForRun(orderedClients[k], orderedAccounts[k], RealmConnectHelpers.JoinDelayFor(k), gameCount));
            }

            var firstGroup = Math.Min(clients.Count - muleDuringGame.Count, RealmConnectHelpers.ClientsPerConnectionWindow);
            var partyClients = orderedClients.Take(firstGroup).ToList();
            var gameForSetUp = gameCount;
            var setUp = new Lazy<Task<bool>>(() => SetUpParty(clients, orderedAccounts.Take(firstGroup).ToList(), gameForSetUp, firstFiller));
            var earlyRuns = Enumerable.Range(0, firstGroup)
                .Select(k => RunBeforePartyIfAllowed(orderedClients[k], orderedAccounts[k], prepareTasks[k], partyClients, gameCount, partyPrepared.Task, setUp))
                .ToList();
            try
            {
                var townResults = await Task.WhenAll(prepareTasks.Take(firstGroup));
                if (townResults.Any(r => !r))
                {
                    var failedAccounts = string.Join(",", townResults.Select((r, idx) => (orderedClients[idx], r)).Where(i => !i.r).Select(c => c.Item1.LoggedInUserName()));
                    Log.Warning($"One or more accounts {failedAccounts} failed there join or prepare task");
                    await GiveUpEarlyRuns(partyPrepared, earlyRuns);
                    await AwaitLateJoiners(prepareTasks.Skip(firstGroup));
                    gameCount++;
                    continue;
                }
            }
            catch (Exception e)
            {
                Log.Error($"Failed one or more town tasks with exception {e}");
                await GiveUpEarlyRuns(partyPrepared, earlyRuns);
                await AwaitLateJoiners(prepareTasks.Skip(firstGroup));
                continue;
            }

            if (!await setUp.Value)
            {
                Log.Information($"Not all players joined the game in time, retrying");
                await GiveUpEarlyRuns(partyPrepared, earlyRuns);
                await AwaitLateJoiners(prepareTasks.Skip(firstGroup));
                gameCount++;
                continue;
            }

            partyPrepared.TrySetResult(true);
            try
            {
                var clientTasks = new List<Task<bool>>();
                for (int k = 0; k < orderedClients.Count; k++)
                {
                    clientTasks.Add(k < firstGroup
                        ? await earlyRuns[k] ?? Traced(orderedClients[k], "run", PerformRun(orderedClients[k], orderedAccounts[k]))
                        : Traced(orderedClients[k], "run", PerformLateRun(orderedClients[k], orderedAccounts[k], prepareTasks[k])));
                }

                var clientResults = await Task.WhenAll(clientTasks);
                if (clientResults.Any(r => !r))
                {
                    Log.Warning($"One or more characters failed there run task");
                }
            }
            catch (Exception e)
            {
                Log.Error($"Failed one or more tasks with exception {e}");
            }

            gamesRun++;
            if (_multiClientConfig.MaxGames > 0 && gamesRun >= _multiClientConfig.MaxGames)
            {
                RequestStop($"{gamesRun} games run, the configured maximum");
            }

            Log.Information($"Going to next game");
            gameCount++;
        }
    }

    /// <summary>
    /// Asked of a first-group client whose prepare succeeded: completes true once it may start its run without waiting
    /// for the rest of the group to prepare, false to start with the group. <paramref name="partyPrepared"/> is
    /// <see cref="PartyPrepared"/>. A run started early must wait on that before it changes anything the others'
    /// prepare still uses. By default no client starts early.
    /// </summary>
    protected virtual Task<bool> StartsRunBeforeParty(Client client, IReadOnlyList<Client> party, Task<bool> partyPrepared)
        => Task.FromResult(false);

    /// <summary>
    /// True once every client of the first group has prepared and the party is set up, false once one failed and the
    /// game is given up. Already true when a run starts with the group.
    /// </summary>
    protected Task<bool> PartyPrepared => _partyPrepared.Task;

    private TaskCompletionSource<bool> _partyPrepared = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The game count each client last started its prepare in, so a party is set up only once all of it has joined.</summary>
    private readonly ConcurrentDictionary<Client, int> _preparingIn = new();

    /// <summary>What every run needs before it starts: the whole first group in the game, the bot's set-up and the invites.</summary>
    private async Task<bool> SetUpParty(List<Client> clients, IReadOnlyList<AccountConfig> firstGroup, int gameCount, Client firstFiller)
    {
        var firstGroupInGame = firstGroup.Select(a => PlayersInGame[a.Character.ToLower()]).ToArray();
        if (!WaitHandle.WaitAll(firstGroupInGame, TimeSpan.FromSeconds(5)))
        {
            return false;
        }

        await Task.WhenAny(PostInitializeAllJoined(clients), Task.Delay(TimeSpan.FromSeconds(2)));

        foreach (var player in firstFiller.Game.Players)
        {
            if (firstFiller.Game.Me.Id == player.Id)
            {
                continue;
            }

            firstFiller.Game.InvitePlayer(player);
        }

        _currentGameCount = gameCount;
        _partyLeader = firstFiller;
        return true;
    }

    /// <summary>
    /// The run of a client <see cref="StartsRunBeforeParty"/> lets go early, started once the party can be set up; null
    /// for every other client, which starts with the group.
    /// </summary>
    private async Task<Task<bool>> RunBeforePartyIfAllowed(Client client, AccountConfig account, Task<bool> prepare,
        List<Client> party, int gameCount, Task<bool> partyPrepared, Lazy<Task<bool>> setUp)
    {
        try
        {
            // A prepare that failed or threw is the group's wait to report.
            if (!await prepare || !await StartsRunBeforeParty(client, party, partyPrepared))
            {
                return null;
            }
        }
        catch (Exception e)
        {
            Log.Warning("{Client} could not be started before the party: {Error}", client.LoggedInUserName(), e.Message);
            return null;
        }

        // The set-up reads every member's character, so all of them have to be in this game.
        if (partyPrepared.IsCompleted
            || !party.All(member => _preparingIn.TryGetValue(member, out var game) && game == gameCount)
            || !await setUp.Value
            || partyPrepared.IsCompleted)
        {
            return null;
        }

        Log.Information("{Character} starts its run before the rest of the party has prepared", client.Game.Me?.Name);
        return Traced(client, "run", PerformRun(client, account));
    }

    /// <summary>A run started before the party ends with the game it was started for: told so, then waited for.</summary>
    private async Task GiveUpEarlyRuns(TaskCompletionSource<bool> partyPrepared, List<Task<Task<bool>>> earlyRuns)
    {
        partyPrepared.TrySetResult(false);
        foreach (var early in earlyRuns)
        {
            try
            {
                if (await early is { } run)
                {
                    NextGame.TrySetResult(true);
                    await run;
                }
            }
            catch (Exception e)
            {
                Log.Warning("A run started before the party failed while the game was given up: {Error}", e.Message);
            }
        }
    }

    /// <summary>Whether this character stays in the game after dying, for a bot that brings it back to its corpse.</summary>
    protected virtual bool StaysForCorpse(AccountConfig account) => false;

    protected virtual Task PostInitializeAllJoined(List<Client> clients)
    {
        return Task.CompletedTask;
    }

    private int _currentGameCount;

    private Client _partyLeader;

    /// <summary>
    /// Puts a client that left the running game back into it - after a chicken, the rest of the game
    /// is still worth its share of the experience - and back into the party, without which it would
    /// get none of it.
    /// </summary>
    /// <param name="giveUp">Besides the game ending, when the bot no longer wants the rejoin; checked between its steps.</param>
    protected async Task<bool> RejoinCurrentGame(Client client, AccountConfig account, Func<bool> giveUp = null)
    {
        bool Abandoned() => StrangerEscape.FleeRequested || NextGame.Task.IsCompleted || (giveUp?.Invoke() ?? false);
        if (Abandoned())
        {
            return false;
        }

        Log.Information("{Client} rejoining game {Prefix}{Count}", client.LoggedInUserName(), _config.GameNamePrefix, _currentGameCount);
        if (!await LeaveGameAndRejoinMCPWithRetry(client, account)
            || Abandoned()
            || !await RealmConnectHelpers.JoinGameWithRetry(_currentGameCount, client, _config, account, Abandoned))
        {
            Log.Warning("{Client} could not rejoin game {Prefix}{Count}", client.LoggedInUserName(), _config.GameNamePrefix, _currentGameCount);
            return false;
        }

        if (!GeneralHelpers.TryWithTimeout(
            (_) => Abandoned() || (client.Game.Me != null && client.Game.Me.Location.X != 0 && client.Game.Me.Location.Y != 0),
            TimeSpan.FromSeconds(5)) || Abandoned())
        {
            return false;
        }

        await EnsureInParty(client, Abandoned);
        return !Abandoned();
    }

    /// <summary>
    /// Gets a client that joined after the party formed into it, and checks that it took. One invite
    /// sent right after joining raced the leader learning about the new player: an amazon who rejoined
    /// was left outside the party, the server refused her the taxi's portal three times, and she
    /// missed the whole Diablo fight.
    /// </summary>
    private async Task EnsureInParty(Client client, Func<bool> abandoned = null)
    {
        var waited = Stopwatch.StartNew();
        while (waited.Elapsed < PartyJoinTimeout && client.Game.IsInGame() && !(abandoned?.Invoke() ?? false))
        {
            // The leader invites when he can. When he is the one rejoining, or out himself, anyone
            // already in the party can: a member left outside it gets no shouts and no party
            // positions, and the party's portals refuse him.
            var inviter = PartyInviter(client);
            var inviterSelf = inviter?.Game.Me;
            var self = client.Game.Me;
            if (inviterSelf == null || self == null)
            {
                return;
            }

            var me = inviter.Game.Players.FirstOrDefault(p => p.Id == self.Id);
            var inviterPlayer = client.Game.Players.FirstOrDefault(p => p.Id == inviterSelf.Id);
            if (inviterPlayer != null && client.Game.IsInPartyWith(inviterPlayer))
            {
                return;
            }

            if (me != null)
            {
                inviter.Game.InvitePlayer(me);
            }

            await Task.Delay(500);
            if (inviterPlayer != null)
            {
                client.Game.AcceptInvite(inviterPlayer);
            }

            await Task.Delay(500);
        }

        if (client.Game.IsInGame() && !(abandoned?.Invoke() ?? false))
        {
            Log.Warning("{Character} is not in the party {Seconds:F0}s after joining", client.Game.Me?.Name, waited.Elapsed.TotalSeconds);
        }
    }

    /// <summary>
    /// The leader when he is in the party, else anyone who is, else the leader anyway. A leader whose own
    /// rejoin left him outside the party would otherwise start a second one.
    /// </summary>
    private Client PartyInviter(Client client)
    {
        var leader = _partyLeader;
        var leaderPresent = leader != null && leader != client && leader.Game.IsInGame() && leader.Game.Me != null;
        if (leaderPresent && leader.Game.IsInParty())
        {
            return leader;
        }

        return _clients.FirstOrDefault(other => other != client && other.Game.IsInGame() && other.Game.Me != null && other.Game.IsInParty())
            ?? (leaderPresent ? leader : null);
    }

    private static readonly TimeSpan PartyJoinTimeout = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Whether the party can play while the <paramref name="absent"/> clients mule, joining late once done. No bot
    /// can by default: one that can says so, and the first client, who creates the game and leads the party, never mules then.
    /// </summary>
    protected virtual bool CanRunWithout(IReadOnlyList<Client> absent, IReadOnlyList<Client> present) => false;

    private async Task<bool> JoinAfterMule(Task mules, Client client, AccountConfig account, int gameCount)
    {
        await mules;
        return await InternalPrepareForRun(client, account, TimeSpan.Zero, gameCount);
    }

    private async Task MuleClient(Client foundClient)
    {
        var client = foundClient.LoggedInUserName();
        Log.Information("{Client}: needs mule, starting mule", client);

        // Whether a mule run actually emptied anything only went to the chat client, so
        // a mule that offloaded nothing looked exactly like one that worked, and the
        // same items came back for another run next game.
        var before = InventoryHelpers.ItemsWorthKeeping(foundClient.Game).Count;
        var muled = await _muleService.MuleItemsForClient(foundClient);
        var after = InventoryHelpers.ItemsWorthKeeping(foundClient.Game).Count;
        if (!muled)
        {
            // One failed mule run usually succeeds on the retry; only a second one in a row
            // is worth a message.
            var failures = _muleFailuresInARow[client] = _muleFailuresInARow.GetValueOrDefault(client) + 1;
            Log.Warning("{Client} mule run failed ({Count} in a row), still carrying {After} of {Before} items", client, failures, after, before);
            if (failures >= 2)
            {
                await _externalMessagingClient.SendMessage($"{client}: failed mule {failures} times in a row");
            }
        }
        else
        {
            _muleFailuresInARow.Remove(client);
            if (after >= before)
            {
                Log.Warning("{Client} mule run finished but offloaded nothing, still carrying {After} items: the mules have no room either", client, after);
            }
            else
            {
                Log.Information("{Client} muled {Offloaded} items, {After} left", client, before - after, after);
            }
        }
    }

    private async Task<bool> PerformLateRun(Client client, AccountConfig account, Task<bool> prepare)
    {
        if (!await prepare)
        {
            Log.Warning("{Client} could not join game {Prefix}{Count} late, the party goes on without it", client.LoggedInUserName(), _config.GameNamePrefix, _currentGameCount);
            return false;
        }

        await EnsureInParty(client);
        return await PerformRun(client, account);
    }

    private static async Task AwaitLateJoiners(IEnumerable<Task<bool>> lateJoiners)
    {
        try
        {
            await Task.WhenAll(lateJoiners);
        }
        catch (Exception e)
        {
            Log.Warning("A late join failed while the game was given up: {Error}", e.Message);
        }
    }

    private async Task<bool> InternalPrepareForRun(Client client, AccountConfig account, TimeSpan waitToJoinTime, int gameCount)
    {
        // A late joiner still waiting or retrying when the game is over gives up: after the server
        // dropped a game, one spent 30s retrying it while the party waited to start the next.
        var nextGame = NextGame;
        await Task.WhenAny(Task.Delay(waitToJoinTime), nextGame.Task);
        if (nextGame.Task.IsCompleted
            || (!client.Game.IsInGame() && !await RealmConnectHelpers.JoinGameWithRetry(gameCount, client, _config, account, () => nextGame.Task.IsCompleted)))
        {
            Log.Warning($"Client {client.LoggedInUserName()} failed to join game, retrying new game");
            return false;
        }

        var timer = new Stopwatch();
        timer.Start();
        while (client.Game.Me == null && timer.Elapsed < TimeSpan.FromSeconds(3))
        {
            await Task.Delay(100);
        }

        if (client.Game.Me == null)
        {
            Log.Error($"{client.Game.Me.Name} failed to initialize Me");
            return false;
        }

        client.Game.RequestUpdate(client.Game.Me.Id);
        if (!GeneralHelpers.TryWithTimeout(
            (_) => client.Game.Me.Location.X != 0 && client.Game.Me.Location.Y != 0,
            TimeSpan.FromSeconds(5)))
        {
            Log.Error($"{client.Game.Me.Name} failed to initialize current location");
            return false;
        }

        _preparingIn[client] = gameCount;
        return await Traced(client, "prepare", PrepareForRun(client, account));
    }

    private static async Task<bool> Traced(Client client, string step, Task<bool> work)
    {
        var started = DateTime.UtcNow;
        TraceEvents.Step(client.Game, step, StepPhase.Start);
        try
        {
            var ok = await work;
            TraceEvents.Step(client.Game, step, StepPhase.End, outcome: ok ? StepOutcome.Ok : StepOutcome.Failed, duration: DateTime.UtcNow - started);
            return ok;
        }
        catch (Exception e)
        {
            TraceEvents.Step(client.Game, step, StepPhase.End, outcome: StepOutcome.Failed, reason: $"{e.GetType().Name}: {e.Message}", duration: DateTime.UtcNow - started);
            throw;
        }
    }

    /// <summary>
    /// Picks up drops and tops up potions. <paramref name="anchor"/> is the point loot is measured
    /// from, defaulting to the client itself; a client travelling with a group passes the group's
    /// position so fetching an item can never walk it away from everyone else. Potions stay
    /// measured from the client, since running dry is a survival problem rather than a loot one.
    /// </summary>
    /// <summary>
    /// Where the nearest item waiting to be picked up is, anywhere in the level, or null when there
    /// is nothing left to collect. For a character that has run out of things to kill but can still
    /// cross the level quickly.
    /// </summary>
    protected Point NearestPickitLocation(Client client, Point from)
    {
        Point nearest = null;
        var nearestDistance = double.MaxValue;

        // Potions as well as loot. A rejuvenation is refused by the pickit rules, so the only thing
        // that ever collects one is the potion path, and that only looks within its own radius at
        // the moment it drops. Anything it missed lies there for the rest of the game unless the
        // character with nothing left to do goes and gets it.
        foreach (var item in _pickitItemsOnGround.Snapshot().Concat(_pickitPotionsOnGround.Snapshot()))
        {
            if (IsReservedForAnotherClient(client, item))
            {
                continue;
            }

            var distance = from.Distance(item.Location);
            if (distance < nearestDistance)
            {
                nearestDistance = distance;
                nearest = item.Location;
            }
        }

        return nearest;
    }

    protected bool StopBatch { get; private set; }

    protected string StopReason { get; private set; }

    /// <summary>
    /// A stopped batch must end the process. The program restarts a bot whose run returns unless it
    /// runs once, and a stopped bot returns at once, so without this it spun on the stop message ten
    /// times a second with the clients still logged on.
    /// </summary>
    public bool RunsOnce => StopBatch;

    protected void RequestStop(string reason)
    {
        if (!StopBatch)
        {
            StopBatch = true;
            StopReason = reason;
            Log.Fatal("Stop requested: {Reason}", reason);
            TraceEvents.Decision((string)null, null, "stop requested", ("source", reason));
        }

        NextGame.TrySetResult(true);
    }

    /// <param name="stop">Ends the pickups between items: a bot whose game is over has no use for the rest.</param>
    protected async Task PickupItemsAndPotions(Client client, AccountConfig account, double distance, Point anchor = null, Func<bool> stop = null)
    {
        await PickupItemsFromPickupList(client, distance, anchor, stop);
        if (stop?.Invoke() == true)
        {
            return;
        }

        await PickupNearbyPotionsIfNeeded(client, account, distance);
    }

    /// <summary>
    /// Whether an item lies where the run is farmed, so one left behind counts as missed. Items
    /// seen on the way there stay known for the whole game.
    /// </summary>
    protected virtual bool IsRunArea(Item item) => true;

    /// <summary>The pickit items still lying on the ground, potions not included.</summary>
    protected List<Item> PickitItemsLeft()
    {
        return _pickitItemsOnGround.Snapshot().Where(i => !_pickedUp.ContainsKey(i.Id)).ToList();
    }

    protected async Task<bool> IsNextGame()
    {
        return NextGame.Task == await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(0.05)), NextGame.Task);
    }

    protected virtual void PostInitializeClient(Client client, AccountConfig accountCharacter)
    {

    }

    protected virtual void ResetForNextRun()
    {

    }

    protected abstract Task<bool> PrepareForRun(Client client, AccountConfig account);

    protected abstract Task<bool> PerformRun(Client client, AccountConfig account);

    private static async Task LeaveGameAndDisconnectWithAllClients(List<Client> clients)
    {
        foreach (var client in clients)
        {
            if (client.Game.IsInGame())
            {
                await client.Game.LeaveGame();
            }
            client.Disconnect();
        }
    }

    private async Task<bool> LeaveGameAndRejoinMCPWithRetry(Client client, AccountConfig account)
    {
        // Leave first. Reconnecting to the realm tears the whole client down, game socket included,
        // so with the chat connection closed - another login on the same account does that - the
        // character dropped out of its game without ever sending the leave.
        if (client.Game.IsInGame())
        {
            Log.Information($"Leaving game with {client.LoggedInUserName()}");
            TraceEvents.Decision(client.Game, "leave", ("reason", "next game"));
            await _muleService.RecordGear(client);
            await client.Game.LeaveGame();
        }

        if (!client.Chat.IsConnected())
        {
            if (!await RealmConnectHelpers.ConnectToRealmWithRetry(client, _config, account, 10))
            {
                return false;
            }
        }

        return await RealmConnectHelpers.RejoinRealm(client, _config, account);
    }

    private static void HandleEventMessage(Client client, EventNotifyPacket eventNotifyPacket)
    {
        if (eventNotifyPacket.PlayerRelationType == PlayerRelationType.InvitesYouToParty)
        {
            var relevantPlayer = client.Game.Players.Where(p => p.Id == eventNotifyPacket.EntityId).FirstOrDefault();
            if (relevantPlayer != null)
            {
                client.Game.AcceptInvite(relevantPlayer);
            }
        }
    }

    private void PlayerInGame(Client client, string characterName)
    {
        if (PlayersInGame.TryGetValue(characterName.ToLower(), out var oldValue))
        {
            PlayersInGame.TryUpdate(characterName.ToLower(), new ManualResetEvent(true), oldValue);
        }

        var relevantPlayer = client.Game.Players.Where(p => p.Name == characterName).FirstOrDefault();
        if (relevantPlayer != null)
        {
            client.Game.InvitePlayer(relevantPlayer);
        }
    }

    private Task HandleItemDrop(Game game, Item item)
    {
        if (!item.Ground)
        {
            return Task.CompletedTask;
        }

        PickitAudit.LogItemDrop(game, item, _multiClientConfig.PickupGoldItems);

        // An item coming back into view raises this again for something already collected or
        // already given up on, which put it straight back on the list and undid the give-up bound
        // entirely - the same breastplate was approached fifteen times, each approach from further
        // away than the last.
        if (_pickedUp.ContainsKey(item.Id) || _pickitReAdds.GetValueOrDefault(item.Id) > MaxPickupReAdds)
        {
            return Task.CompletedTask;
        }

        if (D2NG.Pickit.Pickit.ShouldPickupItem(game, item, _multiClientConfig.PickupGoldItems))
        {
            _pickitItemsOnGround.TryAdd(item.Id, item.Location, item);
            _itemFirstSeen.TryAdd(item.Id, DateTime.UtcNow);
        }

        if (item.Name == ItemName.RejuvenationPotion || item.Name == ItemName.FullRejuvenationPotion || item.Name == ItemName.SuperHealingPotion || item.Name == ItemName.SuperManaPotion)
        {
            _pickitPotionsOnGround.TryAdd(item.Id, item.Location, item);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Puts an item back without counting the attempt, for when the reason it was not picked up has
    /// nothing to do with the item.
    /// </summary>
    private void ReturnItemToPickitList(Client client, Item item)
    {
        if (!D2NG.Pickit.Pickit.ShouldPickupItem(client.Game, item, _multiClientConfig.PickupGoldItems) || _pickedUp.ContainsKey(item.Id))
        {
            return;
        }

        _pickitItemsOnGround.TryAdd(item.Id, item.Location, item);
    }

    private void PutItemOnPickitList(Client client, Item item)
    {
        if (!D2NG.Pickit.Pickit.ShouldPickupItem(client.Game, item, _multiClientConfig.PickupGoldItems))
        {
            return;
        }

        // Out of view is not the same as taken. An item this client can no longer see is missing
        // from Game.Items altogether, and requiring it to be found there dropped it from the list
        // for the rest of the game - which is how a rare on the far side of the level is walked
        // away from and never collected. Only an item we can still see, and can see is no longer on
        // the ground, has actually gone.
        if (_pickedUp.ContainsKey(item.Id))
        {
            return;
        }

        if (client.Game.Items.TryGetValue(item.Id, out var known) && !known.Ground)
        {
            return;
        }

        // Standing on the spot and unable to see it means it is gone, not merely out of sight - at
        // zero distance this client would see it if it were there. Treating those two the same is
        // what had three characters in turn walk to the same vanished breastplate, and every one of
        // them counted as a fresh failure for the next.
        if (client.Game.Me.Location.Distance(item.Location) <= WithinReach
            && !client.Game.Items.ContainsKey(item.Id))
        {
            _pickedUp[item.Id] = true;
            Log.Debug($"{item.Name} at {item.Location} is not there any more, dropping it for every client");
            return;
        }

        // Bounded. Putting it back unconditionally turned every item that could not be taken into a
        // character standing on the spot retrying it, which costs far more than the item is worth.
        // Only failures with the character actually standing on the item say anything about the
        // item: those are the ones that are no longer really there. Failing from fifty units away
        // means the walk failed, which is about this attempt and not about the item, and counting
        // it threw away perfectly good rares nobody had reached yet.
        var distance = client.Game.Me.Location.Distance(item.Location);
        var attempts = distance <= WithinReach
            ? _pickitAttempts.AddOrUpdate(item.Id, 1, (_, count) => count + 1)
            : _pickitAttempts.GetValueOrDefault(item.Id);

        // A separate, looser bound so an item nobody can ever reach still stops being retried.
        var reAdds = _pickitReAdds.AddOrUpdate(item.Id, 1, (_, count) => count + 1);

        if (attempts > MaxPickupAttempts || reAdds > MaxPickupReAdds)
        {
            // Said out loud: an item the bot walks away from is the one thing here worth money, and
            // without this the only evidence is a rare still lying on the floor at the end.
            Log.Warning("Client {ClientName} gave up on {Item} at {Location} after {Tries} tries and {ReAdds} approaches, {FreeCells} free cells, {Distance:F0} away",
                client.Game.Me.Name, item.Name, item.Location, attempts, reAdds,
                client.Game.Inventory.FreeCellCount(), distance);
            Interlocked.Increment(ref _givenUpThisGame);
            return;
        }

        _pickitItemsOnGround.TryAdd(item.Id, item.Location, item);
    }
    private void PutRejuvenationOnPickitList(Client client, Item item, Item target)
    {
        if (!item.IsPotion || !item.Ground || IsTaken(client, item) || IsTaken(client, target))
        {
            return;
        }

        // Bounded like any other pickup. A potion is only counted as collected once it reaches the
        // belt, so one that lands anywhere else never satisfies the shortfall that sent the
        // character after it: it walked back for the same potion every few seconds and held the
        // whole party each time it did.
        if (_pickitAttempts.AddOrUpdate(item.Id, 1, (_, count) => count + 1) > MaxPickupAttempts)
        {
            Log.Debug($"Client {client.Game.Me.Name} gave up on {item.Name} after {MaxPickupAttempts} tries");
            return;
        }

        _pickitItemsOnGround.TryAdd(item.Id, item.Location, item);
    }

    /// <summary>
    /// Whether this item is known to be off the ground. The list keeps the object it was given, whose
    /// Ground stays true, so a pickup confirmed a moment after its timeout went back on the list.
    /// </summary>
    private bool IsTaken(Client client, Item item)
        => _pickedUp.ContainsKey(item.Id)
            || client.Game.Belt.FindItemById(item.Id) != null
            || client.Game.Inventory.FindItemById(item.Id) != null
            || (client.Game.Items.TryGetValue(item.Id, out var known) && !known.Ground);

    /// <summary>
    /// The items on the list within <paramref name="distance"/>, left on it. GetPickitList takes what
    /// it returns off the list, so choosing a target with it lost the one not chosen: a sweep over a
    /// rich seal dropped a rare breastplate that way and never went back for it.
    /// </summary>
    protected List<Item> PeekPickitList(Client client, double distance, Point anchor)
    {
        return _pickitItemsOnGround.Within(anchor ?? client.Game.Me.Location, distance)
            .Where(i => !_pickedUp.ContainsKey(i.Id) && !IsReservedForAnotherClient(client, i))
            .ToList();
    }

    /// <summary>
    /// Items on the list within <paramref name="distance"/> that are still held for a nearer client
    /// in their first seconds on the ground.
    /// </summary>
    protected List<Item> PeekClaimedByOthers(Client client, double distance, Point anchor)
    {
        return _pickitItemsOnGround.Within(anchor ?? client.Game.Me.Location, distance)
            .Where(i => !_pickedUp.ContainsKey(i.Id) && IsReservedForAnotherClient(client, i))
            .ToList();
    }

    protected List<Item> GetPickitList(Client client, double distance, Point anchor)
    {
        var resultPickitList = new List<Item>();
        var listItems = _pickitItemsOnGround.Within(anchor ?? client.Game.Me.Location, distance);
        foreach (var tryItem in listItems)
        {
            if (IsReservedForAnotherClient(client, tryItem))
            {
                continue;
            }

            if (_pickitItemsOnGround.TryRemove(tryItem.Id, out var item))
            {
                if (_pickedUp.ContainsKey(item.Id))
                {
                    continue;
                }

                resultPickitList.Add(item);
                if (resultPickitList.Count == 2)
                {
                    break;
                }
            }
        }

        return resultPickitList;
    }

    /// <summary>
    /// Whether another client in the same area stands closer to <paramref name="location"/> and
    /// should be the one to walk over for it. Potions are deliberately not shared this way: those
    /// go to whoever is short of them.
    /// </summary>
    private bool IsReservedForAnotherClient(Client client, Item item)
    {
        if (_itemFirstSeen.TryGetValue(item.Id, out var seen) && DateTime.UtcNow - seen > ItemClaimGrace)
        {
            return false;
        }

        return IsNearerToAnotherClient(client, item.Location);
    }

    private bool IsNearerToAnotherClient(Client client, Point location)
    {
        var myDistance = client.Game.Me.Location.Distance(location);
        foreach (var other in _clients)
        {
            if (other == client || !other.Game.IsInGame() || other.Game.Me == null || other.Game.Area != client.Game.Area)
            {
                continue;
            }

            if (other.Game.Me.Location.Distance(location) + ItemClaimMargin < myDistance)
            {
                return true;
            }
        }

        return false;
    }

    private List<Item> GetPotionPickupList(Client client, double distance, int nofRevPotions, int nofHealthPotions, int nofManaPotions)
    {
        var resultPickitList = new List<Item>();

        // Full rejuvenations first, and taken whether or not the rejuvenation count is already met:
        // a full one is worth more than the lesser one it displaces, which is worth more again than
        // any plain potion. Room is made for it below rather than the pickup being skipped.
        var rejuvenationRange = Math.Max(distance, RejuvenationPickupRadius);
        // Capped by what is carried: taken unconditionally, full rejuvenations filled the paladin's
        // and the barbarian's inventories to the last cell, which left no room for the healing
        // potion spares and had them running dry mid-fight.
        var carriedRejuvenations = client.Game.Inventory.Items.Count(i => i.Classification == ClassificationType.RejuvenationPotion);
        var fullRejuvenations = TakePotionsByName(client, rejuvenationRange, Math.Clamp(RejuvenationsToKeep - carriedRejuvenations, 0, FullRejuvenationsWanted), ItemName.FullRejuvenationPotion);
        resultPickitList.AddRange(fullRejuvenations);

        // Further than the rest. A rejuvenation refills life and mana at once and is the only thing
        // that saves a character already in trouble, so it is worth a walk that a healing potion is
        // not - and the party fights on top of them without ever looking this far for one.
        resultPickitList.AddRange(TakePotionsOfType(client, rejuvenationRange, Math.Max(nofRevPotions - fullRejuvenations.Count, 0), ClassificationType.RejuvenationPotion));
        resultPickitList.AddRange(TakePotionsOfType(client, distance, nofHealthPotions, ClassificationType.HealthPotion));
        resultPickitList.AddRange(TakePotionsOfType(client, distance, nofManaPotions, ClassificationType.ManaPotion));
        return resultPickitList;
    }

    /// <summary>
    /// The same as <see cref="TakePotionsOfType"/> but by name, so the full rejuvenation can be
    /// preferred over the lesser one - both share a classification.
    /// </summary>
    private List<Item> TakePotionsByName(Client client, double distance, int nofPotions, ItemName name)
    {
        var resultPickitList = new List<Item>();
        foreach (var tryItem in _pickitPotionsOnGround.Within(client.Game.Me.Location, distance).Where(i => i.Name == name))
        {
            if (resultPickitList.Count >= nofPotions)
            {
                break;
            }

            if (_pickitPotionsOnGround.TryRemove(tryItem.Id, out var item))
            {
                resultPickitList.Add(item);
            }
        }

        return resultPickitList;
    }

    private List<Item> TakePotionsOfType(Client client, double distance, int nofPotions, ClassificationType classificationType)
    {
        var resultPickitList = new List<Item>();
        var potionsToTryPick = _pickitPotionsOnGround.Within(client.Game.Me.Location, distance)
            .Where(i => i.Classification == classificationType);
        foreach (var tryItem in potionsToTryPick)
        {
            if (resultPickitList.Count >= nofPotions)
            {
                break;
            }

            if (_pickitPotionsOnGround.TryRemove(tryItem.Id, out var item))
            {
                resultPickitList.Add(item);
            }
        }
        return resultPickitList;
    }

    /// <returns>False when no path was found and the character did not move; true otherwise.</returns>
    protected async Task<bool> MoveToLocation(Client client, Point location, CancellationToken? token = null, bool warnNoPath = true)
    {
        var movementMode = MovementHelpers.PreferredMovement(client.Game);
        var distance = client.Game.Me.Location.Distance(location);
        if (distance > 15)
        {
            var path = await _pathingService.GetPathToLocation(client.Game, location, movementMode);
            if (token.HasValue && token.Value.IsCancellationRequested)
            {
                return true;
            }

            // An empty path leaves the character exactly where it was, and the caller then does
            // whatever it wanted to do there from wherever it still is - which reads in the log as
            // a pickup failing from a hundred units away for no stated reason.
            if (path.Count == 0)
            {
                if (warnNoPath)
                {
                    Log.Warning("Client {ClientName} found no {MovementMode} path from {From} to {To}, {Distance:F0} away",
                        client.Game.Me.Name, movementMode, client.Game.Me.Location, location, distance);
                }

                return false;
            }

            await MovementHelpers.TakePathOfLocations(client.Game, path.ToList(), movementMode, token);
            var remaining = client.Game.Me.Location.Distance(location);
            var cancelled = token.HasValue && token.Value.IsCancellationRequested;
            if (!cancelled && remaining > 15 && remaining > distance - 5)
            {
                Log.Warning("Client {ClientName} did not get anywhere {MovementMode} towards {To}, still {Remaining:F0} away over {Steps} steps",
                    client.Game.Me.Name, movementMode, location, remaining, path.Count);
            }
        }
        else
        {
            if (movementMode == MovementMode.Teleport)
            {
                await client.Game.TeleportToLocationAsync(location);
            }
            else
            {
                await client.Game.MoveToAsync(location);
            }
        }

        return true;
    }

    protected Task PickupPotionsOnly(Client client, AccountConfig account, double distance)
    {
        return PickupNearbyPotionsIfNeeded(client, account, distance);
    }

    private async Task PickupNearbyPotionsIfNeeded(Client client, AccountConfig account, double distance)
    {
        var totalRejuvanationPotions = client.Game.Inventory.Items.Count(i => i.Name == ItemName.RejuvenationPotion || i.Name == ItemName.FullRejuvenationPotion);

        // Whatever the belt can still take, less what already waits in the inventory to refill it.
        // Measured against healing potions alone, a health column shared with rejuvenations looked
        // short every time, and the sorceresses carried seventeen spare potions to every town visit.
        var healthRoom = InventoryHelpers.BeltRoom(client.Game, account, PotionKind.Healing);
        var manaRoom = InventoryHelpers.BeltRoom(client.Game, account, PotionKind.Mana);
        var missingHealthPotions = Math.Max(0, healthRoom - client.Game.Inventory.Items.Count(i => i.Classification == ClassificationType.HealthPotion));
        var missingManaPotions = Math.Max(0, manaRoom - client.Game.Inventory.Items.Count(i => i.Classification == ClassificationType.ManaPotion));
        var missingRevPotions = Math.Max(6 - client.Game.Inventory.Items.Count(i => i.Classification == ClassificationType.RejuvenationPotion), 0);
        //Log.Information($"Client {client.Game.Me.Name} missing {missingHealthPotions} healthpotions and missing {missingManaPotions} mana");
        var pickitList = GetPotionPickupList(client, distance, missingRevPotions, missingHealthPotions, missingManaPotions);
        foreach (var item in pickitList)
        {
            if(await IsNextGame() && item.Classification != ClassificationType.RejuvenationPotion)
            {
                continue;
            }

            if (client.Game.Me.HasSkill(Skill.Vigor))
            {
                client.Game.ChangeSkill(Skill.Vigor, Hand.Right);
            }
            // A full rejuvenation outranks anything it would have to displace, so if there is
            // nowhere to put it, drink a plain potion to make the room rather than walk past it.
            // Drinking one that is already needed costs nothing; the character was going to drink
            // it anyway, and a full rejuvenation in hand is worth more than a healing potion in
            // reserve.
            if (item.Name == ItemName.FullRejuvenationPotion && client.Game.Inventory.FindFreeSpace(item) == null)
            {
                var lesser = client.Game.Inventory.Items.FirstOrDefault(i =>
                    i.Classification == ClassificationType.HealthPotion
                    || i.Classification == ClassificationType.ManaPotion);
                if (lesser != null)
                {
                    Log.Information($"Client {client.Game.Me.Name} drinking {lesser.Name} to make room for {item.Name}");
                    client.Game.UsePotion(lesser);
                    await Task.Delay(150);
                }
            }

            // A potion the belt cannot take needs a cell; walking to one there is no room for is
            // waiting time and nothing else.
            var beltHasRoom = item.Classification == ClassificationType.HealthPotion
                ? InventoryHelpers.BeltRoom(client.Game, account, PotionKind.Healing) > 0
                : item.Classification == ClassificationType.ManaPotion && InventoryHelpers.BeltRoom(client.Game, account, PotionKind.Mana) > 0;
            if (!beltHasRoom && client.Game.Inventory.FindFreeSpace(item) == null)
            {
                ReturnItemToPickitList(client, item);
                continue;
            }

            Log.Information($"Client {client.Game.Me.Name} picking up {item.Name}");
            await MoveToLocation(client, item.Location);
            if (item.Ground)
            {
                var target = LiveGroundItem(client, item);
                if (!await GeneralHelpers.TryWithTimeout(async (retryCount) =>
                {
                    await client.Game.MoveToAsync(target.Location);
                    client.Game.PickupItem(target);
                    return await GeneralHelpers.TryWithTimeout(async (retryCount) =>
                    {
                        await Task.Delay(50);
                        // Either container counts. Only the belt did, but a potion goes to the
                        // inventory whenever the belt has no room for it - and rejuvenations are
                        // counted in the inventory in the first place. So a potion that was picked
                        // up perfectly well reported failure, went back on the list, and was walked
                        // back for again: full rejuvenations were never collected at all, and the
                        // amazon fetched the same mana potion every few seconds all game.
                        return client.Game.Belt.FindItemById(target.Id) != null
                            || client.Game.Inventory.FindItemById(target.Id) != null;
                    }, TimeSpan.FromSeconds(0.2));
                }, TimeSpan.FromSeconds(3)))
                {
                    PutRejuvenationOnPickitList(client, item, target);
                }
                else
                {
                    // Taken: off the item list too. A rejuvenation the nip also matches sits on both
                    // lists, and the item pickup walked back to one already in the belt.
                    _pickedUp[item.Id] = true;
                    _pickedUp[target.Id] = true;
                    _pickitItemsOnGround.TryRemove(item.Id, out _);
                    _pickitItemsOnGround.TryRemove(target.Id, out _);
                }
            }
        }
    }

    /// <summary>
    /// An item that left this client's sight and came back is a new entity with a new id, while the list
    /// still holds the old one. Picking up a stale id does nothing at all, which is what a character
    /// standing on an item and failing to take it four times over with sixty free cells looks like.
    /// </summary>
    private static Item LiveGroundItem(Client client, Item item)
    {
        var live = client.Game.Items.Values.FirstOrDefault(i => i.Ground
            && i.Name == item.Name
            && i.Id != item.Id
            && i.Location.Distance(item.Location) <= 2);
        if (live == null)
        {
            return item;
        }

        Log.Debug("Client {ClientName} found {Item} at {Location} under a new id {NewId}, the list had {OldId}",
            client.Game.Me.Name, item.Name, item.Location, live.Id, item.Id);
        return live;
    }

    private const int DefaultPickupRounds = 3;

    /// <summary>
    /// Rounds of up to two items one pickup takes before the client moves on. Rounds past the
    /// default only continue while the previous one picked something up.
    /// </summary>
    protected virtual int MaxPickupRounds => DefaultPickupRounds;

    private async Task PickupItemsFromPickupList(Client client, double distance, Point anchor = null, Func<bool> stop = null)
    {
        var picks = 0;
        var pickedBefore = 0;
        var startLocation = client.Game.Me.Location;
        var pickitList = new List<Item>();
        var pickedHere = new List<Item>();
        do
        {
            picks++;
            pickedBefore = pickedHere.Count;
            pickitList = GetPickitList(client, distance, anchor);
            foreach (var item in pickitList)
            {
                if (stop?.Invoke() == true)
                {
                    return;
                }

                // The same item can come off the list twice in one take, under its old id and the
                // one it got coming back into sight; the second went for an item already in the
                // inventory and waited three seconds for it.
                if (_pickedUp.ContainsKey(item.Id)
                    || pickedHere.Any(p => p.Name == item.Name && p.Location.Distance(item.Location) <= 2))
                {
                    continue;
                }

                if (client.Game.Me.HasSkill(Skill.Vigor))
                {
                    client.Game.ChangeSkill(Skill.Vigor, Hand.Right);
                }
                if (item.Ground)
                {
                    // Before walking, not after. A character with a full inventory used to cross the
                    // level to every item it had no room for, fail, put it straight back on the list
                    // and set off again: one full inventory produced 14,000 attempts in eight
                    // minutes and dragged the party along for all of them. Space can still turn up
                    // when potions are drunk or items go to the cube, so the item stays on the list.
                    if (client.Game.Inventory.FindFreeSpace(item) == null)
                    {
                        // Untouched. Having no room says nothing about the item - it is about this
                        // character - and counting it retired perfectly good loot for everyone once
                        // one full character had skipped it a dozen times, while five other clients
                        // with seventy free cells never got the chance.
                        ReturnItemToPickitList(client, item);
                        continue;
                    }

                    Log.Information($"Client {client.Game.Me.Name} picking up {item.Amount} {item.Name}");
                    await MoveToLocation(client, item.Location);

                    var target = LiveGroundItem(client, item);

                    if (await GeneralHelpers.TryWithTimeout(async (retryCount) =>
                    {
                        await client.Game.MoveToAsync(target.Location);
                        client.Game.PickupItem(target);
                        return await GeneralHelpers.TryWithTimeout(async (retryCount) =>
                        {
                            await Task.Delay(50);
                            if (!target.IsGold && client.Game.Inventory.FindItemById(target.Id) == null)
                            {
                                return false;
                            }

                            return true;
                        }, TimeSpan.FromSeconds(0.2));
                    }, TimeSpan.FromSeconds(3)))
                    {
                        // The clients share one list, so one of them taking an item is the only
                        // reliable way any of the others can tell "already collected" apart from
                        // "out of my sight" - from a client that cannot see the tile, both look
                        // exactly like an item missing from Game.Items.
                        _pickedUp[item.Id] = true;
                        _pickedUp[target.Id] = true;
                        // The other id's entry goes too: left on the list, the sweep walked back to
                        // every item it had just taken and waited three seconds for nothing.
                        _pickitItemsOnGround.TryRemove(target.Id, out _);
                        pickedHere.Add(target);
                        Log.Information("Client {ClientName} picked up {Amount} {Item}", client.Game.Me.Name, target.Amount, target.Name);
                        Interlocked.Increment(ref _picksThisGame);
                        InventoryHelpers.MoveInventoryItemsToCube(client.Game);
                    }
                    else
                    {
                        PutItemOnPickitList(client, item);
                    }
                }
            }
        }
        while (pickitList.Count != 0
            && picks < MaxPickupRounds
            && (picks < DefaultPickupRounds || pickedHere.Count > pickedBefore)
            && client.Game.Me.Location.Distance(startLocation) < distance);
    }
}

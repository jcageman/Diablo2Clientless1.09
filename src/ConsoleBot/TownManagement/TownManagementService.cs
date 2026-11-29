using System.Diagnostics;
using ConsoleBot.Clients.ExternalMessagingClient;
using ConsoleBot.Enums;
using ConsoleBot.Helpers;
using System.Collections.Concurrent;
using D2NG.Core;
using D2NG.Core.D2GS;
using D2NG.Core.D2GS.Act;
using D2NG.Core.D2GS.Enums;
using D2NG.Core.D2GS.Items;
using D2NG.Core.D2GS.Objects;
using D2NG.Core.D2GS.Players;
using D2NG.Core.Tracing;
using D2NG.Navigation.Extensions;
using D2NG.Navigation.Services.Pathing;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace ConsoleBot.TownManagement;

public class TownManagementService : ITownManagementService
{
    private readonly IPathingService _pathingService;
    private readonly IExternalMessagingClient _externalMessagingClient;
    private readonly ILogger<TownManagementService> _logger;
    private static int isAnyClientGambling;

    /// <summary>
    /// The keep-items each character was carrying when it last asked for a mule, so a request that
    /// changed nothing is not repeated every game.
    /// </summary>
    private readonly ConcurrentDictionary<string, HashSet<uint>> _unmulableItems = new();

    public TownManagementService(IPathingService pathingService, IExternalMessagingClient externalMessagingClient, ILogger<TownManagementService> logger)
    {
        _pathingService = pathingService;
        _externalMessagingClient = externalMessagingClient;
        _logger = logger;
    }

    public async Task<bool> TakeWaypoint(Client client, Waypoint waypoint)
    {
        var movementMode = GetMovementMode(client.Game);
        var pathToTownWayPoint = await _pathingService.ToTownWayPoint(client.Game, movementMode);
        if (!await MovementHelpers.TakePathOfLocations(client.Game, pathToTownWayPoint, movementMode))
        {
            _logger.LogDebug("Client {ClientName} {MovementMode} to {Act} waypoint failed", client.Game.Me.Name, movementMode, client.Game.Act);
            return false;
        }

        WorldObject townWaypoint = null;
        GeneralHelpers.TryWithTimeout((retryCount) =>
        {
            townWaypoint = client.Game.GetEntityByCode(client.Game.Act.MapTownWayPointCode()).Single();
            return townWaypoint != null;
        }, TimeSpan.FromSeconds(2));

        if (townWaypoint == null)
        {
            _logger.LogDebug("Client {ClientName} No waypoint found", client.Game.Me.Name);
            return false;
        }

        if (!await GeneralHelpers.TryWithTimeout(async _ =>
        {
            if (client.Game.Me.HasSkill(Skill.Teleport))
            {
                await client.Game.TeleportToLocationAsync(townWaypoint.Location);
            }
            else
            {
                await client.Game.MoveToAsync(townWaypoint);
            }

            if (!client.Game.TakeWaypoint(townWaypoint, waypoint))
            {
                return false;
            }
            return GeneralHelpers.TryWithTimeout((retryCount) => {
                if(retryCount % 5 == 0 && client.Game.Area != waypoint.ToArea())
                {
                    client.Game.RequestUpdate(client.Game.Me.Id);
                }
                return client.Game.Area == waypoint.ToArea();
            }
            , TimeSpan.FromSeconds(2));
        }, TimeSpan.FromSeconds(5)))
        {
            return false;
        }

        if (!await GeneralHelpers.TryWithTimeout(async (retryCount) =>
        {
            client.Game.RequestUpdate(client.Game.Me.Id);
            var isValidPoint = await _pathingService.IsNavigatablePointInArea(client.Game.MapId, Difficulty.Normal, waypoint.ToArea(), client.Game.Me.Location);
            return isValidPoint;
        }, TimeSpan.FromSeconds(3.5)))
        {
            _logger.LogError("Client {ClientName} Checking whether moved to area failed", client.Game.Me.Name);
            return false;
        }

        return true;
    }

    public async Task<bool> TakeTownPortalToArea(Client client, Player player, Area area)
    {
        var movementMode = GetMovementMode(client.Game);
        WorldObject portal = null;
        // Only after a click that did not take: in town the character's position is already known,
        // and the blocking update request cost every trip half a second before it started.
        var clicked = false;
        // Set when the server's answer about the position is already in for this try, so it is not asked again.
        var positionKnown = false;
        var walkedOntoPortal = false;
        var ignoredClicks = 0;
        // Where a trip's time goes before the click: followers reached the star 5-6s after the taxi's
        // portal opened, and the click itself is only the last 0.1s of it.
        var tripClock = Stopwatch.StartNew();
        double? startDistance = null;
        if (!await GeneralHelpers.TryWithTimeout(async (retryCount) =>
        {
            if (clicked && !positionKnown)
            {
                if (walkedOntoPortal)
                {
                    // The walk is what the server refused before: the click goes from where it says.
                    await client.Game.RequestUpdateAndWaitAsync(client.Game.Me.Id, UpdateAnswerTimeout);
                }
                else
                {
                    client.Game.RequestUpdate(client.Game.Me.Id);
                    await Task.Delay(100);
                }
            }

            positionKnown = false;
            walkedOntoPortal = false;
            if (await _pathingService.IsNavigatablePointInArea(client.Game.MapId, Difficulty.Normal, area, client.Game.Me.Location))
            {
                return true;
            }

            // Newest first. A character only ever owns one town portal, so casting another replaces
            // it, and the entity for the old one can linger in this client's world at the same
            // spot. Interacting with that does nothing at all, which reads in the log as standing
            // on an open portal failing to use it over and over.
            portal = client.Game.GetEntityByCode(EntityCode.TownPortal)
                .Where(t => t.TownPortalArea == area && t.TownPortalOwnerId == player.Id)
                .OrderByDescending(t => t.Id)
                .FirstOrDefault();
            if (portal == null)
            {
                return false;
            }

            var distance = client.Game.Me.Location.Distance(portal.Location);
            startDistance ??= distance;
            if (distance > 15)
            {
                var pathToPortal = await _pathingService.GetPathToLocation(client.Game.MapId, Difficulty.Normal, await ResolveCurrentArea(client), client.Game.Me.Location, portal.Location, movementMode);
                if (!await MovementHelpers.TakePathOfLocations(client.Game, pathToPortal, movementMode))
                {
                    _logger.LogWarning("Client {ClientName} {MovementMode} from {Location} to portal at {PortalLocation} failed", client.Game.Me.Name, movementMode, client.Game.Me.Location, portal.Location);
                }
                return false;
            }

            if (distance > 5)
            {
                await client.Game.MoveToAsync(portal);
                walkedOntoPortal = true;
                return false;
            }

            // An item left on the cursor makes the server ignore interactions.
            // Forced: standing on the portal and being refused is proof enough that whatever the
            // cursor is holding is real, whatever the item's own container field claims.
            client.Game.CleanupCursorItem(force: retryCount > 0);
            if (!clicked)
            {
                _logger.LogInformation("Client {ClientName} clicked the portal to {Area} {Seconds:F2}s into the trip, {Distance:F0} from it at the start",
                    client.Game.Me.Name, area, tripClock.Elapsed.TotalSeconds, startDistance ?? -1);
            }

            client.Game.InteractWithEntity(portal);
            clicked = true;
            // The server's own position packet puts the character on the far side 0.03-0.07s after
            // the click; asking for an update first noticed it only after 0.65s, every trip, and the
            // followers stood at the seal for it. The update request stays as the fallback.
            var clickClock = Stopwatch.StartNew();
            bool arrived;
            if (ignoredClicks < QuickReclicks)
            {
                // Every click the server took landed within 0.55s, 120 of them in one batch. The 5 it ignored went out
                // after a step onto the portal the server never made: it kept the character where it stood, 6 from
                // the portal, while two or three party members ran onto the same cell. Nothing came back, and the
                // re-click 5.6-7.2s later took. The answer to the request below says where to click from.
                arrived = await GeneralHelpers.TryWithTimeout(async _ =>
                {
                    await Task.Delay(20);
                    return await _pathingService.IsNavigatablePointInArea(client.Game.MapId, Difficulty.Normal, area, client.Game.Me.Location);
                }, IgnoredClickWait);
                if (!arrived)
                {
                    positionKnown = await client.Game.RequestUpdateAndWaitAsync(client.Game.Me.Id, UpdateAnswerTimeout);
                    arrived = await _pathingService.IsNavigatablePointInArea(client.Game.MapId, Difficulty.Normal, area, client.Game.Me.Location);
                }
            }
            else
            {
                arrived = await GeneralHelpers.TryWithTimeout(async _ =>
                {
                    await Task.Delay(20);
                    return await _pathingService.IsNavigatablePointInArea(client.Game.MapId, Difficulty.Normal, area, client.Game.Me.Location);
                }, TimeSpan.FromSeconds(1.5))
                    || await GeneralHelpers.TryWithTimeout(async _ =>
                    {
                        await Task.Delay(250);
                        client.Game.RequestUpdate(client.Game.Me.Id);
                        return await _pathingService.IsNavigatablePointInArea(client.Game.MapId, Difficulty.Normal, area, client.Game.Me.Location);
                    }, TimeSpan.FromSeconds(3));
            }

            if (arrived)
            {
                _logger.LogInformation("Client {ClientName} through the portal to {Area}: noticed after {Noticed:F2}s",
                    client.Game.Me.Name, area, clickClock.Elapsed.TotalSeconds);
            }
            else
            {
                ignoredClicks++;
                _logger.LogInformation("Client {ClientName} click {Count} on the portal to {Area} went unanswered for {Seconds:F2}s, at {Location}, {Distance:F1} from it",
                    client.Game.Me.Name, ignoredClicks, area, clickClock.Elapsed.TotalSeconds, client.Game.Me.Location, client.Game.Me.Location.Distance(portal.Location));
            }

            return arrived;
        }, TimeSpan.FromSeconds(20)))
        {
            if (portal == null)
            {
                _logger.LogWarning("Client {ClientName} never saw a portal of {Owner} to {Area}, standing at {Location} in {GameArea}", client.Game.Me.Name, player.Name, area, client.Game.Me.Location, client.Game.Area);
            }
            else
            {
                // How many portals this client can see for that owner, and whether anything was
                // stuck on the cursor, are the two things that tell stale entity apart from
                // blocked interaction. Neither was recorded the first two times this happened.
                var candidates = client.Game.GetEntityByCode(EntityCode.TownPortal)
                    .Where(t => t.TownPortalArea == area && t.TownPortalOwnerId == player.Id)
                    .Select(t => t.Id.ToString())
                    .ToList();
                _logger.LogWarning("Client {ClientName} did not get through the portal of {Owner} to {Area}, standing at {Location} in {GameArea}, portal {PortalId} at {PortalLocation}, distance {Distance:F1}, candidates {Candidates}, cursor {Cursor}",
                    client.Game.Me.Name, player.Name, area, client.Game.Me.Location, client.Game.Area,
                    portal.Id, portal.Location, client.Game.Me.Location.Distance(portal.Location),
                    string.Join("/", candidates), client.Game.CursorItem?.Name.ToString() ?? "empty");
            }
            return false;
        }

        if (!await GeneralHelpers.TryWithTimeout(async (retryCount) =>
        {
            if (retryCount > 0 && retryCount % 5 == 0)
            {
                client.Game.RequestUpdate(client.Game.Me.Id);
            }
            else
            {
                await Task.Delay(300);
            }

            return await _pathingService.IsNavigatablePointInArea(client.Game.MapId, Difficulty.Normal, area, client.Game.Me.Location);
        }, TimeSpan.FromSeconds(10)))
        {
            _logger.LogWarning("Client {ClientName} reached {Area} but did not settle there, standing at {Location} in {GameArea}", client.Game.Me.Name, area, client.Game.Me.Location, client.Game.Area);
            return false;
        }

        return true;
    }

    /// <summary>How long a portal click goes unanswered before it counts as ignored and is made again.</summary>
    private static readonly TimeSpan IgnoredClickWait = TimeSpan.FromSeconds(0.5);

    /// <summary>
    /// Ignored clicks made again at <see cref="IgnoredClickWait"/>; past these a trip waits 4.5s per click as it always
    /// has, so a portal that never takes is not clicked twice a second for the whole trip.
    /// </summary>
    private const int QuickReclicks = 3;

    /// <summary>The longest wait for the server's answer to a position request, the fixed sleep the old request took.</summary>
    private static readonly TimeSpan UpdateAnswerTimeout = TimeSpan.FromMilliseconds(400);

    // Game.Area lags every transition, so trust it only when the position agrees with it; otherwise the character is in its town.
    private async Task<Area> ResolveCurrentArea(Client client)
    {
        var area = client.Game.Area;
        if (area != Area.None && await _pathingService.IsNavigatablePointInArea(client.Game.MapId, Difficulty.Normal, area, client.Game.Me.Location))
        {
            return area;
        }

        return WayPointHelpers.MapTownArea(client.Game.Act);
    }

    public async Task<bool> CreateTownPortal(Client client)
    {
        // A town portal cannot be cast inside a town, so this is not a thing to retry for twenty
        // seconds - it is a sign the caller believes it is somewhere it is not. Failing at once
        // says so, and hands the caller the same false it would have got the slow way.
        if (client.Game.Area == WayPointHelpers.MapTownArea(client.Game.Act))
        {
            _logger.LogError("Client {ClientName} asked for a town portal while still in {Area} - it never left town",
                client.Game.Me.Name, client.Game.Area);
            return false;
        }

        if (!await GeneralHelpers.TryWithTimeout(async (_) =>
        {
            return await client.Game.CreateTownPortal();
        }, TimeSpan.FromSeconds(3.5)))
        {
            // Which of the two causes it was matters: an empty tome is a restocking problem, an
            // existing portal is a state problem, and the message alone cannot tell them apart.
            var tome = client.Game.Inventory.Items.FirstOrDefault(i => i.Name == ItemName.TomeOfTownPortal);
            var ownPortal = client.Game.GetEntityByCode(EntityCode.TownPortal).Any(t => t.TownPortalOwnerId == client.Game.Me.Id);
            _logger.LogError("Client {ClientName} failed to create town portal in {Area}, tome {Tome}, already owns a portal: {Owns}",
                client.Game.Me.Name,
                client.Game.Area,
                tome == null ? "missing" : $"{tome.Amount} scrolls",
                ownPortal);
            return false;
        }

        return true;
    }

    public async Task<bool> TakeTownPortalToTown(Client client)
    {
        if (!await CreateTownPortal(client))
        {
            return false;
        }

        var previousArea = client.Game.Area;
        var townportal = client.Game.OwnTownPortal();
        if (!await GeneralHelpers.TryWithTimeout(async (retryCount) =>
        {
            if (!client.Game.IsInGame())
            {
                return true;
            }

            if(!await client.Game.MoveToAsync(townportal))
            {
                return false;
            }

            client.Game.InteractWithEntity(townportal);
            return await GeneralHelpers.TryWithTimeout(async (retryCount) =>
            {
                await Task.Delay(50);
                if(retryCount > 0 && retryCount % 5 == 0)
                {
                    client.Game.RequestUpdate(client.Game.Me.Id);
                }
                
                return client.Game.Area != previousArea;
            }, TimeSpan.FromSeconds(0.5));
        }, TimeSpan.FromSeconds(5.0)))
        {
            _logger.LogError("Client {ClientName} Moving to town failed with area {Area}, cursor {Cursor}, {Unidentified} unidentified items, portal {Portal} away",
                client.Game.Me.Name, client.Game.Area, client.Game.CursorItem?.Name, client.Game.Inventory.Items.Count(i => !i.IsIdentified), (int)client.Game.Me.Location.Distance(townportal.Location));
            client.Game.LogRecentPackets($"{client.Game.Me.Name} could not take town portal {townportal.Id}");
            return false;
        }

        if (!client.Game.IsInGame())
        {
            return false;
        }

        if (!await GeneralHelpers.TryWithTimeout(async (retryCount) =>
        {
            if (retryCount > 0 && retryCount % 5 == 0)
            {
                client.Game.RequestUpdate(client.Game.Me.Id);
            }
            else
            {
                await Task.Delay(100);
            }

            return !await _pathingService.IsNavigatablePointInArea(client.Game.MapId, Difficulty.Normal, previousArea, client.Game.Me.Location);
        }, TimeSpan.FromSeconds(3.5)))
        {
            _logger.LogError("Client {ClientName} Checking whether in town failed", client.Game.Me.Name);
            return false;
        }

        return true;
    }

    public async Task<bool> SwitchAct(Client client, Act act)
    {
        if(client.Game.Act == act)
        {
            return true;
        }

        var switchStarted = DateTime.Now;

        if(!client.Game.IsInTown())
        {
            if(!await TakeTownPortalToTown(client))
            {
                _logger.LogWarning("Client {ClientName} taking townportal to {TownArea} failed", client.Game.Me.Name, WayPointHelpers.MapTownArea(client.Game.Act));
                return false;
            }

            var currentTownArea = WayPointHelpers.MapTownArea(client.Game.Act);
            if (!await GeneralHelpers.TryWithTimeout(async _ =>
                {
                    client.Game.RequestUpdate(client.Game.Me.Id);
                    await Task.Delay(250);
                    return client.Game.IsInTown()
                        && await _pathingService.IsNavigatablePointInArea(
                            client.Game.MapId,
                            client.Game.Difficulty,
                            currentTownArea,
                            client.Game.Me.Location);
                }, TimeSpan.FromSeconds(10)))
            {
                _logger.LogWarning("Client {ClientName} did not settle in {TownArea}", client.Game.Me.Name, currentTownArea);
                return false;
            }
        }

        var movementMode = GetMovementMode(client.Game);
        var pathToTownWayPoint = await _pathingService.ToTownWayPoint(client.Game, movementMode);
        if (!await MovementHelpers.TakePathOfLocations(client.Game, pathToTownWayPoint, movementMode))
        {
            _logger.LogDebug("Client {ClientName} moving to {Act} waypoint failed", client.Game.Me.Name, client.Game.Act);
            return false;
        }

        var targetTownArea = WayPointHelpers.MapTownArea(act);
        var townWaypoint = client.Game.GetEntityByCode(client.Game.Act.MapTownWayPointCode()).FirstOrDefault();
        if (townWaypoint == null)
        {
            _logger.LogWarning("Client {ClientName} cannot see the {Act} waypoint", client.Game.Me.Name, client.Game.Act);
            return false;
        }

        _logger.LogInformation("{Character} walked to the {Act} waypoint in {Seconds:0.0}s, taking it to {TargetTownArea}",
            client.Game.Me.Name, client.Game.Act, DateTime.Now.Subtract(switchStarted).TotalSeconds, targetTownArea);
        if (!await GeneralHelpers.TryWithTimeout(async (_) =>
        {
            if(!client.Game.TakeWaypoint(townWaypoint, act.MapTownWayPoint()))
            {
                return false;
            }

            // Game.Area lags a transition, so waiting on it spent the timeout and then took the
            // waypoint again from the place it had already arrived at. Position settles first.
            return await GeneralHelpers.TryWithTimeout(async (_) =>
            {
                client.Game.RequestUpdate(client.Game.Me.Id);
                await Task.Delay(50);
                return client.Game.Area == targetTownArea
                    || await _pathingService.IsNavigatablePointInArea(
                        client.Game.MapId, client.Game.Difficulty, targetTownArea, client.Game.Me.Location);
            }, TimeSpan.FromSeconds(2));
        }, TimeSpan.FromSeconds(5)))
        {
            _logger.LogDebug("Client {ClientName} moving to {Act} failed", client.Game.Me.Name, act);
            return false;
        }

        _logger.LogInformation("{Character} arrived in {TargetTownArea}, act switch took {Seconds:0.0}s",
            client.Game.Me.Name, targetTownArea, DateTime.Now.Subtract(switchStarted).TotalSeconds);
        return true;
    }

    public async Task<TownTaskResult> PerformTownTasks(Client client, TownManagementOptions options)
    {
        var result = new TownTaskResult { ShouldMule = false, Succes = false };
        var game = client.Game;
        var movementMode = GetMovementMode(game);
        game.CleanupCursorItem();
        InventoryHelpers.CleanupPotionsInBelt(game, options.AccountConfig);

        if(client.Game.Me.Class == CharacterClass.Paladin && client.Game.Me.HasSkill(Skill.Vigor))
        {
            client.Game.ChangeSkill(Skill.Vigor, Hand.Right);
        }

        if (!await GeneralHelpers.PickupCorpseIfExists(client, _pathingService))
        {
            _logger.LogError("{ClientName} failed to pickup corpse", client.Game.Me.Name);
            return result;
        }

        if (client.Game.Act != options.Act)
        {
            if(!await SwitchAct(client, options.Act))
            {
                return result;
            }
        }

        var townArea = WayPointHelpers.MapTownArea(game.Act);

        await ReadScrollsOfResistance(game);

        if (options.Runs(TownStep.Identify) && !await IdentifyItems(game, movementMode, options))
        {
            return result;
        }

        // Everything is identified and nothing has been sold yet, so this is where the keep rules
        // decide what the run actually walks away with.
        PickitAudit.LogKeepDecisions(game, "post-identify");

        if (!await RefreshAndSellItems(game, movementMode, options))
        {
            return result;
        }

        if (!await RepairItems(game, movementMode))
        {
            return result;
        }

        if (options.AccountConfig.ResurrectMerc && options.Runs(TownStep.ResurrectMerc) && !await ResurrectMerc(game, movementMode))
        {
            return result;
        }

        if (options.Runs(TownStep.Stash) && InventoryHelpers.ShouldStashItems(client.Game))
        {
            var pathStash = await _pathingService.GetPathToObject(game.MapId, Difficulty.Normal, townArea, game.Me.Location, EntityCode.Stash, movementMode);
            if (!await MovementHelpers.TakePathOfLocations(game, pathStash, movementMode))
            {
                _logger.LogWarning("Client {ClientName} {MovementMode} failed at location {Location}", client.Game.Me.Name, movementMode, game.Me.Location);
            }

            var stashItemsResult = InventoryHelpers.StashItemsToKeep(game, _externalMessagingClient);
            if (stashItemsResult != Enums.MoveItemResult.Succes)
            {
                _logger.LogWarning("Client {ClientName} Stashing items failed with result {Result}", client.Game.Me.Name, stashItemsResult);
            }

            if(stashItemsResult == Enums.MoveItemResult.NoSpace)
            {
                // Muling is the answer to a full stash, so always ask. Report what is being carried
                // and whether these are the same items as last time: repeats mean the mules cannot
                // take them either, which no amount of muling will fix.
                var carried = InventoryHelpers.ItemsWorthKeeping(game).Select(i => i.Id).ToHashSet();
                var previous = _unmulableItems.GetValueOrDefault(game.Me.Name);
                var stuck = previous == null ? 0 : carried.Count(previous.Contains);
                _logger.LogWarning(
                    "Client {ClientName} could not stash {Count} items, muling. {Stuck} of them were still here after the last mule",
                    game.Me.Name,
                    carried.Count,
                    stuck);
                _unmulableItems[game.Me.Name] = carried;
                result.ShouldMule = true;

            }
        }

        // A gamble that cannot reach its merchant waits for the next visit rather than failing this one: the gold keeps,
        // and failing the town tasks over it made a bot that retries them until a budget runs out give its game up.
        if (options.Runs(TownStep.Gamble) && !await GambleItems(client, movementMode))
        {
            _logger.LogWarning("Client {ClientName} could not reach the gamble merchant, gambling on a later visit", game.Me.Name);
        }

        result.Succes = true;
        return result;
    }

    private static MovementMode GetMovementMode(Game game)
    {
        return game.Me.HasSkill(Skill.Teleport)
            && game.Me.MaxMana > 200
            && game.Me.Mana > 20
            ? MovementMode.Teleport : MovementMode.Walking;
    }

    private async Task<bool> IdentifyItems(Game game, MovementMode movementMode, TownManagementOptions options, bool always = false)
    {
        var unidentifiedItemCount = game.Inventory.Items.Count(i => !i.IsIdentified) +
    game.Cube.Items.Count(i => !i.IsIdentified);

        // A cube that cannot be emptied is waiting on the unidentified drops beside it: until they are
        // identified they are neither sold nor stashed. Held back under the six-item threshold, six of
        // them left the cow portal character no room to empty the cube for the transmute.
        // Together, not one by one: a crescent and a pair of gloves each found a spot in eight free
        // cells, and between them needed ten.
        var cubeBlocked = game.Cube.Items.Any(i => game.Inventory.FindFreeSpace(i) == null)
            || game.Cube.Items.Sum(i => i.Width * i.Height) > game.Inventory.FreeCellCount();
        if (unidentifiedItemCount > 6 || (unidentifiedItemCount > 0 && (always || cubeBlocked)))
        {
            if (options.IdentifyWithTome
                && game.Inventory.Items.Any(i => i.Name == ItemName.TomeofIdentify))
            {
                _logger.LogInformation("{Character} identifying from the tome, skipping Cain", game.Me.Name);
                InventoryHelpers.IdentifyItems(game);
                return true;
            }

            if (cubeBlocked)
            {
                _logger.LogInformation("{Character} taking {Count} unidentified items to Cain: the cube does not fit the inventory", game.Me.Name, unidentifiedItemCount);
            }

            _logger.LogDebug("Client {ClientName} Visiting Deckard Cain with {UnidCount} unidentified items", game.Me.Name, unidentifiedItemCount);
            var deckhardCainCode = NPCHelpers.GetDeckardCainForAct(game.Act);

            var deckardCain = NPCHelpers.GetUniqueNPC(game, deckhardCainCode);
            var pathDeckardCain = new List<Point>();
            if (deckardCain != null)
            {
                pathDeckardCain = await _pathingService.GetPathToLocation(game.MapId, Difficulty.Normal, WayPointHelpers.MapTownArea(game.Act), game.Me.Location, deckardCain.Location, movementMode);
            }
            else
            {
                _logger.LogDebug("Client {ClientName} {MovementMode} to deckard cain according to map {Location}", game.Me.Name, movementMode, game.Me.Location);
                pathDeckardCain = await _pathingService.GetPathToNPC(game.MapId, Difficulty.Normal, WayPointHelpers.MapTownArea(game.Act), game.Me.Location, deckhardCainCode, movementMode);
            }

            if (!await MovementHelpers.TakePathOfLocations(game, pathDeckardCain, movementMode))
            {
                _logger.LogWarning("Client {ClientName} {MovementMode} to deckard cain failed at {Location}", game.Me.Name, movementMode, game.Me.Location);
                return false;
            }

            deckardCain = NPCHelpers.GetUniqueNPC(game, deckhardCainCode);
            if(deckardCain == null)
            {
                // Cain stands in town only once the host has rescued him, so a guest in a fresh rushee's
                // game finds nobody at his spot. That is the host's quest state, not a failed town visit;
                // aborting here skipped the vendor and sent the crew into the Chaos Sanctuary unstocked.
                _logger.LogWarning("Client {ClientName} found no deckard cain at {Location}; skipping identification", game.Me.Name, game.Me.Location);
                return true;
            }

            pathDeckardCain = await _pathingService.GetPathToLocation(game.MapId, Difficulty.Normal, WayPointHelpers.MapTownArea(game.Act), game.Me.Location, deckardCain.Location, movementMode);
            if (!await MovementHelpers.TakePathOfLocations(game, pathDeckardCain, movementMode))
            {
                _logger.LogWarning("Client {ClientName} {MovementMode} to real deckard cain failed at {Location}", game.Me.Name, movementMode, game.Me.Location);
                return false;
            }

            return NPCHelpers.IdentifyItemsAtDeckardCain(game);
        }

        return true;
    }

    public async Task<bool> IdentifyAtCainAndSell(Client client)
    {
        var game = client.Game;
        if (!game.IsInGame())
        {
            return false;
        }

        if (!game.IsInTown() && !await TakeTownPortalToTown(client))
        {
            _logger.LogWarning("{Character} could not get back to town to identify before muling", game.Me.Name);
            return false;
        }

        var options = new TownManagementOptions(new Bots.Types.AccountConfig { HealthSlots = [0, 1], ManaSlots = [2, 3] }, game.Act)
        {
            HealthPotionsToBuy = 0,
            ManaPotionsToBuy = 0,
            TendBelt = false,
            IdentifyWithTome = game.Inventory.Items.Any(i => i.Name == ItemName.TomeofIdentify)
        };
        var movementMode = GetMovementMode(game);
        if (!await IdentifyItems(game, movementMode, options, always: true))
        {
            return false;
        }

        PickitAudit.LogKeepDecisions(game, "before-mule");
        return await RefreshAndSellItems(game, movementMode, options, sellAny: true);
    }

    public async Task<bool> IdentifyAndSell(Client client)
    {
        var game = client.Game;
        var unidentified = game.Inventory.Items.Count(i => !i.IsIdentified && D2NG.Pickit.Pickit.CanTouchInventoryItem(game, i))
            + game.Cube.Items.Count(i => !i.IsIdentified);
        // Selling only: nothing is bought, and the belt layout only matters for what would be bought.
        var options = new TownManagementOptions(new Bots.Types.AccountConfig { HealthSlots = [0, 1], ManaSlots = [2, 3] }, game.Act)
        {
            HealthPotionsToBuy = 0,
            ManaPotionsToBuy = 0,
            TendBelt = false,
            IdentifyWithTome = game.Inventory.Items.Any(i => i.Name == ItemName.TomeofIdentify)
        };
        var start = game.Me.Location;
        var movementMode = GetMovementMode(game);
        if (unidentified > 0 && game.Inventory.Items.Any(i => i.Name == ItemName.TomeofIdentify))
        {
            _logger.LogInformation("{Character} identifying {Count} items from the tome", game.Me.Name, unidentified);
            InventoryHelpers.IdentifyItems(game);
        }
        else if (unidentified > 0)
        {
            _logger.LogWarning("{Character} brings {Count} unidentified items to the mules and has no tome; they stay", game.Me.Name, unidentified);
        }

        if (unidentified > 0)
        {
            PickitAudit.LogKeepDecisions(game, "identify-and-sell");
        }

        var sold = await RefreshAndSellItems(game, movementMode, options, sellAny: true);

        // Back to where the mules arrive: a trade request only reaches a player standing close by,
        // and left at the vendor the farmer never saw one.
        if (game.Me.Location.Distance(start) > 5)
        {
            var pathBack = await _pathingService.GetPathToLocation(game.MapId, Difficulty.Normal, WayPointHelpers.MapTownArea(game.Act), game.Me.Location, start, movementMode);
            if (!await MovementHelpers.TakePathOfLocations(game, pathBack, movementMode))
            {
                _logger.LogWarning("{Character} could not walk back from {Location} to {Start} after selling", game.Me.Name, game.Me.Location, start);
            }
        }

        return sold;
    }

    private async Task<bool> RefreshAndSellItems(Game game, MovementMode movementMode, TownManagementOptions options, bool sellAny = false)
    {
        var sellItemCount = InventoryHelpers.ItemsToSellCount(game);
        var surplusRejuvenations = options.RejuvenationsToKeep is int keep
            && game.Inventory.Items.Count(i => i.Classification == ClassificationType.RejuvenationPotion) > keep;
        if (sellAny && sellItemCount == 0)
        {
            return true;
        }

        var reasons = new List<string>();
        if (sellAny)
        {
            reasons.Add("selling");
        }

        reasons.AddRange(NPCHelpers.RefreshReasons(game, options));
        if (surplusRejuvenations)
        {
            reasons.Add("surplus rejuvenations");
        }

        if (!options.IdentifyWithTome && game.Inventory.Items.Any(i => i.Name == ItemName.TomeofIdentify))
        {
            reasons.Add("identify tome");
        }

        if (options.Runs(TownStep.SellRun) && sellItemCount > 5)
        {
            reasons.Add("items to sell");
        }

        if (options.ItemsToBuy?.Count > 0)
        {
            reasons.Add("items to buy");
        }

        if (options.ManaPotionsToBuy > 0)
        {
            reasons.Add("mana potions");
        }

        var visit = VendorVisit.Needed(reasons.Count > 0, options.HealthPotionsToBuy, options.HealthPotionsNotWorthAVisit);
        TraceEvents.Decision(game, "vendor-visit",
            ("visit", visit),
            ("reasons", string.Join(",", reasons)),
            ("healthPotionsToBuy", options.HealthPotionsToBuy),
            ("notWorthAVisit", options.HealthPotionsNotWorthAVisit),
            ("sellItems", sellItemCount),
            ("beltHeight", game.Belt.Height));
        if (visit)
        {
            var sellNpc = NPCHelpers.GetSellNPC(game.Act);
            _logger.LogDebug("Client {ClientName} moving to {SellNpc} for refresh and selling {SellCount} items", game.Me.Name, sellNpc, sellItemCount);
            var uniqueNPC = NPCHelpers.GetUniqueNPC(game, sellNpc);
            List<Point> pathSellNPC;
            if (uniqueNPC != null)
            {
                pathSellNPC = await _pathingService.GetPathToLocation(game.MapId, Difficulty.Normal, WayPointHelpers.MapTownArea(game.Act), game.Me.Location, uniqueNPC.Location, movementMode);
            }
            else
            {
                pathSellNPC = await _pathingService.GetPathToNPC(game.MapId, Difficulty.Normal, WayPointHelpers.MapTownArea(game.Act), game.Me.Location, sellNpc, movementMode);
            }
            
            if (pathSellNPC.Count > 0 && await MovementHelpers.TakePathOfLocations(game, pathSellNPC, movementMode))
            {
                uniqueNPC = NPCHelpers.GetUniqueNPC(game, sellNpc);
                if (uniqueNPC == null)
                {
                    _logger.LogWarning("Client {ClientName} Did not find {SellNpc} at {Location}", game.Me.Name, sellNpc, game.Me.Location);
                    return false;
                }

                // Taking the path can report success without arriving, and the shop then does
                // nothing: the character trades from wherever it stopped, buys neither potions nor
                // town portal tomes, and the run dies later for want of a tome. One more attempt
                // from where it actually is costs a second and fixes most of them.
                // Re-read the NPC rather than trusting the object we pathed towards: town folk wander,
                // so the position that path was built for is already old by the time it finishes.
                // A character can arrive exactly where she was standing and still be seventy units
                // from where she is now, and then trade with nobody.
                game.RequestUpdate(game.Me.Id);
                uniqueNPC = NPCHelpers.GetUniqueNPC(game, sellNpc) ?? uniqueNPC;
                // Within twenty the trade's own approach closes the gap: it moves towards the NPC unit itself
                // and so follows her as she wanders, where a second path ends wherever she was again.
                var toNpc = game.Me.Location.Distance(uniqueNPC.Location);
                if (toNpc > 20)
                {
                    _logger.LogWarning("Client {ClientName} finished pathing to {SellNpc} but is {Distance:F0} away, trying once more",
                        game.Me.Name, sellNpc, toNpc);
                    var retryPath = await _pathingService.GetPathToLocation(game, uniqueNPC.Location, movementMode);
                    if (retryPath.Count > 0)
                    {
                        await MovementHelpers.TakePathOfLocations(game, retryPath, movementMode);
                    }
                }

                if (!NPCHelpers.SellItemsAndRefreshPotionsAtNPC(game, uniqueNPC, options))
                {
                    _logger.LogWarning("Client {ClientName} Selling items and refreshing potions failed at {Location}", game.Me.Name, game.Me.Location);
                    return false;
                }

                // Healing is free and nothing else in the run does it, so a character that finished
                // the last game hurt would start the next one hurt and keep drinking its belt away.
                // Done here because it is already standing at the NPC; walking to one across town
                // needs pathing that HealAtHealer does not do.
                if (NPCHelpers.IsBelowHealthPotionBar(game, options))
                {
                    if (NPCHelpers.GetHealNPC(game.Act) == sellNpc)
                    {
                        if (!NPCHelpers.HealAtHealer(game))
                        {
                            _logger.LogWarning("Client {ClientName} failed to heal at {Npc}", game.Me.Name, sellNpc);
                        }
                    }
                    else
                    {
                        _logger.LogWarning("Client {ClientName} is below the potion bar but {Act} heals at {Healer}, not at {Npc}",
                            game.Me.Name, game.Act, NPCHelpers.GetHealNPC(game.Act), sellNpc);
                    }
                }
            }
            else
            {
                _logger.LogWarning("Client {ClientName} {MovementMode} to {SellNpc} failed at {Location}", game.Me.Name, movementMode, sellNpc, game.Me.Location);
                return false;
            }
        }
        else if (options.HealthPotionsToBuy > 0)
        {
            _logger.LogInformation("Client {ClientName} skips the vendor: {Count} healing potions short and nothing else to buy or sell there",
                game.Me.Name, options.HealthPotionsToBuy);
        }

        return true;
    }

    /// <summary>
    /// Malah hands out Anya's Scroll of Resistance on every visit until it is read, and the server lets
    /// it be neither sold nor traded: four unread ones in the portal sorceress's inventory failed every mule trade on
    /// 25 Nov 2026. Reading it gives +10 to all resistances and ends the handouts; one that will not read
    /// is dropped.
    /// </summary>
    private async Task ReadScrollsOfResistance(Game game)
    {
        for (var attempt = 0; attempt < 8 && game.Inventory.FindItemByName(ItemName.ScrollofResistance) is { } scroll; attempt++)
        {
            game.ActivateInventoryItem(scroll);
            var read = await GeneralHelpers.TryWithTimeout(async _ =>
            {
                await Task.Delay(100);
                return game.Inventory.Items.All(i => i.Id != scroll.Id);
            }, TimeSpan.FromSeconds(3));
            _logger.LogInformation("{ClientName} {Outcome} a Scroll of Resistance", game.Me.Name, read ? "read" : "could not read");
            if (!read)
            {
                DropScrollsOfResistance(game);
                return;
            }
        }
    }

    /// <summary>
    /// A scroll that cannot be read (the quest is done) can be neither sold nor traded, so it only takes
    /// up room. The one item the bots drop, allowed by the user on 25 Nov 2026; the never-drop rule of
    /// 10 Oct 2026 holds for everything else.
    /// </summary>
    private void DropScrollsOfResistance(Game game)
    {
        foreach (var scroll in game.Inventory.Items.Where(i => i.Name == ItemName.ScrollofResistance).ToList())
        {
            var dropped = InventoryHelpers.DropItemFromInventory(game, scroll) == MoveItemResult.Succes;
            _logger.LogInformation("{ClientName} {Outcome} an unreadable Scroll of Resistance", game.Me.Name, dropped ? "dropped" : "could not drop");
        }
    }

    private async Task<bool> ResurrectMerc(Game game, MovementMode movementMode)
    {
        if (game.Me.MercId == null
            && game.ClientCharacter.IsExpansion
            && game.Me.Attributes.TryGetValue(D2NG.Core.D2GS.Players.Attribute.GoldInStash, out var goldInStash)
            && goldInStash > 50.000)
        {
            var mercNpc = NPCHelpers.GetMercNPCForAct(game.Act);
            _logger.LogDebug("Client {ClientName} moving to {MercNpc} for resurrecting merc", game.Me.Name, mercNpc);
            List<Point> pathRepairNPC = await _pathingService.GetPathToNPC(game.MapId, Difficulty.Normal, WayPointHelpers.MapTownArea(game.Act), game.Me.Location, mercNpc, movementMode);
            if (pathRepairNPC.Count > 0 && await MovementHelpers.TakePathOfLocations(game, pathRepairNPC, movementMode))
            {
                var uniqueNPC = NPCHelpers.GetUniqueNPC(game, mercNpc);
                if (uniqueNPC == null)
                {
                    _logger.LogDebug("Client {ClientName} Did not find {MercNpc} at {Location}", game.Me.Name, mercNpc, game.Me.Location);
                    return false;
                }

                if (!NPCHelpers.ResurrectMerc(game, uniqueNPC))
                {
                    _logger.LogDebug("Client {ClientName} Resurrecting merc at {MercNpc} failed at {Location}", game.Me.Name, mercNpc, game.Me.Location);
                }
            }
            else
            {
                _logger.LogDebug("Client {ClientName} {MovementMode} to {MercNpc} failed at {Location}", game.Me.Name, movementMode, mercNpc, game.Me.Location);
            }
        }

        return true;
    }

    private async Task<bool> RepairItems(Game game, MovementMode movementMode)
    {
        if (NPCHelpers.ShouldGoToRepairNPC(game))
        {
            var repairNPC = NPCHelpers.GetRepairNPC(game.Act);
            _logger.LogDebug("Client {ClientName} moving to {RepairNpc} for repair/arrows", game.Me.Name, repairNPC);
            List<Point> pathRepairNPC;
            if(repairNPC == NPCCode.Hratli)
            {
                pathRepairNPC = await _pathingService.GetPathToObject(game, EntityCode.Hratli, movementMode);
            }
            else if(repairNPC == NPCCode.Larzuk)
            {
                pathRepairNPC = await _pathingService.GetPathToLocation(game, new Point(5143, 5038), movementMode);
            }
            else
            {
                pathRepairNPC = await _pathingService.GetPathToNPC(game.MapId, Difficulty.Normal, WayPointHelpers.MapTownArea(game.Act), game.Me.Location, repairNPC, movementMode);
            }  

            if (pathRepairNPC.Count > 0 && await MovementHelpers.TakePathOfLocations(game, pathRepairNPC, movementMode))
            {
                var uniqueNPC = NPCHelpers.GetUniqueNPC(game, repairNPC);
                if (uniqueNPC == null)
                {
                    _logger.LogWarning("Client {ClientName} Did not find {RepairNpc} at {Location}", game.Me.Name, repairNPC, game.Me.Location);
                    return false;
                }

                if (!NPCHelpers.RepairItemsAndBuyArrows(game, uniqueNPC))
                {
                    _logger.LogWarning("Client {ClientName} Selling items and refreshing potions to {RepairNpc} failed at {Location}", game.Me.Name, repairNPC, game.Me.Location);
                }
            }
            else
            {
                _logger.LogWarning("Client {ClientName} {MovementMode} to {RepairRpc} failed at {Location}", game.Me.Name, movementMode, repairNPC, game.Me.Location);
            }
        }

        return true;
    }

    /// <summary>Stash gold above which a character gambles it down.</summary>
    public const long GambleAboveStashGold = 7_000_000;

    /// <summary>A client of this process is gambling: about 80s that a party bot's members wait on.</summary>
    public static bool AnyClientGambling => System.Threading.Volatile.Read(ref isAnyClientGambling) == 1;

    public static bool GambleDue(Game game)
        => game.Me.Attributes.TryGetValue(D2NG.Core.D2GS.Players.Attribute.GoldInStash, out var goldInStash)
            && goldInStash > GambleAboveStashGold;

    public Task<bool> GambleIfDue(Client client, Func<bool> until = null) => GambleItems(client, GetMovementMode(client.Game), until);

    private async Task<bool> GambleItems(Client client, MovementMode movementMode, Func<bool> stop = null)
    {
        if (!GambleDue(client.Game) || System.Threading.Interlocked.Exchange(ref isAnyClientGambling, 1) != 0)
        {
            return true;
        }

        // Released however the gamble ends: one that failed on the way to the merchant kept it set, and nobody in
        // the process gambled again.
        try
        {
            var gambleNPC = NPCHelpers.GetGambleNPC(client.Game.Act);
            _logger.LogDebug("Client {ClientName} Gambling items at {GambleNpc}", client.Game.Me.Name, gambleNPC);
            List<Point> pathToGamble;
            if (gambleNPC == NPCCode.Anya)
            {
                pathToGamble = await _pathingService.GetPathToLocation(client.Game, new Point(5108, 5114), MovementMode.Teleport);
            }
            else
            {
                pathToGamble = await _pathingService.GetPathToNPC(client.Game, gambleNPC, movementMode);
            }

            if (!await MovementHelpers.TakePathOfLocations(client.Game, pathToGamble, movementMode))
            {
                _logger.LogDebug("Client {ClientName} {MovementMode} to {GambleNpc} failed at {Location}", client.Game.Me.Name, movementMode, gambleNPC, client.Game.Me.Location);
                return false;
            }

            var uniqueNPC = NPCHelpers.GetUniqueNPC(client.Game, gambleNPC);
            if (uniqueNPC == null)
            {
                _logger.LogWarning("Client {ClientName} {GambleNpc} not found at {Location}", client.Game.Me.Name, gambleNPC, client.Game.Me.Location);
                return false;
            }

            NPCHelpers.GambleItems(client.Game, uniqueNPC, stop);
            return true;
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref isAnyClientGambling, 0);
        }
    }
}

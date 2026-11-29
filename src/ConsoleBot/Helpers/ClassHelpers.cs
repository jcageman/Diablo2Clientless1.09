using D2NG.Core;
using D2NG.Core.D2GS.Enums;
using D2NG.Core.D2GS.Objects;
using D2NG.Core.D2GS.Players;
using D2NG.Navigation.Services.MapApi;
using D2NG.Navigation.Services.Pathing;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace ConsoleBot.Helpers;

public static class ClassHelpers
{
    /// <summary>The warcries in the order they are cast unless a caller gives another.</summary>
    public static readonly IReadOnlyList<Skill> ShoutOrder = [Skill.BattleCommand, Skill.BattleOrders, Skill.Shout];

    /// <param name="order">
    /// The warcries in the order to cast them, <see cref="ShoutOrder"/> by default. Two barbarians shouting together in
    /// different orders have all three on the party a cast sooner.
    /// </param>
    public static async Task<bool> CastAllShouts(Client client, IReadOnlyList<Skill> order = null)
    {
        if (client != null && client.Game.Me.Skills.GetValueOrDefault(Skill.BattleOrders, 0) > 0)
        {
            if (client.Game.Players.Any(p => NeedsShoutFrom(client.Game.Me, p) && ReachedByShouts(client.Game, p)))
            {
                foreach (var shout in order ?? ShoutOrder)
                {
                    client.Game.UseRightHandSkillOnLocation(shout, client.Game.Me.Location);
                    await Task.Delay(TimeSpan.FromSeconds(0.5));
                }
            }

            return client.Game.Players.Any(p => NeedsShoutFrom(client.Game.Me, p) && ReachedByShouts(client.Game, p));
        }

        return true;
    }

    /// <summary>
    /// Shouts land on the barbarian and his party only. A rejoined member left outside the party never
    /// gets them, and asking for them had the barbarian recast all three every tick.
    /// </summary>
    private static bool ReachedByShouts(Game game, Player player) => player.Id == game.Me.Id || game.IsInPartyWith(player);

    /// <summary>
    /// A player close enough for this barbarian's shouts to reach who is still missing them. Judged by
    /// position only: a player's area lags its transitions, and a stale one kept a player five units
    /// away from ever being shouted while the barbarian waited for him.
    /// </summary>
    public static bool NeedsShoutFrom(Player barbarian, Player player) =>
        player.Location != null
        && player.Location.Distance(barbarian.Location) < ShoutReach
        && IsMissingShouts(player);

    private const double ShoutReach = 10;

    /// <summary>
    /// The server holds both states on a barbarian for exactly the length of a whirl; it ignores a potion
    /// drunk while they are on (stock unchanged, life still falling) and takes one the moment they clear.
    /// </summary>
    public static bool IsWhirling(Player player) =>
        player.Effects.ContainsKey(EntityEffect.Skillmove) && player.Effects.ContainsKey(EntityEffect.Uninterruptable);

    public static bool AnyPlayerIsMissingShouts(Client client)
    {
        return client.Game.Players.Any(p => IsMissingShouts(p));
    }

    public static bool IsMissingShouts(Player p)
    {
        return !p.Effects.ContainsKey(EntityEffect.Battlecommand)
                                        || !p.Effects.ContainsKey(EntityEffect.BattleOrders)
                                        || !p.Effects.ContainsKey(EntityEffect.Shout);
    }

    /// <summary>
    /// The life percentage Static Field takes nothing at or below: in expansion 50 in Hell and 33 in
    /// Nightmare, none in Normal; classic has none. Above it a cast takes the full quarter of the
    /// current life, even past the floor (25 Nov 2026 Hell cows: 55.5% -> 41.4% in one cast, and cow
    /// life bunched at 40-44% below that step). It was 60 for expansion before, which kept the cow
    /// sorceresses from using static on cows between 50% and 60%.
    /// </summary>
    public static double StaticFloor(Client client)
        => !client.Game.ClientCharacter.IsExpansion ? 0 : client.Game.Difficulty switch
        {
            Difficulty.Hell => 50,
            Difficulty.Nightmare => 33,
            _ => 0,
        };

    public static bool CanStaticEntity(Client client, double LifePercentage)
    {
        return LifePercentage > StaticFloor(client);
    }

    private static readonly TimeSpan FindItemRecastInterval = TimeSpan.FromMilliseconds(700);

    public static async Task<bool> FindItemOnDeadEnemy(Game game, IPathingService pathingService, IMapApiService mapApiService, WorldObject monster)
    {
        if(!game.Me.HasSkill(Skill.FindItem) || monster.NPCCode == NPCCode.Diablo)
        {
            return true;
        }

        var lastCast = DateTime.MinValue;
        return await GeneralHelpers.TryWithTimeout(async (retryCount) =>
        {
            if (!game.IsInGame() || monster.State == EntityState.Dieing)
            {
                return false;
            }

            if (monster.Effects.Contains(EntityEffect.CorpseNoDraw))
            {
                return true;
            }

            if (monster.Location.Distance(game.Me.Location) > 5)
            {
                await MovementHelpers.MoveToWorldObject(game, pathingService, mapApiService, monster, MovementMode.Walking);
            }

            if (DateTime.Now.Subtract(lastCast) < FindItemRecastInterval)
            {
                return false;
            }

            await game.MoveToAsync(monster.Location);
            game.UseFindItem(monster);
            lastCast = DateTime.Now;

            return monster.Effects.Contains(EntityEffect.CorpseNoDraw);

        }, TimeSpan.FromSeconds(5));
    }
}

using ConsoleBot.Helpers;
using D2NG.Core;
using D2NG.Core.D2GS;
using D2NG.Core.D2GS.Items;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace ConsoleBot.Bots.Types.Cuber;

/// <summary>
/// Hands a mule's items to the cube character by dropping them one at a time at the stash and having
/// the cube character pick each one up. Unlike a trade nothing has to pass through the mule's
/// inventory, so a mule with a full inventory still hands over what lies in its stash, and there are
/// no trade rounds to wait for.
/// </summary>
internal static class GroundHandOver
{
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(3);
    private const double Reach = 4;

    /// <param name="picked">What the cube character picked up so far this run, from every mule; this hand-over adds to it.</param>
    /// <returns>How many of the items the cube character picked up.</returns>
    public static async Task<int> Run(Game mule, Game cuber, IReadOnlyList<Item> items, List<uint> picked, ILogger logger)
    {
        if (items.Count == 0 || !InventoryHelpers.OpenStash(mule))
        {
            return 0;
        }

        var stashOpen = true;
        var pickedBefore = picked.Count;
        try
        {
            if (cuber.Me.Location.Distance(mule.Me.Location) > Reach)
            {
                await cuber.MoveToAsync(mule.Me.Location);
            }

            foreach (var item in items)
            {
                if (!cuber.IsInGame())
                {
                    logger.LogWarning("{Cuber} is no longer in the game; {Mule} stops dropping", cuber.Me?.Name, mule.Me.Name);
                    break;
                }

                if (cuber.Inventory.FindFreeSpace(item) == null && !StashPicked(cuber, picked, item))
                {
                    logger.LogInformation("{Cuber} has no room left for {Item}; the rest goes by trade", cuber.Me.Name, item.Name);
                    break;
                }

                var (dropped, stillOpen) = Drop(mule, item, stashOpen, logger);
                stashOpen = stillOpen;
                if (!dropped)
                {
                    break;
                }

                if (!await PickUp(cuber, item))
                {
                    stashOpen = await TakeBack(mule, item, stashOpen, logger);
                    break;
                }

                picked.Add(item.Id);
            }
        }
        finally
        {
            if (stashOpen)
            {
                InventoryHelpers.CloseStash(mule);
            }
        }

        var pickedNow = picked.Count - pickedBefore;
        logger.LogInformation("{Mule} dropped {Picked} of {Count} items for {Cuber}", mule.Me.Name, pickedNow, items.Count, cuber.Me.Name);
        return pickedNow;
    }

    /// <summary>
    /// Lifts the item and drops it. Should the server refuse a drop with the stash open, the stash is
    /// closed and the drop sent again; what cannot be dropped goes back where it came from.
    /// </summary>
    private static (bool Dropped, bool StashOpen) Drop(Game mule, Item item, bool stashOpen, ILogger logger)
    {
        var container = item.Container;
        var cell = item.Location;
        mule.RemoveItemFromContainer(item);
        if (!GeneralHelpers.TryWithTimeout(_ => mule.CursorItem?.Id == item.Id, StepTimeout))
        {
            logger.LogWarning("{Mule}: {Item} did not come onto the cursor", mule.Me.Name, item.Name);
            return (false, stashOpen);
        }

        mule.DropItem(item);
        if (GeneralHelpers.TryWithTimeout(_ => OnGround(mule, item.Id) != null, StepTimeout))
        {
            return (true, stashOpen);
        }

        if (stashOpen)
        {
            InventoryHelpers.CloseStash(mule);
            stashOpen = false;
            mule.DropItem(item);
            if (GeneralHelpers.TryWithTimeout(_ => OnGround(mule, item.Id) != null, StepTimeout))
            {
                logger.LogInformation("{Mule}: the drop of {Item} only went through with the stash closed", mule.Me.Name, item.Name);
                stashOpen = InventoryHelpers.OpenStash(mule);
                return (true, stashOpen);
            }
        }

        logger.LogWarning("{Mule}: dropping {Item} was refused, putting it back", mule.Me.Name, item.Name);
        if (container is ContainerType.Stash or ContainerType.Stash2 && !stashOpen)
        {
            stashOpen = InventoryHelpers.OpenStash(mule);
        }

        var back = container switch
        {
            ContainerType.Stash2 => (new Point(cell.X, (ushort)(cell.Y + 8)), ItemContainer.Stash),
            ContainerType.Stash => (cell, ItemContainer.Stash),
            _ => (cell, ItemContainer.Inventory)
        };
        mule.InsertItemIntoContainer(item, back.Item1, back.Item2);
        if (!GeneralHelpers.TryWithTimeout(_ => mule.CursorItem == null, StepTimeout))
        {
            logger.LogError("{Mule}: {Item} is still on the cursor after a refused drop", mule.Me.Name, item.Name);
        }

        return (false, stashOpen);
    }

    private static async Task<bool> PickUp(Game cuber, Item item)
    {
        for (var attempt = 0; attempt < 3 && cuber.IsInGame(); attempt++)
        {
            if (!GeneralHelpers.TryWithTimeout(_ => OnGround(cuber, item.Id) != null, StepTimeout))
            {
                return false;
            }

            var ground = OnGround(cuber, item.Id);
            if (cuber.Me.Location.Distance(ground.Location) > Reach)
            {
                await cuber.MoveToAsync(ground);
            }

            cuber.PickupItem(ground);
            if (GeneralHelpers.TryWithTimeout(_ => cuber.Inventory.FindItemById(item.Id) != null, StepTimeout))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The cube character could not take the item, or left: the mule picks it up again. A full inventory
    /// first moves an inventory item of the same shape into the stash cell the drop just freed.
    /// </summary>
    private static async Task<bool> TakeBack(Game mule, Item item, bool stashOpen, ILogger logger)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var ground = OnGround(mule, item.Id);
            if (ground == null)
            {
                if (mule.Inventory.FindItemById(item.Id) != null || mule.Stash.FindItemById(item.Id) != null)
                {
                    return stashOpen;
                }

                logger.LogError("{Mule}: {Item} was dropped, not picked up and is no longer seen on the ground", mule.Me.Name, item.Name);
                return stashOpen;
            }

            if (mule.Inventory.FindFreeSpace(ground) == null)
            {
                var partner = mule.Inventory.Items.FirstOrDefault(i => i.Width == ground.Width && i.Height == ground.Height
                    && D2NG.Pickit.Pickit.CanTouchMuleItem(mule, i) && mule.Stash.FindFreeSpace(i) != null);
                if (partner == null)
                {
                    logger.LogError("{Mule}: {Item} lies on the ground and the mule has no room to take it back", mule.Me.Name, item.Name);
                    return stashOpen;
                }

                if (!stashOpen)
                {
                    stashOpen = InventoryHelpers.OpenStash(mule);
                }

                InventoryHelpers.MoveItemToStash(mule, partner);
            }

            if (stashOpen)
            {
                InventoryHelpers.CloseStash(mule);
                stashOpen = false;
            }

            if (mule.Me.Location.Distance(ground.Location) > Reach)
            {
                await mule.MoveToAsync(ground);
            }

            mule.PickupItem(ground);
            if (GeneralHelpers.TryWithTimeout(_ => mule.Inventory.FindItemById(item.Id) != null, StepTimeout))
            {
                logger.LogWarning("{Mule} took {Item} back after the cube character could not pick it up", mule.Me.Name, item.Name);
                return stashOpen;
            }
        }

        logger.LogError("{Mule}: picking {Item} back up failed; it lies on the ground", mule.Me.Name, item.Name);
        return stashOpen;
    }

    /// <summary>
    /// Makes room for the next item by stashing what this run already picked up.
    /// </summary>
    private static bool StashPicked(Game cuber, List<uint> picked, Item next)
    {
        var inInventory = picked.Select(cuber.Inventory.FindItemById).Where(i => i != null).ToList();
        if (inInventory.Count == 0)
        {
            return false;
        }

        InventoryHelpers.StashItemsAndGold(cuber, inInventory, 0);
        return cuber.Inventory.FindFreeSpace(next) != null;
    }

    private static Item OnGround(Game game, uint id)
        => game.Items.TryGetValue(id, out var item) && item.Ground ? item : null;
}

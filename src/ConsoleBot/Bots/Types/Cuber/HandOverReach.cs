using D2NG.Core.D2GS.Items;
using D2NG.Mule.Packing;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ConsoleBot.Bots.Types.Cuber;

/// <summary>
/// Whether a mule can get an item onto the trade screen, judged from what the mule database last saw
/// of it. Only inventory items trade: a stash item first has to reach the inventory, through a free
/// spot of its shape or, from the first stash page, by swapping places with an inventory item of the
/// same shape that stays behind (<see cref="ConsoleBot.Mule.StashSwap"/>). Once one item of a shape has traded away, its cell lets
/// the rest of that shape through, so one way in per shape is enough.
/// </summary>
public sealed class HandOverReach
{
    private static readonly Shape InventorySize = new(
        (int)new D2NG.Core.D2GS.Items.Containers.Inventory().Width,
        (int)new D2NG.Core.D2GS.Items.Containers.Inventory().Height);

    private readonly Dictionary<(string, string), OccupancyGrid> _inventories = [];
    private readonly Dictionary<(string, string), HashSet<Shape>> _swapPartners = [];

    /// <param name="items">Everything the mules hold, items the bots never move included: they take cells too.</param>
    /// <param name="mayGoToStash">Whether an inventory item may swap into the stash to let a stash item out.</param>
    public HandOverReach(IEnumerable<HeldItem> items, Func<HeldItem, bool> mayGoToStash)
    {
        foreach (var held in items.Where(h => h.Container == ContainerType.Inventory))
        {
            var owner = (held.Account, held.Character);
            if (!_inventories.TryGetValue(owner, out var grid))
            {
                grid = new OccupancyGrid(InventorySize.Width, InventorySize.Height);
                _inventories[owner] = grid;
            }

            var shape = ShapeOf(held.Item);
            var at = new Cell(held.X, held.Y);
            if (at.X >= 0 && at.Y >= 0 && at.X + shape.Width <= grid.Width && at.Y + shape.Height <= grid.Height)
            {
                grid.Block(at, shape);
            }

            if (mayGoToStash(held))
            {
                if (!_swapPartners.TryGetValue(owner, out var shapes))
                {
                    shapes = [];
                    _swapPartners[owner] = shapes;
                }

                shapes.Add(shape);
            }
        }
    }

    public bool CanHandOver(HeldItem held)
    {
        if (held.Container is not (ContainerType.Stash or ContainerType.Stash2))
        {
            return true;
        }

        var owner = (held.Account, held.Character);
        if (!_inventories.TryGetValue(owner, out var grid))
        {
            return true;
        }

        var shape = ShapeOf(held.Item);
        return grid.Fits(shape)
            || (held.Container == ContainerType.Stash && _swapPartners.TryGetValue(owner, out var partners) && partners.Contains(shape));
    }

    private static Shape ShapeOf(Item item) => new(Math.Max(1, (int)item.Width), Math.Max(1, (int)item.Height));
}

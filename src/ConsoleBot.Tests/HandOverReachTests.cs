using ConsoleBot.Bots.Types.Cuber;
using D2NG.Core.D2GS.Items;

namespace ConsoleBot.Tests;

public class HandOverReachTests
{
    private static HeldItem At(string character, ItemName name, ContainerType container, int x, int y, int width = 1, int height = 1)
    {
        return new HeldItem("account", character, new Item { Name = name, Width = (ushort)width, Height = (ushort)height, Properties = [] }, container, x, y);
    }

    private static IEnumerable<HeldItem> FullInventory(string character, ItemName name)
    {
        for (var y = 0; y < 8; y++)
        {
            for (var x = 0; x < 10; x++)
            {
                yield return At(character, name, ContainerType.Inventory, x, y);
            }
        }
    }

    private static IEnumerable<HeldItem> GloveInventory(string character)
    {
        for (var y = 0; y < 8; y += 2)
        {
            for (var x = 0; x < 10; x += 2)
            {
                yield return At(character, ItemName.HeavyGloves, ContainerType.Inventory, x, y, 2, 2);
            }
        }
    }

    [Fact]
    public void InventoryItem_AlwaysReaches()
    {
        var item = At("full", ItemName.FlawlessRuby, ContainerType.Inventory, 0, 0);
        var reach = new HandOverReach(FullInventory("full", ItemName.FlawlessRuby), _ => false);

        Assert.True(reach.CanHandOver(item));
    }

    [Fact]
    public void SecondStashPage_FullInventoryOfIngredients_DoesNotReach()
    {
        var ruby = At("full", ItemName.PerfectRuby, ContainerType.Stash2, 4, 0);
        var reach = new HandOverReach([.. FullInventory("full", ItemName.FlawlessRuby), ruby], _ => false);

        Assert.False(reach.CanHandOver(ruby));
    }

    [Fact]
    public void FirstStashPage_FullInventoryWithASwapPartner_Reaches()
    {
        var ruby = At("full", ItemName.PerfectRuby, ContainerType.Stash, 4, 0);
        var reach = new HandOverReach([.. FullInventory("full", ItemName.Emerald), ruby], h => h.Item.Name == ItemName.Emerald);

        Assert.True(reach.CanHandOver(ruby));
    }

    [Fact]
    public void SecondStashPage_SwapPartnerIsNotEnough()
    {
        var ruby = At("full", ItemName.PerfectRuby, ContainerType.Stash2, 4, 0);
        var reach = new HandOverReach([.. FullInventory("full", ItemName.Emerald), ruby], h => h.Item.Name == ItemName.Emerald);

        Assert.False(reach.CanHandOver(ruby));
    }

    [Fact]
    public void StashItem_FreeInventoryCell_Reaches()
    {
        var ruby = At("room", ItemName.PerfectRuby, ContainerType.Stash, 0, 0);
        var reach = new HandOverReach([.. FullInventory("room", ItemName.FlawlessRuby).Skip(1), ruby], _ => false);

        Assert.True(reach.CanHandOver(ruby));
    }

    [Fact]
    public void OneCellItem_InventoryOfGloves_HasNoPartnerOfItsShape()
    {
        var jewel = At("gloves", ItemName.Jewel, ContainerType.Stash2, 6, 0);
        var reach = new HandOverReach([.. GloveInventory("gloves"), jewel], _ => true);

        Assert.False(reach.CanHandOver(jewel));
    }

    [Fact]
    public void MuleWithEmptyInventory_Reaches()
    {
        var ruby = At("empty", ItemName.PerfectRuby, ContainerType.Stash2, 0, 0);
        var reach = new HandOverReach([ruby], _ => false);

        Assert.True(reach.CanHandOver(ruby));
    }
}

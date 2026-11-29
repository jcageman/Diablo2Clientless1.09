using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace ConsoleBot.Bots.Types.Cuber;

/// <summary>
/// Configuration for the cube bot, bound from <c>bot:cube</c>. The account here is the cube
/// character itself; the mules that hold the ingredients come from the mule configuration. Run one
/// instance per game mode: a classic cube character only sees the classic mules' items, and an
/// expansion one the expansion mules'.
/// </summary>
public class CubeConfiguration : AccountConfig
{
    /// <summary>
    /// The recipes to run, in order of preference: when one run cannot collect everything, the
    /// recipes listed first get the room.
    /// </summary>
    [Required]
    public List<CubeRecipe> Recipes { get; set; }

    /// <summary>
    /// How long to wait before asking the mule database again when nothing could be cubed, or after
    /// a run failed. Defaults to an hour.
    /// </summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Exit once nothing is left to cube, or after a failed run, instead of waiting
    /// <see cref="PollInterval"/> and asking again: for a script that runs the cube bot as one step of
    /// its own loop (start_gems.ps1 passes bot:cube:runOnce=true). Defaults to false.
    /// </summary>
    public bool RunOnce { get; set; }

    /// <summary>
    /// Most ingredients one run collects. The cube character stashes what it is handed, so this is
    /// bounded by its stash and inventory; leave room for the cube and the transmute results.
    /// Defaults to 30.
    /// </summary>
    public int MaxItemsPerRun { get; set; } = 30;

    /// <summary>
    /// Most cells the ingredients of one run take, on top of <see cref="MaxItemsPerRun"/>: a run of
    /// 2x2 gloves fills the cube character long before the item count does. 0, the default, is no limit.
    /// </summary>
    public int MaxCellsPerRun { get; set; }

    /// <summary>
    /// Mule accounts that hand their ingredients over by dropping them for the cube character to pick
    /// up instead of trading them, for example the crafting-stock mules. What a drop does not deliver
    /// still goes by trade. Leave unset to trade everything.
    /// </summary>
    public List<string> DropAccounts { get; set; } = [];

    /// <summary>
    /// Validates every configured recipe.
    /// </summary>
    public override void Validate()
    {
        base.Validate();
        if (Recipes == null || Recipes.Count == 0)
        {
            throw new ValidationException("the cube bot needs at least one recipe");
        }

        Recipes.ForEach(r => r.Validate());
        if (MaxItemsPerRun < 1)
        {
            throw new ValidationException($"{nameof(MaxItemsPerRun)} must be at least 1");
        }
    }
}

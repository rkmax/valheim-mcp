using System;
using System.Collections.Generic;

namespace ValheimMCP
{
    /// <summary>One recipe requirement at the station: units per craft and the stock at hand.</summary>
    internal struct CraftNeed
    {
        public string Item;    // requirement prefab
        public int PerCraft;   // Piece.Requirement.GetAmount(quality); 0 never limits
        public int Inventory;  // what Player.HaveRequirementItems counts in the inventory
        public int Containers; // what the containers craft_options counts hold
    }

    /// <summary>
    ///     craft_options / craft pull arithmetic over requirement and stock tables, as
    ///     <c>Player.HaveRequirementItems</c> and <c>InventoryGui.DoCrafting</c> spend them: every
    ///     requirement is paid per craft, except a <c>m_requireOnlyOneIngredient</c> recipe, which
    ///     pays one requirement per craft (the first one the inventory covers,
    ///     <c>Player.GetFirstRequiredItem</c>). Unity-free, so tests/CraftOptionsTests compiles it alone.
    /// </summary>
    internal static class CraftOptionsCore
    {
        /// <summary>The count reported when no requirement limits the crafts (a no-cost world).</summary>
        public const int Unbounded = 999;

        /// <summary>How many crafts the inventory plus the containers pay for, at most <see cref="Unbounded" />.</summary>
        public static int MaxCrafts(IList<CraftNeed> needs, bool anyOne)
        {
            long crafts = anyOne ? 0 : Unbounded;
            var limited = false;
            foreach (var n in needs)
            {
                if (n.PerCraft <= 0)
                {
                    // An ingredient that costs nothing pays every craft on its own.
                    if (anyOne) return Unbounded;
                    continue;
                }
                long here = ((long)n.Inventory + n.Containers) / n.PerCraft;
                if (anyOne) crafts += here;
                else crafts = Math.Min(crafts, here);
                limited = true;
            }
            if (!limited) return anyOne ? 0 : Unbounded;
            return (int)Math.Min(crafts, Unbounded);
        }

        /// <summary>
        ///     Units of each requirement to move from the containers into the inventory so that
        ///     <paramref name="count" /> crafts, or as many as the stock pays for, can be made:
        ///     what the inventory lacks for those crafts, never more than the containers hold.
        ///     <paramref name="crafts" /> is the number of crafts the pulls cover.
        /// </summary>
        public static int[] Pulls(IList<CraftNeed> needs, bool anyOne, int count, out int crafts)
        {
            var pulls = new int[needs.Count];
            crafts = Math.Max(0, Math.Min(count, MaxCrafts(needs, anyOne)));
            if (crafts == 0) return pulls;
            if (!anyOne)
            {
                for (var i = 0; i < needs.Count; i++)
                    pulls[i] = Missing(needs[i], crafts);
                return pulls;
            }
            // One requirement per craft: give the crafts to the requirements in recipe order,
            // the order GetFirstRequiredItem spends them in.
            var left = crafts;
            for (var i = 0; i < needs.Count && left > 0; i++)
            {
                var n = needs[i];
                if (n.PerCraft <= 0) return pulls; // pays the rest by itself
                var k = (int)Math.Min(left, ((long)n.Inventory + n.Containers) / n.PerCraft);
                pulls[i] = Missing(n, k);
                left -= k;
            }
            return pulls;
        }

        /// <summary>
        ///     The needs of one multi-craft (<c>InventoryGui.m_multiCrafting</c>): every requirement
        ///     times <paramref name="factor" /> (<c>m_multiCraftAmount</c>), as
        ///     <c>Player.HaveRequirementItems</c> and <c>ConsumeResources</c> take it. A one-ingredient
        ///     recipe still pays the whole multi-craft from a single requirement.
        /// </summary>
        public static List<CraftNeed> Multiplied(IList<CraftNeed> needs, int factor)
        {
            var scaled = new List<CraftNeed>(needs.Count);
            foreach (var n in needs)
            {
                var per = (long)n.PerCraft * factor;
                scaled.Add(new CraftNeed
                {
                    Item = n.Item, PerCraft = (int)Math.Min(per, int.MaxValue), Inventory = n.Inventory, Containers = n.Containers
                });
            }
            return scaled;
        }

        /// <summary>Whether the inventory plus the containers pay for one multi-craft of <paramref name="factor" />.</summary>
        public static bool MultiAffordable(IList<CraftNeed> needs, bool anyOne, int factor)
        {
            return MaxCrafts(Multiplied(needs, factor), anyOne) >= 1;
        }

        private static int Missing(CraftNeed n, int crafts)
        {
            if (n.PerCraft <= 0 || crafts <= 0) return 0;
            var want = (long)n.PerCraft * crafts - n.Inventory;
            return (int)Math.Max(0, Math.Min(want, n.Containers));
        }
    }
}

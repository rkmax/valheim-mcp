using System;
using System.Collections.Generic;
using static ValheimMCP.CraftOptionsCore;

namespace ValheimMCP.Tests
{
    internal static class Program
    {
        private static int _failed;

        private static int Main()
        {
            CraftableIsTheScarcestRequirement();
            ContainersCountWithTheInventory();
            FreeRequirementNeverLimits();
            NothingToPayIsUnbounded();
            OneIngredientRecipesAddUp();
            PullsOnlyWhatTheInventoryLacks();
            PullsStopAtWhatTheStockAllows();
            NothingCraftableNothingPulled();
            OneIngredientPullsFollowRecipeOrder();
            MultiNeedsFiveTimesEveryRequirement();
            MultiOneIngredientNeedsOneRequirementForAllFive();
            MultiPullsCoverFiveOrNothing();
            Console.WriteLine(_failed == 0 ? "all checks passed" : _failed + " check(s) failed");
            return _failed == 0 ? 0 : 1;
        }

        private static CraftNeed N(string item, int per, int inventory, int containers) =>
            new CraftNeed { Item = item, PerCraft = per, Inventory = inventory, Containers = containers };

        // Bronze: 2 copper + 1 tin per craft.
        private static void CraftableIsTheScarcestRequirement()
        {
            var needs = new List<CraftNeed> { N("Copper", 2, 10, 0), N("Tin", 1, 3, 0) };
            Check("tin limits bronze to 3", MaxCrafts(needs, false) == 3);
        }

        private static void ContainersCountWithTheInventory()
        {
            var needs = new List<CraftNeed> { N("Copper", 2, 1, 4), N("Tin", 1, 0, 9) };
            Check("1 carried + 4 stored copper = 2 crafts", MaxCrafts(needs, false) == 2);
        }

        private static void FreeRequirementNeverLimits()
        {
            var needs = new List<CraftNeed> { N("Wood", 0, 0, 0), N("Stone", 2, 4, 0) };
            Check("a 0-unit requirement does not stop the craft", MaxCrafts(needs, false) == 2);
        }

        private static void NothingToPayIsUnbounded()
        {
            Check("no requirement: unbounded", MaxCrafts(new List<CraftNeed>(), false) == Unbounded);
            var rich = new List<CraftNeed> { N("Wood", 1, int.MaxValue, int.MaxValue) };
            Check("a huge stock is capped at Unbounded", MaxCrafts(rich, false) == Unbounded);
        }

        private static void OneIngredientRecipesAddUp()
        {
            var needs = new List<CraftNeed> { N("A", 2, 3, 0), N("B", 3, 0, 7) };
            Check("one ingredient per craft: 1 from A + 2 from B", MaxCrafts(needs, true) == 3);
            Check("one ingredient, nothing stocked: 0", MaxCrafts(new List<CraftNeed> { N("A", 1, 0, 0) }, true) == 0);
        }

        private static void PullsOnlyWhatTheInventoryLacks()
        {
            var needs = new List<CraftNeed> { N("Copper", 2, 3, 20), N("Tin", 1, 5, 20) };
            var pulls = Pulls(needs, false, 2, out var crafts);
            Check("2 crafts planned", crafts == 2);
            Check("copper: 4 needed, 3 carried, pull 1", pulls[0] == 1);
            Check("tin: carried enough, pull 0", pulls[1] == 0);
        }

        private static void PullsStopAtWhatTheStockAllows()
        {
            var needs = new List<CraftNeed> { N("Copper", 2, 0, 20), N("Tin", 1, 1, 2) };
            var pulls = Pulls(needs, false, 5, out var crafts);
            Check("tin allows 3 of the 5 crafts", crafts == 3);
            Check("copper pulled for 3 crafts only", pulls[0] == 6);
            Check("tin pulled up to what is stored", pulls[1] == 2);
        }

        private static void NothingCraftableNothingPulled()
        {
            var needs = new List<CraftNeed> { N("Copper", 2, 0, 20), N("Tin", 1, 0, 0) };
            var pulls = Pulls(needs, false, 1, out var crafts);
            Check("no tin anywhere: 0 crafts", crafts == 0);
            Check("and no copper is pulled for nothing", pulls[0] == 0 && pulls[1] == 0);
        }

        private static void OneIngredientPullsFollowRecipeOrder()
        {
            var needs = new List<CraftNeed> { N("A", 2, 1, 3), N("B", 1, 0, 10) };
            var pulls = Pulls(needs, true, 4, out var crafts);
            Check("4 crafts: 2 paid by A, 2 by B", crafts == 4);
            Check("A: 4 needed, 1 carried, pull 3", pulls[0] == 3);
            Check("B: pull 2 for the other 2 crafts", pulls[1] == 2);
        }

        // Shift-craft: one craft of 5x the recipe, every requirement x5.
        private static void MultiNeedsFiveTimesEveryRequirement()
        {
            var needs = new List<CraftNeed> { N("Copper", 2, 6, 4), N("Tin", 1, 5, 0) };
            Check("10 copper + 5 tin pay one x5", MultiAffordable(needs, false, 5));
            var short1 = new List<CraftNeed> { N("Copper", 2, 6, 3), N("Tin", 1, 5, 0) };
            Check("9 copper is short of x5", !MultiAffordable(short1, false, 5));
            Check("a free requirement never stops x5",
                MultiAffordable(new List<CraftNeed> { N("Wood", 0, 0, 0) }, false, 5));
        }

        private static void MultiOneIngredientNeedsOneRequirementForAllFive()
        {
            // 3 crafts from A + 2 from B make 5 single crafts, but no one requirement covers x5.
            var needs = new List<CraftNeed> { N("A", 1, 3, 0), N("B", 1, 2, 0) };
            Check("five single crafts", MaxCrafts(needs, true) == 5);
            Check("but no x5: the game pays it from one requirement", !MultiAffordable(needs, true, 5));
            Check("B alone covering x5 is enough",
                MultiAffordable(new List<CraftNeed> { N("A", 1, 3, 0), N("B", 1, 2, 3) }, true, 5));
        }

        private static void MultiPullsCoverFiveOrNothing()
        {
            var needs = new List<CraftNeed> { N("Copper", 2, 3, 20), N("Tin", 1, 0, 9) };
            var pulls = Pulls(Multiplied(needs, 5), false, 1, out var crafts);
            Check("one x5 planned", crafts == 1);
            Check("copper: 10 needed, 3 carried, pull 7", pulls[0] == 7);
            Check("tin: pull 5", pulls[1] == 5);
            var poor = new List<CraftNeed> { N("Copper", 2, 3, 20), N("Tin", 1, 0, 4) };
            var none = Pulls(Multiplied(poor, 5), false, 1, out var c2);
            Check("4 tin cannot pay x5: nothing planned", c2 == 0 && none[0] == 0 && none[1] == 0);
        }

        private static void Check(string what, bool ok)
        {
            if (ok) return;
            _failed++;
            Console.WriteLine("FAIL: " + what);
        }
    }
}

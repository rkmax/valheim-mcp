using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     craft_options: the new crafts the crafting window the player opened with Use lists, with
    ///     how many of each the inventory plus the containers count_items counts pay for. The list
    ///     is the window's craft tab (<c>InventoryGui.UpdateCraftingPanel</c> / <c>UpdateRecipeList</c>):
    ///     <c>Player.GetAvailableRecipes</c> at the window's station, without upgrade-only recipes,
    ///     none at a station without a craft tab, in the window's sort. A recipe counts only at a
    ///     station level that crafts it (<c>Player.RequiredCraftingStation</c> with the level check),
    ///     and its requirements are those <c>Player.HaveRequirementItems</c> checks there (an
    ///     upgrader resource only at an upgrader). A row's multi says whether one Shift multi-craft
    ///     (<c>m_multiCraftAmount</c> times every requirement, one craft) is paid for. MUST be
    ///     called on the main thread.
    /// </summary>
    internal static class CraftOptions
    {
        public static string Get()
        {
            var p = Player.m_localPlayer;
            if (p == null || ObjectDB.instance == null) return Json.Error("not_in_game");
            var st = WindowStation(p);
            if (st == null) return "{\"ok\":true,\"station\":null,\"recipes\":[]}";

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"station\":{\"prefab\":").Append(Json.Str(Interaction.PrefabOf(st.gameObject)))
                .Append(",\"name\":").Append(Json.Str(StationLoad.Localize(st.m_name)))
                .Append(",\"level\":").Append(Containers.N(st.GetLevel())).Append("},\"recipes\":[");
            var first = true;
            foreach (var row in Rows(p, st))
            {
                if (!first) sb.Append(',');
                first = false;
                var drop = row.Recipe.m_item;
                sb.Append("{\"item\":").Append(Json.Str(drop.name))
                    .Append(",\"recipe\":").Append(Json.Str(row.Recipe.name))
                    .Append(",\"name\":").Append(Json.Str(StationLoad.Localize(drop.m_itemData.m_shared.m_name)))
                    .Append(",\"amount\":").Append(Containers.N(row.Recipe.m_amount))
                    .Append(",\"craftable\":").Append(Containers.N(row.Craftable))
                    .Append(",\"multi\":").Append(row.Multi ? "true" : "false")
                    .Append(",\"food\":").Append(Food(Eaten(drop))).Append('}');
            }
            return sb.Append("]}").ToString();
        }

        // {health, stamina, eitr} of a food (m_food, m_foodStamina, m_foodEitr, rounded), else null.
        private static string Food(ItemDrop.ItemData.SharedData shared)
        {
            if (shared == null) return "null";
            if (shared.m_food <= 0f && shared.m_foodStamina <= 0f && shared.m_foodEitr <= 0f) return "null";
            return "{\"health\":" + Containers.N(RoundInt(shared.m_food)) +
                   ",\"stamina\":" + Containers.N(RoundInt(shared.m_foodStamina)) +
                   ",\"eitr\":" + Containers.N(RoundInt(shared.m_foodEitr)) + "}";
        }

        /// <summary>
        ///     The shared data whose food stats the game's tooltip shows for this output
        ///     (<c>ItemDrop.GetTooltip</c>): its own for a Consumable, else those of its
        ///     <c>m_appendToolTip</c>, the cooked dish of an uncooked item (Oven Pancake Batter shows the
        ///     Oven Pancake's 37/18/105, not its own unused 39/115/0). Null when neither applies.
        /// </summary>
        private static ItemDrop.ItemData.SharedData Eaten(ItemDrop drop)
        {
            var shared = drop.m_itemData.m_shared;
            if (shared.m_itemType == ItemDrop.ItemData.ItemType.Consumable) return shared;
            return shared.m_appendToolTip != null ? shared.m_appendToolTip.m_itemData.m_shared : null;
        }

        private static int RoundInt(float v)
        {
            return (int)Math.Round(v, MidpointRounding.AwayFromZero);
        }

        /// <summary>
        ///     The station whose crafting window is open: the window keeps it as the player's
        ///     current station (<c>CraftingStation.Interact</c>) and <c>Player.UpdateStations</c>
        ///     drops it once the window closes. Null with no window or the plain inventory open.
        /// </summary>
        internal static CraftingStation WindowStation(Player p)
        {
            return InventoryGui.IsVisible() ? p.GetCurrentCraftingStation() : null;
        }

        /// <summary>
        ///     The requirements <c>Player.HaveRequirementItems</c> checks for one craft of the recipe
        ///     at <paramref name="quality" /> with <paramref name="st" /> as the current station, with
        ///     the stock at hand. <paramref name="stored" /> caches container counts per prefab.
        /// </summary>
        internal static List<CraftNeed> Needs(Player p, Recipe recipe, int quality, CraftingStation st,
            List<Container> sources, Dictionary<string, int> stored)
        {
            var needs = new List<CraftNeed>();
            var inv = p.GetInventory();
            foreach (var r in recipe.m_resources)
            {
                if (r.m_resItem == null) continue;
                if (st != null ? st.m_upgrader != r.m_upgraderResource : r.m_upgraderResource) continue;
                var shared = r.m_resItem.m_itemData.m_shared;
                // HaveRequirementItems counts the best single quality of the item.
                var carried = 0;
                for (var q = 1; q <= shared.m_maxQuality; q++) carried = Math.Max(carried, inv.CountItems(shared.m_name, q));
                var prefab = r.m_resItem.gameObject.name;
                if (!stored.TryGetValue(prefab, out var held))
                {
                    held = 0;
                    foreach (var c in sources)
                        if (c != null && c.GetInventory() != null) held += StationLoad.CountOf(c.GetInventory(), prefab);
                    stored[prefab] = held;
                }
                needs.Add(new CraftNeed { Item = prefab, PerCraft = r.GetAmount(quality), Inventory = carried, Containers = held });
            }
            return needs;
        }

        internal static bool NoCost(Player p)
        {
            return p.NoCostCheat() || ZoneSystem.instance.GetGlobalKey(GlobalKeys.NoCraftCost);
        }

        private struct Row
        {
            public Recipe Recipe;
            public int Craftable;
            public bool Multi;          // one Shift multi-craft (m_multiCraftAmount) is paid for
            public bool WindowCanCraft; // the window's own canCraft (inventory only), its first sort key
            public int Index;           // ObjectDB order, a stable last tie-break
        }

        // The window's craft-tab rows with craftable >= 1, in its sort. Caller has the window open on st.
        private static List<Row> Rows(Player p, CraftingStation st)
        {
            var rows = new List<Row>();
            if (!st.m_hasCraftTab) return rows;
            var available = new List<Recipe>();
            p.GetAvailableRecipes(ref available);
            var sources = StationLoad.Sources(p, null);
            var stored = new Dictionary<string, int>(StringComparer.Ordinal);
            var noCost = NoCost(p);
            var globalKey = ZoneSystem.instance.GetGlobalKey(GlobalKeys.NoCraftCost);
            var multiAmount = InventoryGui.instance != null ? InventoryGui.instance.m_multiCraftAmount : 5;
            for (var i = 0; i < available.Count; i++)
            {
                var r = available[i];
                if (r.m_noCraftOnlyUpgrade) continue;
                if (!p.RequiredCraftingStation(r, 1, true)) continue;
                var needs = noCost ? null : Needs(p, r, 1, st, sources, stored);
                var craftable = noCost
                    ? CraftOptionsCore.Unbounded
                    : CraftOptionsCore.MaxCrafts(needs, r.m_requireOnlyOneIngredient);
                if (craftable < 1) continue;
                rows.Add(new Row
                {
                    Recipe = r, Craftable = craftable, Index = i,
                    Multi = noCost || CraftOptionsCore.MultiAffordable(needs, r.m_requireOnlyOneIngredient, multiAmount),
                    WindowCanCraft = p.HaveRequirements(r, false, 1) | globalKey
                });
            }
            Sort(p, rows);
            return rows;
        }

        // InventoryGui.UpdateRecipeList's sort for the player's "sortcraft" key (byLevel only
        // orders upgrade rows, so it never applies to new crafts).
        private static void Sort(Player p, List<Row> rows)
        {
            var method = InventoryGui.SortMethod.Original;
            if (p.TryGetUniqueKeyValue("sortcraft", out var value) &&
                Enum.TryParse<InventoryGui.SortMethod>(value, true, out var parsed))
                method = parsed;
            // A method the switch does not know (Count) leaves the list in recipe order, as built.
            if (method > InventoryGui.SortMethod.Weight) return;
            rows.Sort((a, b) =>
            {
                var c = b.WindowCanCraft.CompareTo(a.WindowCanCraft);
                if (c == 0) c = a.Recipe.m_listSortWeight.CompareTo(b.Recipe.m_listSortWeight);
                var sa = a.Recipe.m_item.m_itemData.m_shared;
                var sb = b.Recipe.m_item.m_itemData.m_shared;
                if (c == 0)
                    switch (method)
                    {
                        case InventoryGui.SortMethod.Original: c = sa.m_name.CompareTo(sb.m_name); break;
                        case InventoryGui.SortMethod.Name: c = ShownName(sa).CompareTo(ShownName(sb)); break;
                        case InventoryGui.SortMethod.Type:
                            c = sa.m_itemType.CompareTo(sb.m_itemType);
                            if (c == 0) c = ShownName(sa).CompareTo(ShownName(sb));
                            break;
                        case InventoryGui.SortMethod.Weight:
                            c = sa.m_weight.CompareTo(sb.m_weight);
                            if (c == 0) c = ShownName(sa).CompareTo(ShownName(sb));
                            break;
                    }
                return c != 0 ? c : a.Index.CompareTo(b.Index);
            });
        }

        private static string ShownName(ItemDrop.ItemData.SharedData shared)
        {
            return StationLoad.Localize(shared.m_name);
        }
    }
}

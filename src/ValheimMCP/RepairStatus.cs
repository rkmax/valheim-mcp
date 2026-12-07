using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     repair_status: for every carried item below full durability, which crafting station repairs
    ///     it, what level that station needs, whether one stands within use distance and where the
    ///     nearest loaded one is (a station whose level is enough is preferred over a closer one that is too low). Read-only; replays the rules behind the inventory window's Repair
    ///     button. MUST be called on the main thread.
    ///
    ///     Engine rules (assembly_valheim):
    ///     worn = <c>Inventory.GetWornItems</c> (m_useDurability and durability below max).
    ///     A station repairs an item when <c>InventoryGui.CanRepair</c> says so: the item's
    ///     m_canBeReparied, the item's recipe from <c>ObjectDB.GetRecipe</c>, a station named by the
    ///     recipe's m_repairStation or m_craftingStation (matched on CraftingStation.m_name), or the
    ///     item's m_worldLevel below Game.m_worldLevel (then any station), and
    ///     <c>Min(CraftingStation.GetLevel(), 4) >= Recipe.m_minStationLevel</c>. The button exists only
    ///     on a station with m_canRepair (<c>InventoryGui.UpdateRepair</c>), is opened within
    ///     <c>CraftingStation.InUseDistance</c> (<c>CraftingStation.Interact</c>) and clicks only when
    ///     <c>CraftingStation.CheckUsable</c> holds (<c>InventoryGui.RepairOneItem</c>).
    ///     Level = <c>CraftingStation.GetLevel</c> = 1 + attached extensions.
    ///     Loaded stations = <c>CraftingStation.m_allStations</c>, the list the engine's own station
    ///     lookups (HaveBuildStationInRange, FindClosestStationInRange) walk.
    ///     The NoCostCheat debug mode (every item repairable anywhere) is not modelled.
    /// </summary>
    internal static class RepairStatus
    {
        public const float NearestRange = 300f;
        private const int MaxStationLevel = 4;

        private static readonly FieldInfo AllStations = AccessTools.Field(typeof(CraftingStation), "m_allStations");
        private static readonly FieldInfo HaveFire = AccessTools.Field(typeof(CraftingStation), "m_haveFire");

        public static string Read(Dictionary<string, object> args)
        {
            var p = Player.m_localPlayer;
            if (p == null || ObjectDB.instance == null) return Json.Error("not_in_game");

            var worn = new List<ItemDrop.ItemData>();
            p.GetInventory().GetWornItems(worn); // Inventory.GetWornItems
            var stations = LoadedStations();
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"worn\":").Append(Containers.N(worn.Count)).Append(",\"items\":[");
            for (var i = 0; i < worn.Count; i++)
            {
                if (i > 0) sb.Append(',');
                AppendItem(sb, worn[i], p, stations);
            }
            return sb.Append("]}").ToString();
        }

        private static void AppendItem(StringBuilder sb, ItemDrop.ItemData item, Player p, List<CraftingStation> stations)
        {
            sb.Append("{\"item\":").Append(Json.Str(Name(item.m_shared.m_name)))
                .Append(",\"prefab\":").Append(Json.Str(Consume.PrefabName(item)))
                .Append(",\"durability\":").Append(Containers.N(item.m_durability))
                .Append(",\"maxDurability\":").Append(Containers.N(item.GetMaxDurability()));

            string reason = null;
            CraftingStation named = null;
            Recipe recipe = null;
            if (!item.m_shared.m_canBeReparied) reason = "the item cannot be repaired (m_canBeReparied is false)";
            else
            {
                recipe = ObjectDB.instance.GetRecipe(item); // ObjectDB.GetRecipe
                if (recipe == null) reason = "the item has no recipe, so no station is tied to it";
                else
                {
                    named = recipe.m_repairStation != null ? recipe.m_repairStation : recipe.m_craftingStation;
                    if (named == null) reason = "the item's recipe names no crafting or repair station";
                }
            }

            if (reason != null)
            {
                sb.Append(",\"repairable\":false,\"reason\":").Append(Json.Str(reason))
                    .Append(",\"station\":null,\"minLevel\":null,\"here\":null,\"nearest\":null}");
                return;
            }

            var pos = p.transform.position;
            CraftingStation here = null, nearest = null;
            float hereD = float.MaxValue, nearD = float.MaxValue;
            bool hereOk = false, nearOk = false;
            foreach (var st in stations)
            {
                if (!Matches(st, recipe, item)) continue;
                var d = Vector3.Distance(st.transform.position, pos);
                var ok = LevelOk(st.GetLevel(), recipe);
                // A station whose level is enough beats one that is closer but too low.
                if (st.InUseDistance(p) && Better(ok, d, hereOk, hereD, here != null)) { here = st; hereD = d; hereOk = ok; }
                if (d <= NearestRange && Better(ok, d, nearOk, nearD, nearest != null)) { nearest = st; nearD = d; nearOk = ok; }
            }

            sb.Append(",\"repairable\":true,\"reason\":null,\"station\":{\"prefab\":")
                .Append(Json.Str(Prefab(named))).Append(",\"name\":").Append(Json.Str(StationName(named)))
                .Append("},\"minLevel\":").Append(Containers.N(recipe.m_minStationLevel))
                .Append(",\"here\":");
            if (here == null) sb.Append("null");
            else
            {
                var level = here.GetLevel();
                sb.Append("{\"id\":").Append(Json.Str(Interaction.IdOf(here.gameObject)))
                    .Append(",\"level\":").Append(Containers.N(level))
                    .Append(",\"levelOk\":").Append(LevelOk(level, recipe) ? "true" : "false")
                    .Append(",\"usable\":").Append(Usable(here, p, out _) ? "true" : "false").Append('}');
            }
            sb.Append(",\"nearest\":");
            if (nearest == null) sb.Append("null");
            else
            {
                var level = nearest.GetLevel();
                var np = nearest.transform.position;
                sb.Append("{\"id\":").Append(Json.Str(Interaction.IdOf(nearest.gameObject)))
                    .Append(",\"name\":").Append(Json.Str(StationName(nearest)))
                    .Append(",\"level\":").Append(Containers.N(level))
                    .Append(",\"levelOk\":").Append(LevelOk(level, recipe) ? "true" : "false")
                    .Append(",\"position\":{\"x\":").Append(Containers.N(np.x)).Append(",\"y\":").Append(Containers.N(np.y))
                    .Append(",\"z\":").Append(Containers.N(np.z)).Append("},\"distance\":").Append(Containers.N(nearD)).Append('}');
            }
            sb.Append('}');
        }

        private static bool Better(bool ok, float d, bool bestOk, float bestD, bool haveBest)
        {
            return !haveBest || (ok != bestOk ? ok : d < bestD);
        }

        // InventoryGui.CanRepair (station part) plus CraftingStation.m_canRepair (InventoryGui.UpdateRepair).
        private static bool Matches(CraftingStation st, Recipe recipe, ItemDrop.ItemData item)
        {
            if (!st.m_canRepair) return false;
            return (recipe.m_repairStation != null && recipe.m_repairStation.m_name == st.m_name) ||
                   (recipe.m_craftingStation != null && recipe.m_craftingStation.m_name == st.m_name) ||
                   item.m_worldLevel < Game.m_worldLevel;
        }

        // InventoryGui.CanRepair: Mathf.Min(station.GetLevel(), 4) >= recipe.m_minStationLevel.
        private static bool LevelOk(int level, Recipe recipe)
        {
            return Mathf.Min(level, MaxStationLevel) >= recipe.m_minStationLevel;
        }

        /// <summary>Started stations with a valid ZDO (<c>CraftingStation.m_allStations</c>), destroyed ones skipped.</summary>
        internal static List<CraftingStation> LoadedStations()
        {
            var list = new List<CraftingStation>();
            if (AllStations?.GetValue(null) is List<CraftingStation> all)
                foreach (var st in all)
                    if (st != null) list.Add(st);
            return list;
        }

        /// <summary>
        ///     Whether <c>CraftingStation.CheckUsable</c> holds (roof, cover, fire; distance is separate in
        ///     the game: <c>InUseDistance</c>). The reason replays CheckUsable's checks in its order with its
        ///     message keys ($msg_stationneedroof, $msg_stationtooexposed, $msg_needfire), localized.
        /// </summary>
        internal static bool Usable(CraftingStation st, Player p, out string reason)
        {
            reason = null;
            if (st.CheckUsable(p, false)) return true;
            if (st.m_craftRequireRoof && !p.NoCostCheat() && st.m_roofCheckPoint != null)
            {
                Cover.GetCoverForPoint(st.m_roofCheckPoint.position, out var cover, out var underRoof);
                if (!underRoof) { reason = Msg("$msg_stationneedroof"); return false; }
                if (cover < 0.7f) { reason = Msg("$msg_stationtooexposed"); return false; }
            }
            if (st.m_craftRequireFire && !p.NoCostCheat() && !(HaveFire?.GetValue(st) is bool fire && fire))
                reason = Msg("$msg_needfire");
            return false;
        }

        internal static string StationName(CraftingStation st)
        {
            return st == null ? null : Localization.instance != null ? Localization.instance.Localize(st.m_name) : st.m_name;
        }

        private static string Msg(string key)
        {
            return Localization.instance != null ? Localization.instance.Localize(key) : key;
        }

        private static string Prefab(CraftingStation st)
        {
            return st == null ? null : st.gameObject.name.Replace("(Clone)", "");
        }

        private static string Name(string shared)
        {
            return Localization.instance != null ? Localization.instance.Localize(shared) : shared;
        }
    }
}

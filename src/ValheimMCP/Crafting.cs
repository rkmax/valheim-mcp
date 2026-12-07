using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     craft / repair_items: the crafting window driven without the window.
    ///
    ///     A station is opened as <c>CraftingStation.Interact</c> opens it (<c>InUseDistance</c>,
    ///     <c>CheckUsable</c>: roof, cover, fire) and made the player's current station with
    ///     <c>Player.SetCraftingStation</c>, as the window keeps it while open. The recipe must be in
    ///     <c>Player.GetAvailableRecipes</c> for that station, the list the window shows. Each craft
    ///     waits the window's progress-bar time (<c>m_craftDuration</c>, shortened by the station's
    ///     skill; the upgrader's own time) and then runs the window's private
    ///     <c>InventoryGui.DoCrafting</c> with its selection fields set to the recipe, the item to
    ///     upgrade and its variant, so requirements, station level, quality, bonus yield, skill gain,
    ///     resource use and stats are the game's. Repair runs the window's private
    ///     <c>RepairOneItem</c> once per worn item, as clicking Repair does. Refused while the human
    ///     has the inventory window open, since both use the same selection.
    ///
    ///     craft also runs while the human has the crafting window of the target station open
    ///     (opened with Use; with no station given, that station is the target): the selection
    ///     fields are swapped only around the one <c>DoCrafting</c> call and restored, and
    ///     <c>DoCrafting</c> refreshes the open window's list itself, as a craft from the window
    ///     does. With pull, the requirements the inventory lacks for the crafts are first moved in
    ///     from the containers count_items counts, exact amounts, nearest container first, as
    ///     load_station pulls (a nested transfer_items job with the transfer radius).
    ///
    ///     multi is the window's Shift craft: <c>m_multiCrafting</c> is set for the one
    ///     <c>DoCrafting</c> call, as <c>OnCraftPressed</c> sets it while AltPlace is held, so
    ///     <c>DoCrafting</c> itself checks, consumes and raises the skill <c>m_multiCraftAmount</c>
    ///     times and gives that many times the recipe's amount; the wait is
    ///     <c>m_multiCraftDuration</c>. Never for upgrades, as <c>OnCraftPressed</c> never sets it then.
    /// </summary>
    internal static partial class Actions
    {
        public const int CraftMaxCount = 20;

        private static readonly MethodInfo GuiDoCrafting = AccessTools.Method(typeof(InventoryGui), "DoCrafting");
        private static readonly MethodInfo GuiRepairOneItem = AccessTools.Method(typeof(InventoryGui), "RepairOneItem");
        private static readonly MethodInfo GuiHaveRepairableItems = AccessTools.Method(typeof(InventoryGui), "HaveRepairableItems");
        private static readonly FieldInfo GuiCraftRecipe = AccessTools.Field(typeof(InventoryGui), "m_craftRecipe");
        private static readonly FieldInfo GuiCraftUpgradeItem = AccessTools.Field(typeof(InventoryGui), "m_craftUpgradeItem");
        private static readonly FieldInfo GuiCraftVariant = AccessTools.Field(typeof(InventoryGui), "m_craftVariant");
        private static readonly FieldInfo GuiMultiCrafting = AccessTools.Field(typeof(InventoryGui), "m_multiCrafting");

        private sealed class CraftJob : Job
        {
            public override bool WatchesInput => true;
            public string StationId;
            public Vector3? StationPoint;
            public string Item;       // null when only RecipeName is given
            public string RecipeName; // the recipe asset (Recipe_Bronze5), else null
            public bool Upgrade;
            public int Variant;
            public int Count;
            public int TimeoutMs;
            public bool Pull;
            public bool Multi;     // one Shift multi-craft instead of Count crafts
            public bool Resolved;
            public CraftingStation Station;
            public Recipe Recipe;
            public int Crafted;    // crafts that went through
            public int Produced;   // units added (bonus yield included)
            public float WaitUntil = -1f;
            public string Result;  // upgrade: success | failed | broke
            public readonly List<string> Messages = new List<string>();
            public string Error;
            public string Body;
            // pull
            public bool PullPlanned;
            public readonly List<KeyValuePair<string, int>> PullQueue = new List<KeyValuePair<string, int>>(); // prefab, units still to pull
            public List<Container> PullSources; // containers holding PullQueue[0]'s item, nearest first
            public int PullSource;
            public bool PullFull;               // the inventory filled up: no more pulls
            public TransferJob Transfer;        // the pull running now
            public readonly List<PulledRow> Pulled = new List<PulledRow>();
        }

        private sealed class PulledRow
        {
            public string Container;
            public string Item;
            public int Amount;
        }

        /// <summary>HTTP-thread side: run a craft job and block until it stops.</summary>
        public static string Craft(string stationId, Vector3? stationPoint, string item, string recipe, bool upgrade, int variant,
            int count, bool pull, bool multi, int timeoutMs)
        {
            var job = new CraftJob
            {
                StationId = stationId, StationPoint = stationPoint, Item = item, RecipeName = recipe, Upgrade = upgrade, Variant = variant,
                Count = multi ? 1 : count, Pull = pull, Multi = multi, TimeoutMs = timeoutMs
            };
            if (!Begin(job)) return Json.Error("busy");
            if (!Await(job, timeoutMs)) return Json.Error("timed out waiting for the game to tick");
            if (job.Error != null)
            {
                // Interaction.Err bodies are one flat object: what was pulled before the refusal goes last.
                if (!job.Pull) return job.Error;
                return job.Error.Substring(0, job.Error.Length - 1) + ",\"pulled\":" + PulledJson(job) + "}";
            }
            return job.Body ?? CraftJson(job, false);
        }

        // Caller holds Gate.
        private static void TickCraft(CraftJob job)
        {
            var p = Player.m_localPlayer;
            if (p == null)
            {
                FailCraft(job, "not_in_game", null);
                return;
            }
            if (p.IsDead())
            {
                FinishCraft(job, "dead");
                return;
            }
            if (job.Clock.ElapsedMilliseconds > job.TimeoutMs)
            {
                FinishCraft(job, "timeout");
                return;
            }
            // The open crafting window of the target station does not stop it; any other window does.
            var window = CraftOptions.WindowStation(p);
            if (InventoryGui.IsVisible() && (window == null || (job.Resolved && window != job.Station)))
            {
                if (!job.Resolved) FailCraft(job, "gui_open", GuiOpenDetail);
                else FinishCraft(job, "gui_open");
                return;
            }
            if (!job.Resolved)
            {
                job.Resolved = true;
                var err = ResolveCraft(job, p, window);
                if (err != null)
                {
                    job.Error = err;
                    Finish(job, err == GuiOpenError ? "gui_open" : "error");
                    return;
                }
            }
            if (job.Station != null && !StationUsable(job.Station, p, out var why))
            {
                if (job.Crafted == 0) FailCraft(job, "station_unusable", why);
                else FinishCraft(job, "station_unusable");
                return;
            }
            if (job.Pull && !TickPull(job, p)) return;

            if (job.WaitUntil < 0f)
            {
                var pre = CraftPrecheck(job, p, out var upgradeItem);
                if (pre != null)
                {
                    if (job.Crafted == 0) job.Error = pre;
                    FinishCraft(job, job.Crafted == 0 ? "error" : "requirements");
                    return;
                }
                job.WaitUntil = Time.time + CraftDuration(job, upgradeItem);
                return;
            }
            if (Time.time < job.WaitUntil) return;
            job.WaitUntil = -1f;
            DoOneCraft(job, p);
            if (job.Stopped != null) return; // DoOneCraft already ended the job
            if (job.Upgrade || job.Crafted >= job.Count) FinishCraft(job, "completed");
        }

        private static bool StationUsable(CraftingStation st, Player p, out string why)
        {
            why = null;
            if (!st.InUseDistance(p))
            {
                // CraftingStation.InUseDistance: straight-line distance, height included, from the
                // player to the station's own transform, under m_useDistance.
                var at = st.transform.position;
                why = Containers.N(Vector3.Distance(p.transform.position, at)) + " m from the station's point (" +
                      Containers.N(at.x) + ", " + Containers.N(at.y) + ", " + Containers.N(at.z) + "), used within " +
                      Containers.N(st.m_useDistance) + " m of it, height included; walk to it first";
                return false;
            }
            Interaction.BeginCapture();
            var ok = st.CheckUsable(p, true);
            var messages = string.Join("; ", new List<string>(MiniJsonStrings(Interaction.EndCapture())));
            if (!ok) why = messages.Length > 0 ? messages : "the station is not usable";
            return ok;
        }

        private const string GuiOpenDetail = "close the inventory window first";
        private static readonly string GuiOpenError = Interaction.Err("gui_open", GuiOpenDetail);

        // window: the station whose crafting window is open, else null. With a window open, a
        // target that is not its station is refused with gui_open, as any open window was before.
        private static string ResolveCraft(CraftJob job, Player p, CraftingStation window)
        {
            if (job.StationId != null || job.StationPoint.HasValue)
            {
                var err = Interaction.Resolve<CraftingStation>(p, job.StationId, job.StationPoint, out var root);
                if (err != null) return window != null ? GuiOpenError : err;
                job.Station = root.GetComponentInChildren<CraftingStation>();
                if (window != null && job.Station != window) return GuiOpenError;
                if (job.Station == null) return Interaction.Err("not_found", Interaction.PrefabOf(root) + " is not a crafting station");
                if (!StationUsable(job.Station, p, out var why)) return Interaction.Err("station_unusable", why);
            }
            else if (window != null)
            {
                job.Station = window;
                if (!StationUsable(job.Station, p, out var why)) return Interaction.Err("station_unusable", why);
            }

            var available = new List<Recipe>();
            WithStation(p, job.Station, () => p.GetAvailableRecipes(ref available));
            var names = new SortedSet<string>(StringComparer.Ordinal);
            var where = job.Station != null ? "at " + Interaction.PrefabOf(job.Station.gameObject) : "without a station";
            if (job.RecipeName != null)
            {
                // The exact recipe, where two share an output (Recipe_Bronze, Recipe_Bronze5).
                foreach (var r in available)
                {
                    names.Add(r.name);
                    if (job.Recipe == null && string.Equals(r.name, job.RecipeName, StringComparison.OrdinalIgnoreCase)) job.Recipe = r;
                }
                if (job.Recipe == null)
                    return Interaction.Err("unknown_recipe", "recipe '" + job.RecipeName + "' is not craftable " + where +
                                                             " for this character (available: " + string.Join(", ", names) + ")");
                if (job.Item != null && !RecipeMatches(job.Recipe, job.Item))
                    return Interaction.Err("unknown_recipe", "recipe '" + job.Recipe.name + "' makes " + job.Recipe.m_item.name +
                                                             ", not '" + job.Item + "'");
                return null;
            }
            foreach (var r in available)
            {
                names.Add(r.m_item.name);
                if (job.Recipe == null && RecipeMatches(r, job.Item)) job.Recipe = r;
            }
            if (job.Recipe == null)
                return Interaction.Err("unknown_recipe", "'" + job.Item + "' is not craftable " +
                                                         (job.Station != null ? "at " + Interaction.PrefabOf(job.Station.gameObject) : "without a station") +
                                                         " for this character (available: " + string.Join(", ", names) + ")");
            return null;
        }

        private static bool RecipeMatches(Recipe r, string query)
        {
            var shared = r.m_item.m_itemData.m_shared;
            if (string.Equals(r.m_item.name, query, StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(shared.m_name, query, StringComparison.OrdinalIgnoreCase)) return true;
            var shown = Localization.instance != null ? Localization.instance.Localize(shared.m_name) : null;
            return shown != null && string.Equals(shown, query, StringComparison.OrdinalIgnoreCase);
        }

        // OnCraftPressed's and DoCrafting's refusals, worded. Error JSON or null.
        private static string CraftPrecheck(CraftJob job, Player p, out ItemDrop.ItemData upgradeItem)
        {
            upgradeItem = null;
            var recipe = job.Recipe;
            var inv = p.GetInventory();
            var upgrader = job.Station != null && job.Station.m_upgrader;
            var quality = 1;
            if (job.Upgrade)
            {
                upgradeItem = LowestQualityCopy(inv, recipe);
                if (upgradeItem == null)
                    return Interaction.Err("no_item", "no " + recipe.m_item.name + " in the inventory to upgrade");
                quality = upgradeItem.m_quality + 1;
                if (quality > recipe.m_item.m_itemData.m_shared.m_maxQuality && !upgrader)
                    return Interaction.Err("max_quality", recipe.m_item.name + " is already at its top quality " + upgradeItem.m_quality);
            }
            var times = MultiTimes(job);
            var have = false;
            WithStation(p, job.Station, () => have = p.HaveRequirements(recipe, false, quality, times));
            if (!have && !ZoneSystem.instance.GetGlobalKey(GlobalKeys.NoCraftCost))
                return Interaction.Err("missing_requirements", "needs " + RequirementText(recipe, quality, job.Station, times) +
                                                               " and a high enough station level");
            if (upgradeItem == null && !inv.CanAddItem(recipe.m_item.gameObject, recipe.m_amount * times))
                return Interaction.Err("inventory_full", null);
            if (upgradeItem != null && upgrader)
            {
                var recover = 0;
                foreach (var r in recipe.m_resources) if (r.m_recover) recover++;
                if (recover + 1 > inv.GetEmptySlots()) return Interaction.Err("inventory_full", "the upgrader needs empty slots");
            }
            return null;
        }

        // DoCrafting's multiplier: m_multiCraftAmount for a multi-craft, else 1.
        private static int MultiTimes(CraftJob job)
        {
            return job.Multi ? InventoryGui.instance.m_multiCraftAmount : 1;
        }

        // The copy an upgrade raises: the lowest-quality one in the inventory.
        private static ItemDrop.ItemData LowestQualityCopy(Inventory inv, Recipe recipe)
        {
            ItemDrop.ItemData lowest = null;
            foreach (var it in inv.GetAllItems())
            {
                if (it.m_shared.m_name != recipe.m_item.m_itemData.m_shared.m_name) continue;
                if (lowest == null || it.m_quality < lowest.m_quality) lowest = it;
            }
            return lowest;
        }

        // ---- pull ----

        // Caller holds Gate. True once the pulls are over (planned, run, or nothing to pull).
        private static bool TickPull(CraftJob job, Player p)
        {
            if (!job.PullPlanned)
            {
                job.PullPlanned = true;
                PlanPull(job, p);
            }
            if (job.Transfer != null)
            {
                var t = job.Transfer;
                TickTransferGuarded(t);
                if (t.Stopped == null) return false;
                job.Transfer = null;
                EndCraftPull(job, t);
                return false;
            }
            while (!job.PullFull && job.PullQueue.Count > 0)
            {
                var item = job.PullQueue[0].Key;
                var left = job.PullQueue[0].Value;
                if (job.PullSources == null)
                {
                    job.PullSources = StationLoad.Sources(p, item);
                    job.PullSource = 0;
                }
                while (left > 0 && job.PullSource < job.PullSources.Count)
                {
                    var c = job.PullSources[job.PullSource];
                    var view = c != null ? Containers.NetView(c) : null;
                    var have = view != null && view.IsValid() ? StationLoad.CountOf(c.GetInventory(), item) : 0;
                    if (have <= 0)
                    {
                        job.PullSource++;
                        continue;
                    }
                    job.Transfer = new TransferJob
                    {
                        FromId = Containers.Id(view.GetZDO()), ToId = PlayerSideId,
                        Items = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { item },
                        Amount = Math.Min(left, have), Mode = "items", TransferRadius = true
                    };
                    return false;
                }
                job.PullQueue.RemoveAt(0);
                job.PullSources = null;
            }
            return true;
        }

        // What the inventory lacks for the job's crafts (or as many as the stock pays for).
        private static void PlanPull(CraftJob job, Player p)
        {
            if (CraftOptions.NoCost(p)) return;
            var quality = 1;
            var count = job.Count;
            if (job.Upgrade)
            {
                var copy = LowestQualityCopy(p.GetInventory(), job.Recipe);
                if (copy == null) return; // CraftPrecheck refuses with no_item
                quality = copy.m_quality + 1;
                count = 1;
            }
            var needs = CraftOptions.Needs(p, job.Recipe, quality, job.Station, StationLoad.Sources(p, null),
                new Dictionary<string, int>(StringComparer.Ordinal));
            // A multi-craft is one craft of every requirement times m_multiCraftAmount: all or nothing.
            if (job.Multi) needs = CraftOptionsCore.Multiplied(needs, MultiTimes(job));
            var pulls = CraftOptionsCore.Pulls(needs, job.Recipe.m_requireOnlyOneIngredient, count, out _);
            for (var i = 0; i < needs.Count; i++)
                if (pulls[i] > 0) job.PullQueue.Add(new KeyValuePair<string, int>(needs[i].Item, pulls[i]));
        }

        // A finished pull: what came over, or why the container was skipped.
        private static void EndCraftPull(CraftJob job, TransferJob t)
        {
            var moved = 0;
            if (t.Body != null && MiniJson.Parse(t.Body) is Dictionary<string, object> body)
            {
                if (body.TryGetValue("moved", out var mo) && mo is List<object> ml)
                    foreach (var m in ml)
                        if (m is Dictionary<string, object> row && row.TryGetValue("amount", out var a) && a is double d)
                            moved += (int)d;
                if (body.TryGetValue("stopped", out var so) && so as string == "target_full") job.PullFull = true;
            }
            var item = job.PullQueue[0].Key;
            if (moved > 0)
            {
                job.Pulled.Add(new PulledRow { Container = t.FromId, Item = item, Amount = moved });
                job.PullQueue[0] = new KeyValuePair<string, int>(item, job.PullQueue[0].Value - moved);
            }
            // A container that failed (in use, no access, ...) or gave what it had is not asked again.
            job.PullSource++;
        }

        private static string PulledJson(CraftJob job)
        {
            var sb = new StringBuilder("[");
            for (var i = 0; i < job.Pulled.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"container\":").Append(Json.Str(job.Pulled[i].Container))
                    .Append(",\"item\":").Append(Json.Str(job.Pulled[i].Item))
                    .Append(",\"amount\":").Append(Containers.N(job.Pulled[i].Amount)).Append('}');
            }
            return sb.Append(']').ToString();
        }

        private static string RequirementText(Recipe recipe, int quality, CraftingStation station, int times)
        {
            var parts = new List<string>();
            foreach (var r in recipe.m_resources)
            {
                if (r.m_resItem == null) continue;
                if (station != null && station.m_upgrader != r.m_upgraderResource) continue;
                var n = r.GetAmount(quality) * times;
                if (n > 0) parts.Add(n + " " + r.m_resItem.name);
            }
            return parts.Count == 0 ? "nothing" : string.Join(", ", parts);
        }

        // The window's progress-bar time for one craft (InventoryGui.UpdateRecipe).
        private static float CraftDuration(CraftJob job, ItemDrop.ItemData upgradeItem)
        {
            var gui = InventoryGui.instance;
            var st = job.Station;
            float t;
            if (st != null && st.m_upgrader && upgradeItem != null)
                t = gui.m_upgraderDuration + (upgradeItem.m_quality + 1) * gui.m_upgraderDurationPerLevel;
            else
                t = job.Multi ? gui.m_multiCraftDuration : gui.m_craftDuration;
            if (st != null && st.m_craftingSkill != Skills.SkillType.None)
                t *= 1f - Player.m_localPlayer.GetSkillFactor(st.m_craftingSkill) * gui.m_craftDurationSkillMaxDecrease;
            return t;
        }

        private static void DoOneCraft(CraftJob job, Player p)
        {
            var precheck = CraftPrecheck(job, p, out var upgradeItem);
            if (precheck != null)
            {
                if (job.Crafted == 0) job.Error = precheck;
                FinishCraft(job, job.Crafted == 0 ? "error" : "requirements");
                return;
            }
            var gui = InventoryGui.instance;
            var shared = job.Recipe.m_item.m_itemData.m_shared;
            var before = p.GetInventory().CountItems(shared.m_name, -1);
            var qualityBefore = upgradeItem?.m_quality ?? 0;
            var cellBefore = upgradeItem != null ? upgradeItem.m_gridPos : default;
            var oldRecipe = GuiCraftRecipe.GetValue(gui);
            var oldUpgrade = GuiCraftUpgradeItem.GetValue(gui);
            var oldVariant = GuiCraftVariant.GetValue(gui);
            var oldMulti = GuiMultiCrafting.GetValue(gui);
            Interaction.BeginCapture();
            try
            {
                GuiCraftRecipe.SetValue(gui, job.Recipe);
                GuiCraftUpgradeItem.SetValue(gui, upgradeItem);
                GuiCraftVariant.SetValue(gui, Mathf.Clamp(job.Variant, 0, Math.Max(0, shared.m_variants - 1)));
                GuiMultiCrafting.SetValue(gui, job.Multi);
                WithStation(p, job.Station, () => GuiDoCrafting.Invoke(gui, new object[] { p }));
            }
            finally
            {
                GuiCraftRecipe.SetValue(gui, oldRecipe);
                GuiCraftUpgradeItem.SetValue(gui, oldUpgrade);
                GuiCraftVariant.SetValue(gui, oldVariant);
                GuiMultiCrafting.SetValue(gui, oldMulti);
                foreach (var m in MiniJsonStrings(Interaction.EndCapture()))
                    if (!job.Messages.Contains(m)) job.Messages.Add(m);
            }

            if (upgradeItem != null)
            {
                // DoCrafting replaced the item; the new copy goes to the same cell.
                ItemDrop.ItemData now = null;
                foreach (var it in p.GetInventory().GetAllItems())
                    if (it.m_shared.m_name == shared.m_name && it.m_gridPos == cellBefore) now = it;
                if (p.GetInventory().ContainsItem(upgradeItem))
                {
                    FinishCraft(job, "not_crafted");
                    return;
                }
                job.Crafted = 1;
                job.Result = now == null ? "broke" : now.m_quality > qualityBefore ? "upgraded" : "failed";
                return;
            }
            var produced = p.GetInventory().CountItems(shared.m_name, -1) - before;
            if (produced <= 0)
            {
                FinishCraft(job, "not_crafted");
                return;
            }
            job.Crafted++;
            job.Produced += produced;
        }

        // The window keeps the station as the player's current one; UpdateStations drops it again
        // on the next frame because no window is open.
        private static void WithStation(Player p, CraftingStation st, Action body)
        {
            var old = p.GetCurrentCraftingStation();
            p.SetCraftingStation(st);
            try { body(); }
            finally { p.SetCraftingStation(old); }
        }

        // ---- repair_items ----

        /// <summary>Main thread: click Repair at a station until nothing is left to repair.</summary>
        public static string RepairItems(string stationId, Vector3? point)
        {
            var p = Player.m_localPlayer;
            if (p == null) return Interaction.Err("not_in_game", null);
            if (InventoryGui.IsVisible()) return Interaction.Err("gui_open", "close the inventory window first");
            var err = Interaction.Resolve<CraftingStation>(p, stationId, point, out var root);
            if (err != null) return err;
            var st = root.GetComponentInChildren<CraftingStation>();
            if (st == null) return Interaction.Err("not_found", Interaction.PrefabOf(root) + " is not a crafting station");
            if (!st.m_canRepair) return Interaction.Err("unsupported", Interaction.PrefabOf(root) + " cannot repair");
            if (!StationUsable(st, p, out var why)) return Interaction.Err("station_unusable", why);

            var gui = InventoryGui.instance;
            var before = new Dictionary<ItemDrop.ItemData, float>();
            foreach (var it in p.GetInventory().GetAllItems())
                if (it.m_shared.m_useDurability) before[it] = it.m_durability;
            var messages = new List<string>();
            var clicks = 0;
            var limited = false; // the click cap ended the loop with items still repairable here
            WithStation(p, st, () =>
            {
                while (clicks < 100 && GuiHaveRepairableItems.Invoke(gui, null) is bool any && any)
                {
                    Interaction.BeginCapture();
                    try { GuiRepairOneItem.Invoke(gui, null); }
                    finally
                    {
                        foreach (var m in MiniJsonStrings(Interaction.EndCapture())) messages.Add(m);
                    }
                    clicks++;
                }
                limited = clicks >= 100 && GuiHaveRepairableItems.Invoke(gui, null) is bool left && left;
            });

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"station\":").Append(Json.Str(Interaction.PrefabOf(root)))
                .Append(ResultState.StopJson(ResultState.RepairItems, limited ? "click_limit" : "completed"))
                .Append(",\"repaired\":[");
            var first = true;
            foreach (var kv in before)
            {
                if (kv.Key.m_durability <= kv.Value) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"prefab\":").Append(Json.Str(Consume.PrefabName(kv.Key)))
                    .Append(",\"from\":").Append(Containers.N(kv.Value))
                    .Append(",\"to\":").Append(Containers.N(kv.Key.m_durability)).Append('}');
            }
            sb.Append("],\"stillWorn\":[");
            first = true;
            foreach (var it in p.GetInventory().GetAllItems())
            {
                if (!it.m_shared.m_useDurability || it.m_durability >= it.GetMaxDurability()) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append(Json.Str(Consume.PrefabName(it)));
            }
            sb.Append("],\"messages\":[");
            for (var i = 0; i < messages.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(Json.Str(messages[i]));
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private static void FailCraft(CraftJob job, string error, string detail)
        {
            job.Error = Interaction.Err(error, detail);
            Finish(job, error);
        }

        private static void FinishCraft(CraftJob job, string reason)
        {
            job.Stopped = reason;
            if (job.Error == null) job.Body = CraftJson(job, true);
            Finish(job, reason);
        }

        private static string CraftJson(CraftJob job, bool live)
        {
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"item\":").Append(Json.Str(live && job.Recipe != null ? job.Recipe.m_item.name : job.Item ?? job.RecipeName))
                .Append(",\"station\":").Append(Json.Str(live && job.Station != null ? Interaction.PrefabOf(job.Station.gameObject) : null))
                .Append(",\"upgrade\":").Append(job.Upgrade ? "true" : "false")
                .Append(",\"requested\":").Append(Containers.N(job.Upgrade ? 1 : job.Count))
                .Append(",\"crafted\":").Append(Containers.N(job.Crafted));
            if (job.Upgrade) sb.Append(",\"result\":").Append(Json.Str(job.Result));
            else sb.Append(",\"produced\":").Append(Containers.N(job.Produced));
            sb.Append(",\"stopped\":").Append(Json.Str(job.Stopped))
                .Append(ResultState.StopJson(ResultState.Craft, job.Stopped))
                .Append(",\"messages\":[");
            for (var i = 0; i < job.Messages.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(Json.Str(job.Messages[i]));
            }
            sb.Append("],\"pulled\":").Append(PulledJson(job));
            sb.Append(",\"elapsedMs\":").Append(job.Clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture)).Append('}');
            return sb.ToString();
        }
    }
}

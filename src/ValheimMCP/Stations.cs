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
    ///     feed_station / collect_station: the Use presses a player makes on a processing station,
    ///     one at a time, through the station's own parts. Smelters, kilns, blast furnaces,
    ///     windmills, spinning wheels and refineries take ore through <c>m_addOreSwitch</c>
    ///     (<c>Switch.UseItem</c> with the named item, else <c>Switch.Interact</c>, which picks the
    ///     first processable item), fuel through <c>m_addWoodSwitch</c> and are emptied through
    ///     <c>m_emptyOreSwitch</c>; fermenters take an item through <c>Fermenter.UseItem</c> and are
    ///     tapped through <c>Fermenter.Interact</c>; cooking stations take raw food through
    ///     <c>UseItem</c> (or their food switch), fuel through <c>m_addFuelSwitch</c>, and give
    ///     back done items through <c>Interact</c>; fires take their fuel item through
    ///     <c>Fireplace.UseItem</c>; beehives and sap collectors are emptied through
    ///     <c>Interact</c>. Each press waits until the station's synced state shows it (queue,
    ///     fuel, slots or level changed) before the next, so a station owned by another player
    ///     never takes more than its own limit, as for a human watching the hover text.
    /// </summary>
    internal static partial class Actions
    {
        public const int StationMaxAmount = 50;
        private const float StationPressIntervalSec = 0.25f;
        private const int StationConfirmMs = 3000;

        private static readonly MethodInfo CookingHaveDoneItem = AccessTools.Method(typeof(CookingStation), "HaveDoneItem");
        private static readonly MethodInfo CookingFreeSlot = AccessTools.Method(typeof(CookingStation), "GetFreeSlot");
        private static readonly MethodInfo BeehiveHoneyLevel = AccessTools.Method(typeof(Beehive), "GetHoneyLevel");
        private static readonly MethodInfo SapLevel = AccessTools.Method(typeof(SapCollector), "GetLevel");
        private static readonly MethodInfo FermenterGetStatus = AccessTools.Method(typeof(Fermenter), "GetStatus");

        // One kind of press on one station: what to use, the synced number that moves when it
        // took, and why the station would refuse the next one.
        private sealed class StationAction
        {
            public string Name;                 // ore | fuel | food | item | empty | tap | take | extract
            public Interactable Part;
            public string FixedItem;            // shared name of the item it must be fed (fuel), or null
            public Func<float> Level;
            public Func<string> Blocked;        // "full", "empty"... or null
            public float Interval = StationPressIntervalSec;
        }

        private sealed class StationJob : Job
        {
            public string Id;
            public Vector3? Point;
            public bool Collect;
            public bool Fuel;
            public string Item;
            public int Amount;
            public int TimeoutMs;
            public bool Resolved;
            public string Error;  // a refusal before the first press: the whole call fails with it
            public string Body;
            public GameObject Root;
            public StationAction Action;
            public int Presses;
            public bool Waiting;
            public float LevelBefore;
            public long PressedAtMs;
            public float LastPress = -10f;
            public readonly List<string> Messages = new List<string>();
            public readonly Dictionary<string, int> Used = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>HTTP-thread side: run feed_station / collect_station and block until it stops.</summary>
        public static string Station(string id, Vector3? point, bool collect, bool fuel, string item, int amount, int timeoutMs)
        {
            var job = new StationJob
            {
                Id = id, Point = point, Collect = collect, Fuel = fuel, Item = item, Amount = amount, TimeoutMs = timeoutMs
            };
            if (!Begin(job)) return Json.Error("busy");
            if (!Await(job, timeoutMs)) return Json.Error("timed out waiting for the game to tick");
            if (job.Error != null) return job.Error;
            // Body is null only when the job was cancelled or detached off the main thread.
            return job.Body ?? StationJson(job, false);
        }

        // Caller holds Gate.
        private static void TickStation(StationJob job)
        {
            var p = Player.m_localPlayer;
            if (p == null)
            {
                FinishStation(job, "not_in_game");
                return;
            }
            var now = job.Clock.ElapsedMilliseconds;
            if (!job.Resolved)
            {
                job.Error = ResolveStation(job, p);
                job.Resolved = true;
                if (job.Error != null)
                {
                    Finish(job, "error");
                    return;
                }
            }
            if (job.Root == null)
            {
                FinishStation(job, "gone");
                return;
            }
            if (now > job.TimeoutMs)
            {
                FinishStation(job, "timeout");
                return;
            }

            var a = job.Action;
            if (job.Waiting)
            {
                if (!Mathf.Approximately(a.Level(), job.LevelBefore))
                {
                    job.Waiting = false;
                    job.Presses++;
                    if (job.Presses >= job.Amount) FinishStation(job, "completed");
                }
                else if (now - job.PressedAtMs > StationConfirmMs)
                {
                    FinishStation(job, "no_change");
                }
                return;
            }

            if (Time.time - job.LastPress < a.Interval) return;
            var guard = Interaction.Guard(p, ((MonoBehaviour)a.Part).gameObject);
            if (guard != null)
            {
                if (guard.Contains("\"busy_player\"")) return; // wait out the attack or dodge
                if (job.Presses == 0) job.Error = guard;
                FinishStation(job, job.Presses == 0 ? "error" : "out_of_reach");
                return;
            }
            var blocked = a.Blocked?.Invoke();
            if (blocked != null)
            {
                FinishStation(job, blocked);
                return;
            }

            ItemDrop.ItemData item = null;
            var wanted = a.FixedItem ?? (job.Collect ? null : job.Item);
            if (wanted != null)
            {
                foreach (var it in p.GetInventory().GetAllItems())
                    if (a.FixedItem != null ? it.m_shared.m_name == a.FixedItem : Consume.Matches(it, wanted))
                    {
                        item = it;
                        break;
                    }
                if (item == null)
                {
                    FinishStation(job, "out_of_items");
                    return;
                }
            }

            var counts = job.Collect ? null : InventoryCounts(p.GetInventory());
            job.LevelBefore = a.Level();
            Interaction.BeginCapture();
            bool accepted;
            try
            {
                accepted = item != null ? Interaction.UseItemOn(p, a.Part, item) : Interaction.Use(p, a.Part, false, false);
            }
            finally
            {
                foreach (var m in MiniJsonStrings(Interaction.EndCapture()))
                    if (!job.Messages.Contains(m)) job.Messages.Add(m);
            }
            job.LastPress = Time.time;
            if (!accepted)
            {
                FinishStation(job, "refused");
                return;
            }
            if (counts != null)
            {
                var after = InventoryCounts(p.GetInventory());
                foreach (var kv in counts)
                {
                    var used = kv.Value - (after.TryGetValue(kv.Key, out var n) ? n : 0);
                    if (used > 0) job.Used[kv.Key] = (job.Used.TryGetValue(kv.Key, out var u) ? u : 0) + used;
                }
            }
            job.Waiting = true;
            job.PressedAtMs = now;
        }

        // Pick the station and the press the call asks for. Returns an error JSON or null.
        private static string ResolveStation(StationJob job, Player p)
        {
            var err = Interaction.Resolve<Interactable>(p, job.Id, job.Point, out var root);
            if (err != null) return err;
            job.Root = root;
            var view = root.GetComponentInParent<ZNetView>();
            var zdo = view.GetZDO();
            StationAction a = null;

            if (root.GetComponent<Smelter>() is Smelter sm)
            {
                if (job.Collect)
                    a = new StationAction
                    {
                        Name = "empty", Part = sm.m_emptyOreSwitch, Level = () => zdo.GetInt(ZDOVars.s_spawnAmount),
                        Blocked = () => zdo.GetInt(ZDOVars.s_spawnAmount) <= 0 ? "nothing_ready" : null
                    };
                else if (job.Fuel)
                    a = new StationAction
                    {
                        Name = "fuel", Part = sm.m_addWoodSwitch, FixedItem = sm.m_fuelItem?.m_itemData.m_shared.m_name,
                        Level = () => zdo.GetFloat(ZDOVars.s_fuel),
                        Blocked = () => zdo.GetFloat(ZDOVars.s_fuel) > sm.m_maxFuel - 1 ? "full" : null
                    };
                else
                    a = new StationAction
                    {
                        Name = "ore", Part = sm.m_addOreSwitch, Level = () => zdo.GetInt(ZDOVars.s_queued),
                        Blocked = () => zdo.GetInt(ZDOVars.s_queued) >= sm.m_maxOre ? "full" : null
                    };
                if (a.Part == null) return Interaction.Err("unsupported", PrefabName(root) + " has no " + a.Name + " input");
                var sw = (Switch)a.Part;
                if (sw.m_holdRepeatInterval > a.Interval) a.Interval = sw.m_holdRepeatInterval;
            }
            else if (root.GetComponent<Fermenter>() is Fermenter fe)
            {
                Func<string> status = () => FermenterGetStatus?.Invoke(fe, null)?.ToString();
                a = job.Collect
                    ? new StationAction
                    {
                        Name = "tap", Part = fe, Level = () => zdo.GetInt(ZDOVars.s_content),
                        Blocked = () => status() != "Ready" ? "nothing_ready" : null
                    }
                    : new StationAction
                    {
                        Name = "item", Part = fe, Level = () => zdo.GetInt(ZDOVars.s_content),
                        Blocked = () => status() != "Empty" ? "full" : null
                    };
                // Fermenter.Interact on an empty barrel adds the first processable item it finds.
            }
            else if (root.GetComponent<CookingStation>() is CookingStation cs)
            {
                Interactable food = cs.m_addFoodSwitch != null ? (Interactable)cs.m_addFoodSwitch : cs;
                Func<float> occupied = () =>
                {
                    var n = 0;
                    for (var i = 0; i < cs.m_slots.Length; i++)
                        if (!string.IsNullOrEmpty(zdo.GetString("slot" + i))) n++;
                    return n;
                };
                if (job.Collect)
                    a = new StationAction
                    {
                        Name = "take", Part = food, Level = occupied,
                        Blocked = () => CookingHaveDoneItem?.Invoke(cs, null) is bool d && d ? null : "nothing_ready"
                    };
                else if (job.Fuel)
                {
                    if (!cs.m_useFuel || cs.m_addFuelSwitch == null)
                        return Interaction.Err("unsupported", PrefabName(root) + " takes no fuel");
                    a = new StationAction
                    {
                        Name = "fuel", Part = cs.m_addFuelSwitch, FixedItem = cs.m_fuelItem?.m_itemData.m_shared.m_name,
                        Level = () => zdo.GetFloat(ZDOVars.s_fuel),
                        Blocked = () => zdo.GetFloat(ZDOVars.s_fuel) > cs.m_maxFuel - 1 ? "full" : null
                    };
                }
                else
                    a = new StationAction
                    {
                        Name = "food", Part = food, Level = occupied,
                        // Interact on a station holding a done item takes it instead of adding food.
                        Blocked = () => CookingFreeSlot?.Invoke(cs, null) is int s && s < 0 ? "full"
                            : job.Item == null && CookingHaveDoneItem?.Invoke(cs, null) is bool d && d ? "item_ready" : null
                    };
            }
            else if (root.GetComponent<Fireplace>() is Fireplace fp)
            {
                if (job.Collect) return Interaction.Err("unsupported", "fires give nothing back; use feed_station");
                if (fp.m_infiniteFuel || !fp.m_canRefill) return Interaction.Err("unsupported", PrefabName(root) + " takes no fuel");
                a = new StationAction
                {
                    Name = "fuel", Part = fp, FixedItem = fp.m_fuelItem?.m_itemData.m_shared.m_name,
                    Level = () => zdo.GetFloat(ZDOVars.s_fuel),
                    Blocked = () => Mathf.CeilToInt(zdo.GetFloat(ZDOVars.s_fuel)) >= fp.m_maxFuel ? "full" : null
                };
            }
            else if (root.GetComponent<Beehive>() is Beehive bh)
            {
                if (!job.Collect) return Interaction.Err("unsupported", "beehives take nothing; use collect_station");
                a = new StationAction
                {
                    Name = "extract", Part = bh, Level = () => zdo.GetInt(ZDOVars.s_level),
                    Blocked = () => BeehiveHoneyLevel?.Invoke(bh, null) is int h && h > 0 ? null : "nothing_ready"
                };
            }
            else if (root.GetComponent<SapCollector>() is SapCollector sc)
            {
                if (!job.Collect) return Interaction.Err("unsupported", "sap collectors take nothing; use collect_station");
                a = new StationAction
                {
                    Name = "extract", Part = sc, Level = () => zdo.GetInt(ZDOVars.s_level),
                    Blocked = () => SapLevel?.Invoke(sc, null) is int l && l > 0 ? null : "nothing_ready"
                };
            }
            else
            {
                return Interaction.Err("unsupported", PrefabName(root) +
                                                      " is not a smelter, kiln, fermenter, cooking station, fire, beehive or sap collector");
            }

            if (a.FixedItem == null && job.Fuel && !job.Collect)
                return Interaction.Err("unsupported", PrefabName(root) + " has no fuel item");
            if (a.FixedItem != null && job.Item != null)
                return Interaction.Err("bad_item", "this input only takes its fuel item; drop 'item' or 'fuel'");
            // Collecting repeats until nothing is ready; one smelter empty takes the whole output.
            if (job.Collect) job.Amount = a.Name == "take" ? CookingSlots(root) : 1;
            job.Action = a;
            return null;
        }

        private static int CookingSlots(GameObject root)
        {
            var cs = root.GetComponent<CookingStation>();
            return cs != null ? Math.Max(1, cs.m_slots.Length) : 1;
        }

        private static string PrefabName(GameObject go)
        {
            return Interaction.PrefabOf(go);
        }

        private static Dictionary<string, int> InventoryCounts(Inventory inv)
        {
            var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in inv.GetAllItems())
            {
                var k = Consume.PrefabName(it);
                d[k] = (d.TryGetValue(k, out var n) ? n : 0) + it.m_stack;
            }
            return d;
        }

        private static IEnumerable<string> MiniJsonStrings(string jsonArray)
        {
            if (MiniJson.Parse(jsonArray) is List<object> l)
                foreach (var o in l)
                    if (o is string s)
                        yield return s;
        }

        // "nothing_ready" / "full" after some presses is a normal end, not a failure.
        private static void FinishStation(StationJob job, string reason)
        {
            if (job.Presses > 0 && (reason == "nothing_ready" || reason == "full" || reason == "item_ready" ||
                                 reason == "out_of_items"))
                reason = reason == "nothing_ready" ? "completed" : reason;
            job.Stopped = reason;
            job.Body = StationJson(job, true);
            Finish(job, reason);
        }

        // live: on the main thread, so the station itself can be read.
        private static string StationJson(StationJob job, bool live)
        {
            live = live && job.Root != null;
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"id\":").Append(Json.Str(live ? Interaction.IdOf(job.Root) : job.Id))
                .Append(",\"prefab\":").Append(Json.Str(live ? PrefabName(job.Root) : null))
                .Append(",\"action\":").Append(Json.Str(job.Action?.Name))
                .Append(",\"requested\":").Append(Containers.N(job.Amount))
                .Append(",\"done\":").Append(Containers.N(job.Presses))
                .Append(",\"stopped\":").Append(Json.Str(job.Stopped))
                .Append(ResultState.StopJson(job.Collect ? ResultState.CollectStation : ResultState.FeedStation, job.Stopped))
                .Append(",\"used\":[");
            var first = true;
            foreach (var kv in job.Used)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"prefab\":").Append(Json.Str(kv.Key)).Append(",\"amount\":").Append(Containers.N(kv.Value)).Append('}');
            }
            sb.Append("],\"messages\":[");
            for (var i = 0; i < job.Messages.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(Json.Str(job.Messages[i]));
            }
            sb.Append(']');
            if (live)
            {
                var view = job.Root.GetComponentInParent<ZNetView>();
                if (view != null && view.IsValid()) sb.Append(NearbyState.Station(job.Root, view.GetZDO()));
            }
            sb.Append(",\"elapsedMs\":").Append(job.Clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture)).Append('}');
            return sb.ToString();
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     store_targets: where each storable item in the player's inventory would go. Storable =
    ///     ItemType Material or Trophy, or a Consumable that no recipe, cooking station or fermenter
    ///     produces (raw berries, honey, mushrooms, vegetables; never a quest item); equipment,
    ///     ammo, prepared food, meads, potions and Misc items no recipe or piece consumes (keys) stay. Candidates are loaded placed piece containers (chests, barrels) within
    ///     <see cref="Containers.MaxTransferDistance" /> the player may open; carts, tombstones,
    ///     ship holds, the obliterator and dungeon chests are left out. The target is the nearest
    ///     container that already holds the item and has room, then the next holder; only when no
    ///     candidate holds it, the nearest one whose label sign (as get_containers reads it) names
    ///     the item's in-game name and has room. A holder always wins over a sign: hub signs can
    ///     belong to the row below. MUST be called on the main thread.
    /// </summary>
    internal static class Storage
    {
        internal sealed class Candidate
        {
            public Container Container;
            public string Id;
            public string Prefab;
            public string Sign; // tags stripped, or null
            public float Distance;
        }

        public static string StoreTargets()
        {
            var p = Player.m_localPlayer;
            if (p == null || ObjectDB.instance == null || Game.instance == null) return Json.Error("not_in_game");
            var candidates = Candidates(p);
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"radius\":").Append(Containers.N(Containers.MaxTransferDistance)).Append(",\"items\":[");
            var first = true;
            foreach (var row in Carried(p.GetInventory(), null))
            {
                if (!first) sb.Append(',');
                first = false;
                var targets = TargetsFor(candidates, row.Key, NameOf(row.Value[0]));
                Candidate target = null;
                foreach (var t in targets)
                    if (Room(t.Container.GetInventory(), row.Value[0]) > 0)
                    {
                        target = t;
                        break;
                    }
                var amount = 0;
                foreach (var it in row.Value) amount += it.m_stack;
                sb.Append("{\"item\":").Append(Json.Str(row.Key))
                    .Append(",\"name\":").Append(Json.Str(NameOf(row.Value[0])))
                    .Append(",\"amount\":").Append(Containers.N(amount))
                    .Append(",\"target\":");
                if (target == null)
                    sb.Append("null,\"room\":").Append(targets.Count == 0 ? "null" : "0")
                        .Append(",\"reason\":").Append(Json.Str(targets.Count == 0 ? "no_container" : "full"));
                else
                    sb.Append("{\"id\":").Append(Json.Str(target.Id))
                        .Append(",\"prefab\":").Append(Json.Str(target.Prefab))
                        .Append(",\"sign\":").Append(Json.Str(target.Sign)).Append("},\"room\":")
                        .Append(Containers.N(Room(target.Container.GetInventory(), row.Value[0])));
                sb.Append('}');
            }
            return sb.Append("]}").ToString();
        }

        internal static bool Storable(ItemDrop.ItemData item)
        {
            var t = item.m_shared.m_itemType;
            if (item.m_shared.m_questItem) return false;
            if (t == ItemDrop.ItemData.ItemType.Material || t == ItemDrop.ItemData.ItemType.Trophy) return true;
            if (t == ItemDrop.ItemData.ItemType.Misc)
            {
                // Keys are Misc too: only a Misc item some recipe or piece consumes is stored.
                var ingredients = Ingredients();
                return ingredients != null && ingredients.Contains(item.m_shared.m_name);
            }
            if (t != ItemDrop.ItemData.ItemType.Consumable) return false;
            var prepared = Prepared();
            return prepared != null && !prepared.Contains(item.m_shared.m_name);
        }

        private static ObjectDB _preparedDb;
        private static HashSet<string> _prepared;

        /// <summary>
        ///     m_name of every item the game makes: the output of an enabled Recipe, or the m_to of a
        ///     CookingStation or Fermenter conversion on any piece prefab. Cached per ObjectDB; while
        ///     ZNetScene is not loaded this returns null, not cached, and Storable refuses every consumable.
        /// </summary>
        private static HashSet<string> Prepared()
        {
            var db = ObjectDB.instance;
            if (_prepared != null && _preparedDb == db) return _prepared;
            var set = new HashSet<string>();
            var scene = ZNetScene.instance;
            if (db == null || scene == null) return null;
            foreach (var r in db.m_recipes)
                if (r != null && r.m_enabled && r.m_item != null) set.Add(r.m_item.m_itemData.m_shared.m_name);
            foreach (var prefab in scene.m_prefabs)
            {
                if (prefab == null) continue;
                var cook = prefab.GetComponent<CookingStation>();
                if (cook != null)
                    foreach (var c in cook.m_conversion)
                        if (c.m_to != null) set.Add(c.m_to.m_itemData.m_shared.m_name);
                var ferm = prefab.GetComponent<Fermenter>();
                if (ferm != null)
                    foreach (var c in ferm.m_conversion)
                        if (c.m_to != null) set.Add(c.m_to.m_itemData.m_shared.m_name);
            }
            _preparedDb = db;
            _prepared = set;
            return set;
        }

        private static ObjectDB _ingredientsDb;
        private static HashSet<string> _ingredients;

        /// <summary>
        ///     m_name of every item an enabled Recipe or a buildable Piece consumes. Cached per
        ///     ObjectDB; while ZNetScene is not loaded this returns null, not cached, and Storable
        ///     refuses every Misc item.
        /// </summary>
        private static HashSet<string> Ingredients()
        {
            var db = ObjectDB.instance;
            if (_ingredients != null && _ingredientsDb == db) return _ingredients;
            var scene = ZNetScene.instance;
            if (db == null || scene == null) return null;
            var set = new HashSet<string>();
            foreach (var r in db.m_recipes)
                if (r != null && r.m_enabled && r.m_resources != null)
                    foreach (var req in r.m_resources)
                        if (req != null && req.m_resItem != null) set.Add(req.m_resItem.m_itemData.m_shared.m_name);
            foreach (var prefab in scene.m_prefabs)
            {
                var piece = prefab != null ? prefab.GetComponent<Piece>() : null;
                if (piece == null || piece.m_resources == null) continue;
                foreach (var req in piece.m_resources)
                    if (req != null && req.m_resItem != null) set.Add(req.m_resItem.m_itemData.m_shared.m_name);
            }
            _ingredientsDb = db;
            _ingredients = set;
            return set;
        }

        internal static string NameOf(ItemDrop.ItemData item)
        {
            return StationLoad.Localize(item.m_shared.m_name);
        }

        /// <summary>
        ///     The storable stacks of the inventory grouped by prefab, in order of each prefab's
        ///     first slot (row-major); with <paramref name="only" />, just those prefabs.
        /// </summary>
        internal static List<KeyValuePair<string, List<ItemDrop.ItemData>>> Carried(Inventory inv, HashSet<string> only)
        {
            var list = new List<KeyValuePair<string, List<ItemDrop.ItemData>>>();
            var index = new Dictionary<string, int>();
            foreach (var it in inv.GetAllItemsInGridOrder())
            {
                if (!Storable(it)) continue;
                var prefab = Containers.ItemPrefab(it);
                if (only != null && !only.Contains(prefab)) continue;
                if (!index.TryGetValue(prefab, out var i))
                {
                    index[prefab] = i = list.Count;
                    list.Add(new KeyValuePair<string, List<ItemDrop.ItemData>>(prefab, new List<ItemDrop.ItemData>()));
                }
                list[i].Value.Add(it);
            }
            return list;
        }

        /// <summary>Placed piece containers in the transfer radius the player may open, nearest first.</summary>
        internal static List<Candidate> Candidates(Player p)
        {
            var origin = p.transform.position;
            var playerId = Game.instance.GetPlayerProfile().GetPlayerID();
            var signs = Containers.LoadedSigns();
            var list = new List<Candidate>();
            foreach (var c in UnityEngine.Object.FindObjectsByType<Container>(FindObjectsSortMode.None))
            {
                var view = Containers.NetView(c);
                if (view == null || !view.IsValid() || c.GetInventory() == null) continue;
                // A chest or barrel carries its Piece on the container's own object; a cart, a ship
                // hold and the obliterator keep theirs on a parent, a dungeon chest has none.
                if (c.m_wagon != null || c.GetComponent<Piece>() == null || c.GetComponent<TombStone>() != null ||
                    c.GetComponentInParent<Incinerator>() != null) continue;
                var dist = Vector3.Distance(origin, c.transform.position);
                if (dist > Containers.MaxTransferDistance || !Containers.HasAccess(c, playerId)) continue;
                var sign = Containers.NearestSign(signs, c.transform.position);
                list.Add(new Candidate
                {
                    Container = c, Id = Containers.Id(view.GetZDO()),
                    Prefab = Containers.PrefabName(view.GetZDO(), view.gameObject),
                    Sign = sign != null ? Containers.RichTextTag.Replace(sign, "").Trim() : null,
                    Distance = dist
                });
            }
            list.Sort((a, b) => a.Distance.CompareTo(b.Distance));
            return list;
        }

        /// <summary>
        ///     The containers an item may go to, nearest first: those holding it, or when none
        ///     does, those whose sign names it. Room is not checked here.
        /// </summary>
        internal static List<Candidate> TargetsFor(List<Candidate> candidates, string prefab, string name)
        {
            var holders = candidates.FindAll(c => StationLoad.CountOf(c.Container.GetInventory(), prefab) > 0);
            return holders.Count > 0 ? holders : candidates.FindAll(c => SignNames(c.Sign, name));
        }

        /// <summary>
        ///     Units of the item the inventory can still take, as <c>Inventory.CanAddItem</c> counts
        ///     them: free space on same-name stacks plus every empty slot at a full stack.
        /// </summary>
        internal static int Room(Inventory inv, ItemDrop.ItemData item)
        {
            return inv.FindFreeStackSpace(item.m_shared.m_name, item.m_worldLevel) +
                   inv.GetEmptySlots() * item.m_shared.m_maxStackSize;
        }

        /// <summary>
        ///     Does the sign name the item as a whole segment? Case-insensitive; a segment ends at
        ///     the text's edge or at any character other than a letter, digit, apostrophe or space
        ///     ("SAP/VINEBERRY CLUSTER", "COPPER ORE - COPPER SCRAP", "HARVEST\nCARROT-TURNIP"),
        ///     so "Copper" does not match "COPPER ORE".
        /// </summary>
        internal static bool SignNames(string sign, string name)
        {
            if (string.IsNullOrEmpty(sign) || string.IsNullOrEmpty(name)) return false;
            var text = Squash(sign);
            var n = Squash(name);
            if (n.Length == 0) return false;
            for (var i = text.IndexOf(n, StringComparison.OrdinalIgnoreCase); i >= 0;
                 i = text.IndexOf(n, i + 1, StringComparison.OrdinalIgnoreCase))
                if (SegmentEdge(text, i - 1, -1) && SegmentEdge(text, i + n.Length, 1))
                    return true;
            return false;
        }

        private static bool SegmentEdge(string text, int j, int step)
        {
            while (j >= 0 && j < text.Length && text[j] == ' ') j += step;
            if (j < 0 || j >= text.Length) return true;
            var ch = text[j];
            return !char.IsLetterOrDigit(ch) && ch != '\'';
        }

        // Runs of spaces and tabs as one space; line breaks are kept (they separate segments).
        private static string Squash(string s)
        {
            var sb = new StringBuilder(s.Length);
            var space = false;
            foreach (var ch in s)
            {
                if (ch == ' ' || ch == '\t')
                {
                    space = true;
                    continue;
                }
                if (space && sb.Length > 0) sb.Append(' ');
                space = false;
                sb.Append(ch);
            }
            return sb.ToString();
        }
    }

    /// <summary>
    ///     store_items: a job in the shared action slot that moves every stack of each requested
    ///     storable item (or of all of them) from the player's inventory into its target
    ///     containers, chosen by the store_targets rule. Each move is a nested transfer_items job
    ///     from "player" to the container with the transfer radius in place of the interaction
    ///     reach (the path load_station pulls through, in the other direction), so ownership,
    ///     locks and the in-use refusal are transfer_items' own. A container that fills up, is in
    ///     use or cannot be opened passes the rest to the next candidate; what no candidate takes
    ///     stays in the inventory and is reported.
    /// </summary>
    internal static partial class Actions
    {
        public const int StoreTimeoutMs = 60000;

        private sealed class StorePlan
        {
            public string Item;
            public string Name;
            public List<Storage.Candidate> Targets;
            public int Next;
            public bool Full;  // a candidate had no room or filled up
            public bool InUse; // a candidate was in use or its owner did not hand it over
            public string Fail; // first other transfer failure, as "<error> (<id>): <detail>"
            public readonly List<KeyValuePair<Storage.Candidate, int>> Moved = new List<KeyValuePair<Storage.Candidate, int>>();
            public int Kept = -1; // set when the item is done: what stayed in the inventory
            public string KeptReason;
        }

        private sealed class StoreJob : Job
        {
            public bool All;
            public List<string> Requested;
            public bool Resolved;
            public string Error; // the whole call fails with this body
            public string Body;
            public List<StorePlan> Plans;
            public int Index;
            public TransferJob Transfer;
            public Storage.Candidate TransferTarget;
        }

        /// <summary>HTTP-thread side: run store_items and block until it stops.</summary>
        public static string StoreItems(List<string> items, bool all)
        {
            var job = new StoreJob { All = all, Requested = items };
            if (!Begin(job)) return StoreError("busy", "Busy with another action", null);
            if (!Await(job, StoreTimeoutMs)) return StoreError("not_in_game", "Game is not running", "the game did not tick");
            if (job.Error != null) return job.Error;
            // Body is null only when the job was cancelled or detached off the main thread.
            return job.Body ?? StoreJson(job, "Cancelled");
        }

        // A store_items job's nested transfer counts as the live transfer (its open answers and locks).
        private static bool IsStoreTransfer(TransferJob t)
        {
            return _current is StoreJob store && store.Transfer == t;
        }

        // Caller holds Gate.
        private static void TickStore(StoreJob job)
        {
            var p = Player.m_localPlayer;
            if (p == null || Game.instance == null)
            {
                job.Error = StoreError("not_in_game", "Not in game", null);
                Finish(job, "not_in_game");
                return;
            }
            if (!job.Resolved)
            {
                job.Resolved = true;
                job.Error = ResolveStore(job, p);
                if (job.Error != null)
                {
                    Finish(job, MiniJson.Parse(job.Error) is Dictionary<string, object> e && e["error"] is string code ? code : "error");
                    return;
                }
            }
            if (job.Clock.ElapsedMilliseconds > StoreTimeoutMs)
            {
                StopStore(job, "timeout");
                return;
            }

            if (job.Transfer != null)
            {
                var t = job.Transfer;
                TickTransferGuarded(t);
                if (t.Stopped == null) return;
                job.Transfer = null;
                EndStoreTransfer(job.Plans[job.Index], job.TransferTarget, t);
                return;
            }

            // Skip candidates without room in this frame; start at most one transfer per tick.
            while (job.Index < job.Plans.Count)
            {
                var plan = job.Plans[job.Index];
                var carried = Carried(p.GetInventory(), plan.Item, out var sample);
                if (carried > 0 && plan.Next < plan.Targets.Count)
                {
                    var c = plan.Targets[plan.Next];
                    var view = Containers.NetView(c.Container);
                    if (view == null || !view.IsValid() || c.Container.GetInventory() == null)
                    {
                        if (plan.Fail == null) plan.Fail = "not_loaded (" + c.Id + ")";
                        plan.Next++;
                        continue;
                    }
                    if (Storage.Room(c.Container.GetInventory(), sample) <= 0)
                    {
                        plan.Full = true;
                        plan.Next++;
                        continue;
                    }
                    job.TransferTarget = c;
                    job.Transfer = new TransferJob
                    {
                        FromId = PlayerSideId, ToId = c.Id,
                        Items = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { plan.Item },
                        Amount = 0, Mode = "items", TransferRadius = true
                    };
                    return;
                }
                plan.Kept = carried;
                if (carried > 0)
                    plan.KeptReason = plan.Targets.Count == 0 ? "no_container"
                        : plan.InUse ? "in_use"
                        : plan.Full ? "full"
                        : "error";
                job.Index++;
            }
            StopStore(job, null);
        }

        private static int Carried(Inventory inv, string prefab, out ItemDrop.ItemData sample)
        {
            sample = null;
            var n = 0;
            foreach (var it in inv.GetAllItems())
            {
                if (Containers.ItemPrefab(it) != prefab || !Storage.Storable(it)) continue;
                if (sample == null) sample = it;
                n += it.m_stack;
            }
            return n;
        }

        private static void EndStoreTransfer(StorePlan plan, Storage.Candidate target, TransferJob t)
        {
            plan.Next++;
            if (t.Body != null && MiniJson.Parse(t.Body) is Dictionary<string, object> body)
            {
                var moved = 0;
                if (body.TryGetValue("moved", out var mo) && mo is List<object> ml)
                    foreach (var m in ml)
                        if (m is Dictionary<string, object> row && row.TryGetValue("amount", out var a) && a is double d)
                            moved += (int)d;
                if (body.TryGetValue("stopped", out var so) && so as string == "target_full") plan.Full = true;
                if (moved > 0) plan.Moved.Add(new KeyValuePair<Storage.Candidate, int>(target, moved));
                return;
            }
            if (t.Error == "in_use" || t.Error == "no_ownership") plan.InUse = true;
            else if (plan.Fail == null && t.Error != null)
                plan.Fail = t.Error + " (" + t.ToId + ")" + (string.IsNullOrEmpty(t.Detail) ? "" : ": " + t.Detail);
        }

        // The requested items, checked, with their targets. Error JSON or null.
        private static string ResolveStore(StoreJob job, Player p)
        {
            HashSet<string> only = null;
            if (!job.All)
            {
                only = new HashSet<string>();
                foreach (var requested in job.Requested)
                {
                    var drop = StationLoad.ItemDropOf(requested);
                    if (drop == null) return StoreError("unknown_item", "Unknown item", requested + " is not an item prefab id");
                    if (!Storage.Storable(drop.m_itemData))
                        return StoreError("not_storable", StationLoad.Localize(drop.m_itemData.m_shared.m_name) + " is not stored",
                            requested + " is " + drop.m_itemData.m_shared.m_itemType + (drop.m_itemData.m_shared.m_questItem ? " (quest item)" : "") +
                            "; only Material, Trophy and raw (unprepared) Consumable items are stored");
                    only.Add(drop.gameObject.name);
                }
            }
            var candidates = Storage.Candidates(p);
            job.Plans = new List<StorePlan>();
            foreach (var row in Storage.Carried(p.GetInventory(), only))
            {
                var name = Storage.NameOf(row.Value[0]);
                job.Plans.Add(new StorePlan
                {
                    Item = row.Key, Name = name,
                    Targets = Storage.TargetsFor(candidates, row.Key, name)
                });
            }
            return null;
        }

        // Caller holds Gate, main thread. stopped null = decide from the results.
        private static void StopStore(StoreJob job, string stopped)
        {
            if (stopped == null)
            {
                var stored = 0;
                var kept = 0;
                foreach (var plan in job.Plans)
                {
                    foreach (var m in plan.Moved) stored += m.Value;
                    if (plan.Kept > 0) kept += plan.Kept;
                }
                stopped = kept > 0 ? "partial" : stored > 0 ? "completed" : "nothing_to_store";
            }
            job.Stopped = stopped;
            job.Body = StoreJson(job, StoreMessage(job, stopped));
            Finish(job, stopped);
        }

        private static string StoreMessage(StoreJob job, string stopped)
        {
            var stored = 0;
            var kept = 0;
            var storedItems = 0;
            StorePlan firstKept = null;
            foreach (var plan in job.Plans)
            {
                var n = 0;
                foreach (var m in plan.Moved) n += m.Value;
                stored += n;
                if (n > 0) storedItems++;
                if (plan.Kept > 0)
                {
                    kept += plan.Kept;
                    if (firstKept == null) firstKept = plan;
                }
            }
            switch (stopped)
            {
                case "nothing_to_store": return "Nothing to store";
                case "timeout": return "Timed out, stored " + stored;
                case "cancelled": return "Cancelled, stored " + stored;
                case "completed":
                    return storedItems == 1 ? "Stored " + stored + " " + job.Plans.Find(pl => pl.Moved.Count > 0).Name
                        : "Stored " + storedItems + " items";
                default: // partial
                    if (job.Plans.Count == 1 && firstKept != null)
                    {
                        var why = KeptText(firstKept.KeptReason);
                        return stored > 0 ? "Stored " + stored + ", " + why.ToLowerInvariant() : why;
                    }
                    return "Stored " + storedItems + " items, kept " + (job.Plans.FindAll(pl => pl.Kept > 0).Count);
            }
        }

        private static string KeptText(string reason)
        {
            switch (reason)
            {
                case "no_container": return "No container";
                case "full": return "Container full";
                case "in_use": return "Container in use";
                default: return "Could not open container";
            }
        }

        // Built from the job's own fields only, so the HTTP thread can answer a cancelled job.
        private static string StoreJson(StoreJob job, string message)
        {
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"stored\":[");
            var first = true;
            if (job.Plans != null)
                foreach (var plan in job.Plans)
                    foreach (var m in plan.Moved)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        sb.Append("{\"item\":").Append(Json.Str(plan.Item))
                            .Append(",\"name\":").Append(Json.Str(plan.Name))
                            .Append(",\"amount\":").Append(Containers.N(m.Value))
                            .Append(",\"container\":").Append(Json.Str(m.Key.Id))
                            .Append(",\"sign\":").Append(Json.Str(m.Key.Sign)).Append('}');
                    }
            sb.Append("],\"kept\":[");
            first = true;
            if (job.Plans != null)
                foreach (var plan in job.Plans)
                {
                    if (plan.Kept <= 0) continue;
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append("{\"item\":").Append(Json.Str(plan.Item))
                        .Append(",\"name\":").Append(Json.Str(plan.Name))
                        .Append(",\"amount\":").Append(Containers.N(plan.Kept))
                        .Append(",\"reason\":").Append(Json.Str(plan.KeptReason))
                        .Append(ResultState.RowJson(ResultState.StoreItems, plan.KeptReason));
                    if (plan.KeptReason == "error" && plan.Fail != null) sb.Append(",\"detail\":").Append(Json.Str(plan.Fail));
                    sb.Append('}');
                }
            // C8 states per requested item: all stored, kept (its reason's state), or not reached when the job stopped.
            var states = new ResultState.Counts();
            int keptItems = 0, keptFull = 0;
            if (job.Plans != null)
                foreach (var plan in job.Plans)
                {
                    if (plan.Kept < 0) states.Add(ResultState.Pending);
                    else if (plan.Kept == 0) states.Add(ResultState.Done);
                    else
                    {
                        states.Add(ResultState.Row(ResultState.StoreItems, plan.KeptReason).State);
                        keptItems++;
                        if (plan.KeptReason == "full") keptFull++;
                    }
                }
            // "partial" covers every kept reason; when each kept item stayed for want of room, the stop is a resource.
            var stopKind = job.Stopped == "partial" && keptItems > 0 && keptFull == keptItems
                ? ResultState.KindJson(ResultState.Resource)
                : ResultState.StopJson(ResultState.StoreItems, job.Stopped);
            sb.Append(']').Append(states.Json());
            sb.Append(",\"stopped\":").Append(Json.Str(job.Stopped)).Append(stopKind)
                .Append(",\"message\":").Append(Json.Str(message))
                .Append(",\"elapsedMs\":").Append(job.Clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture))
                .Append('}');
            return sb.ToString();
        }

        private static string StoreError(string error, string message, string detail)
        {
            return "{\"ok\":false,\"error\":" + Json.Str(error) + ",\"message\":" + Json.Str(message) +
                   ",\"detail\":" + Json.Str(detail) + "}";
        }
    }
}

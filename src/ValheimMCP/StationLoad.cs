using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     count_items, load_options and the item icons behind <c>GET /icon</c>: reads for a station loading page
    ///     that shows how much of a material is at hand. "At hand" is the player's inventory plus
    ///     every loaded container within <see cref="Containers.MaxTransferDistance" /> the player
    ///     may open (<see cref="Containers.HasAccess" />), the same set load_station pulls from.
    ///     MUST be called on the main thread.
    /// </summary>
    internal static class StationLoad
    {
        public static string CountItems(List<string> items)
        {
            var p = Player.m_localPlayer;
            if (p == null || ObjectDB.instance == null) return Json.Error("not_in_game");
            var sources = Sources(p, null);
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"radius\":").Append(Containers.N(Containers.MaxTransferDistance)).Append(",\"items\":[");
            for (var i = 0; i < items.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var drop = ItemDropOf(items[i]);
                sb.Append("{\"item\":").Append(Json.Str(items[i]));
                if (drop == null)
                {
                    sb.Append(",\"name\":null,\"inventory\":0,\"containers\":0,\"total\":0,\"error\":\"unknown_item\"}");
                    continue;
                }
                var inventory = CountOf(p.GetInventory(), items[i]);
                var stored = 0;
                foreach (var c in sources) stored += CountOf(c.GetInventory(), items[i]);
                sb.Append(",\"name\":").Append(Json.Str(Localize(drop.m_itemData.m_shared.m_name)))
                    .Append(",\"inventory\":").Append(Containers.N(inventory))
                    .Append(",\"containers\":").Append(Containers.N(stored))
                    .Append(",\"total\":").Append(Containers.N(inventory + stored))
                    .Append('}');
            }
            return sb.Append("]}").ToString();
        }

        /// <summary>
        ///     load_options: the station input under the crosshair, resolved as load_station does
        ///     (<see cref="Actions.AimedInput" />), with every item it takes that is at hand (total
        ///     &gt;= 1) and the room left in it. Fuel input: <c>m_fuelItem</c>; ore input: the
        ///     <c>m_conversion</c> inputs in the station's list order (smelters only; ovens and
        ///     fires have only their fuel input).
        /// </summary>
        public static string LoadOptions()
        {
            var p = Player.m_localPlayer;
            if (p == null || ObjectDB.instance == null) return Json.Error("not_in_game");
            if (Actions.AimedInput(p, out var station, out var view, out var input, out _, out _) != null || input == null)
                return "{\"ok\":true,\"station\":null,\"items\":[]}";

            var accepted = new List<ItemDrop>();
            if (input == "fuel")
            {
                var fuel = Actions.FuelItem(station);
                if (fuel != null) accepted.Add(fuel);
            }
            else if (station is Smelter sm)
                foreach (var c in sm.m_conversion)
                    if (c.m_from != null && !accepted.Exists(d => d.gameObject.name == c.m_from.gameObject.name))
                        accepted.Add(c.m_from);

            var room = Actions.InputRoom(station, view.GetZDO(), input);
            var sources = Sources(p, null);
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"station\":{\"prefab\":").Append(Json.Str(Interaction.PrefabOf(view.gameObject)))
                .Append(",\"name\":").Append(Json.Str(Localize(Actions.StationName(station))))
                .Append(",\"input\":").Append(Json.Str(input)).Append("},\"items\":[");
            var first = true;
            foreach (var drop in accepted)
            {
                var prefab = drop.gameObject.name;
                var total = CountOf(p.GetInventory(), prefab);
                foreach (var c in sources) total += CountOf(c.GetInventory(), prefab);
                if (total < 1) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"item\":").Append(Json.Str(prefab))
                    .Append(",\"name\":").Append(Json.Str(Localize(drop.m_itemData.m_shared.m_name)))
                    .Append(",\"total\":").Append(Containers.N(total))
                    .Append(",\"room\":").Append(Containers.N(room)).Append('}');
            }
            return sb.Append("]}").ToString();
        }

        /// <summary>
        ///     The item's inventory icon as PNG, or null with <paramref name="status" /> 503 (not in
        ///     game) or 404 (unknown item). Icon textures are not CPU-readable, so the sprite's rect
        ///     is blitted to a RenderTexture and read back from there.
        /// </summary>
        public static byte[] IconPng(string item, out int status)
        {
            status = 503;
            if (Player.m_localPlayer == null || ObjectDB.instance == null) return null;
            status = 404;
            var drop = ItemDropOf(item);
            if (drop == null || drop.m_itemData.m_shared.m_icons == null || drop.m_itemData.m_shared.m_icons.Length == 0)
                return null;
            var sprite = drop.m_itemData.GetIcon();
            if (sprite == null || sprite.texture == null) return null;

            var tex = sprite.texture;
            var r = sprite.textureRect;
            var w = Mathf.Max(1, Mathf.RoundToInt(r.width));
            var h = Mathf.Max(1, Mathf.RoundToInt(r.height));
            var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            var prevActive = RenderTexture.active;
            Texture2D png = null;
            try
            {
                Graphics.Blit(tex, rt, new Vector2(r.width / tex.width, r.height / tex.height),
                    new Vector2(r.x / tex.width, r.y / tex.height));
                RenderTexture.active = rt;
                png = new Texture2D(w, h, TextureFormat.RGBA32, false);
                png.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                png.Apply();
                status = 200;
                return png.EncodeToPNG();
            }
            finally
            {
                RenderTexture.active = prevActive;
                RenderTexture.ReleaseTemporary(rt);
                if (png != null) UnityEngine.Object.Destroy(png);
            }
        }

        /// <summary>
        ///     Loaded containers within the transfer radius the player may open, nearest first;
        ///     with <paramref name="holding" />, only those that hold that item prefab.
        /// </summary>
        internal static List<Container> Sources(Player p, string holding)
        {
            var origin = p.transform.position;
            var playerId = Game.instance.GetPlayerProfile().GetPlayerID();
            var hits = new List<KeyValuePair<float, Container>>();
            foreach (var c in UnityEngine.Object.FindObjectsByType<Container>(FindObjectsSortMode.None))
            {
                var view = Containers.NetView(c);
                if (view == null || !view.IsValid() || c.GetInventory() == null) continue;
                var dist = Vector3.Distance(origin, c.transform.position);
                if (dist > Containers.MaxTransferDistance || !Containers.HasAccess(c, playerId)) continue;
                if (holding != null && CountOf(c.GetInventory(), holding) <= 0) continue;
                hits.Add(new KeyValuePair<float, Container>(dist, c));
            }
            hits.Sort((a, b) => a.Key.CompareTo(b.Key));
            var list = new List<Container>(hits.Count);
            foreach (var kv in hits) list.Add(kv.Value);
            return list;
        }

        internal static int CountOf(Inventory inv, string prefab)
        {
            var n = 0;
            foreach (var it in inv.GetAllItems())
                if (Containers.ItemPrefab(it) == prefab) n += it.m_stack;
            return n;
        }

        /// <summary>The ItemDrop of an exact item prefab id (ObjectDB.GetItemPrefab is case-sensitive).</summary>
        internal static ItemDrop ItemDropOf(string prefab)
        {
            var go = ObjectDB.instance != null ? ObjectDB.instance.GetItemPrefab(prefab) : null;
            return go != null ? go.GetComponent<ItemDrop>() : null;
        }

        internal static string Localize(string token)
        {
            return Localization.instance != null ? Localization.instance.Localize(token) : token;
        }
    }

    /// <summary>
    ///     load_station: load one material into the station input under the crosshair, from the
    ///     player's inventory and the containers around. The target is what pressing Use would
    ///     hit, <c>Player.GetHoverObject</c> (<c>m_hovering</c>, set every frame by
    ///     <c>FindHoverObject</c> within interaction reach); its <c>Switch</c> is the input
    ///     (<c>Smelter.m_addOreSwitch</c> or <c>m_addWoodSwitch</c>) of the <c>Smelter</c> above it,
    ///     the fuel input (<c>CookingStation.m_addFuelSwitch</c>) of a fuelled cooking station
    ///     (stone oven, frost foundry), or a refillable <c>Fireplace</c> as a whole (fires,
    ///     hearths, braziers, torches: <c>Fireplace.UseItem</c>).
    ///     A material the aimed input does not take is refused with where it goes, never redirected.
    ///
    ///     The job takes the action slot and alternates two nested steps until the input is full,
    ///     the material runs out or a step stops it: a transfer_items pull from the nearest
    ///     container holding it into the player's inventory (with the transfer radius in place of
    ///     the interaction reach a chest-to-player move normally needs), sized to what the input
    ///     can still take minus what the player already carries; then feed_station presses on the
    ///     input, one confirmed press per item. Nothing is written but what those two do.
    /// </summary>
    internal static partial class Actions
    {
        public const int LoadTimeoutMs = 60000;

        private sealed class LoadJob : Job
        {
            public string Item;
            public bool Resolved;
            public string Error; // the whole call fails with this body
            public string Body;
            public string ItemName;
            public MonoBehaviour Station; // Smelter, CookingStation with fuel, or refillable Fireplace
            public ZDO Zdo;
            public string StationId;
            public string StationPrefab;
            public string StationName;
            public string Input; // ore | fuel
            public List<Container> Sources;
            public int Source;
            public TransferJob Transfer; // the pull running now
            public StationJob Feed;      // the presses running now
            public bool InventoryFull;
            public int Loaded;
            public int PulledTotal;
            public readonly List<KeyValuePair<string, int>> Pulled = new List<KeyValuePair<string, int>>();
            public string PullError; // first in_use / no_ownership from a pull
            public string PullDetail;
            public string FailError;  // first pull failure of any other kind (teleporting, too_far, ...)
            public string FailDetail; // that failure with its container id
        }

        /// <summary>HTTP-thread side: run load_station and block until it stops.</summary>
        public static string LoadStation(string item)
        {
            var job = new LoadJob { Item = item };
            if (!Begin(job)) return LoadError("busy", "Busy with another action", null);
            if (!Await(job, LoadTimeoutMs)) return LoadError("not_in_game", "Game is not running", "the game did not tick");
            if (job.Error != null) return job.Error;
            // Body is null only when the job was cancelled or detached off the main thread.
            return job.Body ?? LoadJson(job, "Cancelled");
        }

        // The pull a load_station or craft job runs counts as the live transfer (its open answers and locks).
        private static bool IsLiveTransfer(TransferJob t)
        {
            return t == _current || (_current is LoadJob load && load.Transfer == t) ||
                   (_current is CraftJob craft && craft.Transfer == t);
        }

        // Caller holds Gate.
        private static void TickLoad(LoadJob job)
        {
            var p = Player.m_localPlayer;
            if (p == null)
            {
                job.Error = LoadError("not_in_game", "Not in game", null);
                Finish(job, "not_in_game");
                return;
            }
            if (!job.Resolved)
            {
                job.Resolved = true;
                job.Error = ResolveLoad(job, p);
                if (job.Error != null)
                {
                    // The refusal's code is the stop reason the HUD shows ("not aiming").
                    Finish(job, MiniJson.Parse(job.Error) is Dictionary<string, object> e && e["error"] is string code ? code : "error");
                    return;
                }
            }
            if (job.Clock.ElapsedMilliseconds > LoadTimeoutMs)
            {
                StopLoad(job, "timeout");
                return;
            }

            if (job.Transfer != null)
            {
                var t = job.Transfer;
                TickTransferGuarded(t);
                if (t.Stopped == null) return;
                job.Transfer = null;
                EndPull(job, t);
                return;
            }

            if (job.Feed != null)
            {
                var f = job.Feed;
                TickStation(f);
                if (f.Stopped == null) return;
                job.Feed = null;
                job.InventoryFull = false;
                job.Loaded += f.Presses;
                if (f.Error != null)
                {
                    StopLoad(job, f.Error.Contains("\"too_far\"") ? "out_of_reach" : "refused");
                    return;
                }
                if (f.Stopped == "full")
                {
                    StopLoad(job, job.Loaded > 0 ? "completed" : "full");
                    return;
                }
                // Progress was made: plan again (more to pull, or the input still has room).
                if (f.Presses > 0 && (f.Stopped == "completed" || f.Stopped == "out_of_items")) return;
                StopLoad(job, f.Stopped == "gone" ? "refused" : f.Stopped);
                return;
            }

            var left = InputRoom(job.Station, job.Zdo, job.Input);
            if (left <= 0)
            {
                StopLoad(job, job.Loaded > 0 ? "completed" : "full");
                return;
            }
            var carried = StationLoad.CountOf(p.GetInventory(), job.Item);
            if (carried < left && !job.InventoryFull)
            {
                while (job.Source < job.Sources.Count && job.Sources[job.Source] == null) job.Source++;
                if (job.Source < job.Sources.Count)
                {
                    var c = job.Sources[job.Source];
                    var view = Containers.NetView(c);
                    var have = StationLoad.CountOf(c.GetInventory(), job.Item);
                    if (view == null || !view.IsValid() || have <= 0)
                    {
                        job.Source++;
                        return;
                    }
                    job.Transfer = new TransferJob
                    {
                        FromId = Containers.Id(view.GetZDO()), ToId = PlayerSideId,
                        Items = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { job.Item },
                        Amount = Math.Min(left - carried, have), Mode = "items", TransferRadius = true
                    };
                    return;
                }
            }
            if (carried > 0)
            {
                job.Feed = new StationJob
                {
                    Id = job.StationId, Fuel = job.Input == "fuel", Item = job.Input == "ore" ? job.Item : null,
                    Amount = Math.Min(left, carried),
                    TimeoutMs = (int)Math.Max(1000, LoadTimeoutMs - job.Clock.ElapsedMilliseconds)
                };
                return;
            }
            StopLoad(job, job.InventoryFull ? "no_change" : "out_of_items");
        }

        // A finished pull: what came over, or why the container was skipped.
        private static void EndPull(LoadJob job, TransferJob t)
        {
            var moved = 0;
            if (t.Body != null && MiniJson.Parse(t.Body) is Dictionary<string, object> body)
            {
                if (body.TryGetValue("moved", out var mo) && mo is List<object> ml)
                    foreach (var m in ml)
                        if (m is Dictionary<string, object> row && row.TryGetValue("amount", out var a) && a is double d)
                            moved += (int)d;
                if (body.TryGetValue("stopped", out var so) && so as string == "target_full") job.InventoryFull = true;
            }
            else if (job.PullError == null && (t.Error == "in_use" || t.Error == "no_ownership"))
            {
                job.PullError = t.Error;
                job.PullDetail = t.Detail;
            }
            else if (job.FailError == null && t.Error != null && t.Error != "in_use" && t.Error != "no_ownership")
            {
                job.FailError = t.Error;
                job.FailDetail = t.Error + " (" + t.FromId + ")" + (string.IsNullOrEmpty(t.Detail) ? "" : ": " + t.Detail);
            }
            if (moved > 0)
            {
                job.PulledTotal += moved;
                var i = job.Pulled.FindIndex(kv => kv.Key == t.FromId); // retried after the inventory filled
                if (i >= 0) job.Pulled[i] = new KeyValuePair<string, int>(t.FromId, job.Pulled[i].Value + moved);
                else job.Pulled.Add(new KeyValuePair<string, int>(t.FromId, moved));
            }
            // A container the player's inventory filled up against still holds some: retry it after feeding.
            if (!job.InventoryFull) job.Source++;
        }

        // What the aimed input can still take: Smelter.OnAddOre refuses at m_maxOre queued,
        // Smelter.OnAddFuel and CookingStation.OnAddFuelSwitch once the fuel is above m_maxFuel - 1,
        // Fireplace.UseItem once the fuel rounded up reaches m_maxFuel.
        internal static int InputRoom(MonoBehaviour station, ZDO zdo, string input)
        {
            var fuel = zdo.GetFloat(ZDOVars.s_fuel);
            if (station is Fireplace fp) return Math.Max(0, Mathf.FloorToInt(fp.m_maxFuel) - Mathf.CeilToInt(fuel));
            var sm = station as Smelter;
            if (input == "ore") return sm != null ? Math.Max(0, sm.m_maxOre - zdo.GetInt(ZDOVars.s_queued)) : 0;
            var max = sm != null ? sm.m_maxFuel : ((CookingStation)station).m_maxFuel;
            return Math.Max(0, Mathf.FloorToInt(max - fuel));
        }

        internal static ItemDrop FuelItem(MonoBehaviour station)
        {
            return station is Smelter sm ? sm.m_fuelItem
                : station is CookingStation cs ? cs.m_fuelItem
                : station is Fireplace fp ? fp.m_fuelItem : null;
        }

        internal static string StationName(MonoBehaviour station)
        {
            return station is Smelter sm ? sm.m_name
                : station is CookingStation cs ? cs.m_name : ((Fireplace)station).m_name;
        }

        // A fire load_station can fill: Fireplace.UseItem takes its fuel item unless it never runs out.
        private static bool IsRefillableFire(Fireplace fp)
        {
            return fp.m_canRefill && !fp.m_infiniteFuel && fp.m_fuelItem != null;
        }

        // A cooking station load_station can fill: one that burns fuel through its fuel switch.
        private static bool IsFuelledOven(CookingStation cs)
        {
            return cs.m_useFuel && cs.m_addFuelSwitch != null && cs.m_fuelItem != null;
        }

        // The station input under the crosshair and whether it takes the item. Error JSON or null.
        private static string ResolveLoad(LoadJob job, Player p)
        {
            var drop = StationLoad.ItemDropOf(job.Item);
            if (drop == null) return LoadError("unknown_item", "Unknown item", job.Item + " is not an item prefab id");
            job.Item = drop.gameObject.name;
            job.ItemName = StationLoad.Localize(drop.m_itemData.m_shared.m_name);

            var aimError = AimedInput(p, out var station, out var view, out var input, out var aimMessage, out var aimDetail);
            if (aimError != null) return LoadError(aimError, aimMessage, aimDetail);

            job.Station = station;
            job.Zdo = view.GetZDO();
            job.StationId = Interaction.IdOf(view.gameObject);
            job.StationPrefab = Interaction.PrefabOf(view.gameObject);
            job.StationName = StationLoad.Localize(StationName(station));
            job.Input = input;
            if (job.Input == null)
                return LoadError("not_aiming", "Aim at an input of the " + job.StationName, "the crosshair is on the station but not on an input", job);

            var takesOre = TakesAsOre(station, job.Item);
            var takesFuel = TakesAsFuel(station, job.Item);
            if (job.Input == "ore" ? !takesOre : !takesFuel)
            {
                if (takesOre || takesFuel)
                {
                    var expectedInput = takesOre ? "ore" : "fuel";
                    return LoadError("wrong_input", job.ItemName + " goes in the " + expectedInput + " input", null, job,
                        ",\"expectedInput\":" + Json.Str(expectedInput));
                }
                var expected = ExpectedStations(job.Item, out var names);
                return LoadError("wrong_station",
                    names.Count > 0 ? job.ItemName + " goes in: " + string.Join(", ", names) : "No station takes " + job.ItemName,
                    null, job, ",\"expected\":" + expected);
            }

            job.Sources = StationLoad.Sources(p, job.Item);
            return null;
        }

        // The Smelter, or fuelled CookingStation, whose input is under the crosshair
        // (Player.GetHoverObject, within interaction reach), shared by load_station and
        // load_options. Null with station and view set, and input "ore" | "fuel" | null (on the
        // station but not on an input); else the refusal's error code with its message and detail.
        internal static string AimedInput(Player p, out MonoBehaviour station, out ZNetView view, out string input,
            out string message, out string detail)
        {
            station = null;
            view = null;
            input = null;
            message = "Aim at a station input";
            detail = null;
            var hover = p.GetHoverObject();
            if (hover == null)
            {
                detail = "nothing under the crosshair";
                return "not_aiming";
            }
            var sm = hover.GetComponentInParent<Smelter>();
            var cs = sm == null ? hover.GetComponentInParent<CookingStation>() : null;
            var fp = sm == null && cs == null ? hover.GetComponentInParent<Fireplace>() : null;
            var part = hover.GetComponentInParent<Interactable>();
            if (sm == null && (cs == null || !IsFuelledOven(cs)) && (fp == null || !IsRefillableFire(fp)))
            {
                if (part == null)
                {
                    detail = "nothing usable under the crosshair";
                    return "not_aiming";
                }
                message = NotLoadable;
                detail = Interaction.PrefabOf(((MonoBehaviour)part).gameObject) + " is not loaded by load_station";
                return "unsupported_station";
            }
            station = sm != null ? (MonoBehaviour)sm : cs != null ? (MonoBehaviour)cs : fp;
            view = station.GetComponentInParent<ZNetView>();
            if (view == null || !view.IsValid())
            {
                detail = "the station is not loaded";
                return "not_aiming";
            }
            // feed_station finds the Smelter, CookingStation or Fireplace on the networked root; one deeper
            // in a prefab (the battering ram's kiln) is not one it feeds.
            if (view.GetComponent(station.GetType()) != station)
            {
                message = NotLoadable;
                detail = Interaction.PrefabOf(view.gameObject) + " is not loaded by load_station";
                return "unsupported_station";
            }
            var sw = part as Switch;
            // A fire has no switch: the whole fire is its fuel input.
            if (fp != null) input = "fuel";
            else if (cs != null) input = sw != null && sw == cs.m_addFuelSwitch ? "fuel" : null;
            else input = sw != null && sw == sm.m_addOreSwitch ? "ore" : sw != null && sw == sm.m_addWoodSwitch ? "fuel" : null;
            return null;
        }

        private const string NotLoadable = "Not a smelter, kiln, oven or fire";

        private static bool TakesAsOre(MonoBehaviour station, string item)
        {
            if (!(station is Smelter sm) || sm.m_addOreSwitch == null) return false;
            foreach (var c in sm.m_conversion)
                if (c.m_from != null && c.m_from.gameObject.name == item)
                    return true;
            return false;
        }

        private static bool TakesAsFuel(MonoBehaviour station, string item)
        {
            if (station is Smelter sm)
                return sm.m_addWoodSwitch != null && sm.m_fuelItem != null && sm.m_fuelItem.gameObject.name == item;
            if (station is Fireplace fp) return IsRefillableFire(fp) && fp.m_fuelItem.gameObject.name == item;
            return station is CookingStation cs && IsFuelledOven(cs) && cs.m_fuelItem.gameObject.name == item;
        }

        // Every station prefab load_station can fill with the item, as [{prefab, name, input}].
        private static string ExpectedStations(string item, out List<string> names)
        {
            names = new List<string>();
            var sb = new StringBuilder("[");
            var first = true;
            if (ZNetScene.instance != null)
                foreach (var prefab in ZNetScene.instance.m_prefabs)
                {
                    if (prefab == null) continue;
                    var sm = prefab.GetComponent<Smelter>();
                    var cs = sm == null ? prefab.GetComponent<CookingStation>() : null;
                    var station = sm != null ? (MonoBehaviour)sm : cs != null ? (MonoBehaviour)cs : prefab.GetComponent<Fireplace>();
                    if (station == null) continue;
                    var input = TakesAsOre(station, item) ? "ore" : TakesAsFuel(station, item) ? "fuel" : null;
                    if (input == null) continue;
                    var name = StationLoad.Localize(StationName(station));
                    if (!names.Contains(name)) names.Add(name);
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append("{\"prefab\":").Append(Json.Str(prefab.name))
                        .Append(",\"name\":").Append(Json.Str(name))
                        .Append(",\"input\":").Append(Json.Str(input)).Append('}');
                }
            return sb.Append(']').ToString();
        }

        // Caller holds Gate, main thread.
        private static void StopLoad(LoadJob job, string stopped)
        {
            if (job.Feed != null)
            {
                job.Loaded += job.Feed.Presses; // stopped mid-feed (timeout)
                job.Feed = null;
            }
            job.Stopped = stopped;
            if (stopped == "out_of_items" && job.Loaded == 0 && job.PulledTotal == 0 && job.PullError != null)
            {
                job.Error = LoadError(job.PullError,
                    job.PullError == "in_use" ? "A container is in use" : "No access to a container", job.PullDetail, job);
                Finish(job, job.PullError);
                return;
            }
            string message, why = null;
            switch (stopped)
            {
                case "completed": message = "Loaded " + job.Loaded + " " + job.ItemName; break;
                case "full": message = job.StationName + " " + job.Input + " is full"; break;
                case "out_of_items":
                    message = job.Loaded > 0 ? "Loaded " + job.Loaded + ", no more " + job.ItemName : "No " + job.ItemName + " nearby";
                    if (job.FailError != null) message = job.Loaded > 0 ? "Loaded " + job.Loaded + ", " + PullFailText(job.FailError) : PullFailText(job.FailError);
                    break;
                case "no_change": message = job.InventoryFull ? "Inventory full" : job.StationName + " did not take it"; break;
                case "refused": message = job.StationName + " refused it"; break;
                case "out_of_reach": message = "Out of reach of the " + job.StationName; break;
                case "timeout": message = "Timed out, loaded " + job.Loaded; break;
                default: message = stopped.Replace('_', ' '); break;
            }
            if (job.FailError != null && (stopped == "out_of_items" || job.Loaded == 0)) why = job.FailDetail;
            job.Body = LoadJson(job, message, why);
            Finish(job, stopped);
        }

        private static string PullFailText(string error)
        {
            switch (error)
            {
                case "too_far": return "Chest too far";
                case "teleporting": return "Teleporting";
                case "not_loaded": return "Chest not loaded";
                default: return "Could not open chest";
            }
        }

        // Built from the job's own fields only, so the HTTP thread can answer a cancelled job.
        private static string LoadJson(LoadJob job, string message, string detail = null)
        {
            // A cancelled job may still have presses in flight.
            var loaded = job.Loaded + (job.Feed != null ? job.Feed.Presses : 0);
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"item\":").Append(Json.Str(job.Item))
                .Append(",\"name\":").Append(Json.Str(job.ItemName));
            AppendStation(sb, job);
            sb.Append(",\"loaded\":").Append(Containers.N(loaded)).Append(",\"pulled\":[");
            for (var i = 0; i < job.Pulled.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"container\":").Append(Json.Str(job.Pulled[i].Key))
                    .Append(",\"amount\":").Append(Containers.N(job.Pulled[i].Value)).Append('}');
            }
            // The player's own stock is fed first, so what is left over of the pulled units is
            // what the inventory gained.
            sb.Append("],\"leftover\":").Append(Containers.N(Math.Max(0, job.PulledTotal - loaded)))
                .Append(",\"stopped\":").Append(Json.Str(job.Stopped))
                .Append(ResultState.StopJson(ResultState.LoadStation, job.Stopped))
                .Append(",\"message\":").Append(Json.Str(message));
            if (detail != null) sb.Append(",\"detail\":").Append(Json.Str(detail));
            sb.Append(",\"elapsedMs\":").Append(job.Clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture))
                .Append('}');
            return sb.ToString();
        }

        private static void AppendStation(StringBuilder sb, LoadJob job)
        {
            sb.Append(",\"station\":");
            if (job.StationId == null) sb.Append("null");
            else
                sb.Append("{\"id\":").Append(Json.Str(job.StationId))
                    .Append(",\"prefab\":").Append(Json.Str(job.StationPrefab))
                    .Append(",\"name\":").Append(Json.Str(job.StationName)).Append('}');
            sb.Append(",\"input\":").Append(Json.Str(job.Input));
        }

        private static string LoadError(string error, string message, string detail, LoadJob job = null, string extra = null)
        {
            var sb = new StringBuilder();
            sb.Append("{\"ok\":false,\"error\":").Append(Json.Str(error))
                .Append(",\"message\":").Append(Json.Str(message))
                .Append(",\"detail\":").Append(Json.Str(detail));
            if (job != null) AppendStation(sb, job);
            if (extra != null) sb.Append(extra);
            return sb.Append('}').ToString();
        }
    }
}

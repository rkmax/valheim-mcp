using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using HarmonyLib;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     Read side of the container tools: every loaded <see cref="Container" /> near the
    ///     local player (chests, carts, tombstones...) with its items and the label sign
    ///     mounted above it. MUST be called on the main thread.
    /// </summary>
    internal static class Containers
    {
        public const float DefaultRadius = 20f;
        public const float MaxRadius = 60f;
        public const float MaxTransferDistance = 60f;

        // A label sign counts when it sits within this XZ distance of the container and
        // between these heights relative to the container's pivot. The floor stays above the
        // pivot: in a stacked rack the label of the container below sits at this one's base.
        private const float SignMaxHorizontal = 2.5f;
        private const float SignMinRise = 0.25f;
        private const float SignMaxRise = 3f;

        internal static readonly Regex RichTextTag = new Regex("<[^>]*>", RegexOptions.Compiled);

        // ---- get_containers ----

        public static string GetContainers(float radius, string nameFilter, string itemFilter = null,
            bool withItems = true)
        {
            var p = Player.m_localPlayer;
            if (p == null) return Json.Error("not_in_game");

            var origin = p.transform.position;
            var signs = LoadedSigns();
            var hits = new List<KeyValuePair<float, string>>();
            foreach (var c in UnityEngine.Object.FindObjectsByType<Container>(FindObjectsSortMode.None))
            {
                var view = NetView(c);
                var inv = c != null ? c.GetInventory() : null;
                if (view == null || !view.IsValid() || inv == null) continue;
                var zdo = view.GetZDO();
                var pos = c.transform.position;
                var dist = Vector3.Distance(origin, pos);
                if (dist > radius) continue;
                var prefab = PrefabName(zdo, view.gameObject);
                if (nameFilter != null && prefab.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;

                var listed = new List<ItemDrop.ItemData>();
                foreach (var item in inv.GetAllItemsInGridOrder())
                    if (itemFilter == null || Contains(ItemPrefab(item), itemFilter) ||
                        Contains(Localize(item.m_shared.m_name), itemFilter))
                        listed.Add(item);
                if (itemFilter != null && listed.Count == 0) continue;

                var sign = NearestSign(signs, pos);
                var sb = new StringBuilder();
                sb.Append("{\"id\":").Append(Json.Str(Id(zdo)))
                    .Append(",\"prefab\":").Append(Json.Str(prefab))
                    .Append(",\"name\":").Append(Json.Str(Localize(c.m_name)))
                    .Append(",\"pos\":").Append(Vec(pos))
                    .Append(",\"distance\":").Append(N(dist))
                    .Append(",\"inUse\":").Append(B(InUse(c, view)))
                    .Append(",\"owner\":").Append(Json.Str(view.IsOwner() ? "self" : zdo.HasOwner() ? "other" : "none"))
                    .Append(",\"slotsUsed\":").Append(N(inv.NrOfItems()))
                    .Append(",\"slotsTotal\":").Append(N(inv.GetWidth() * inv.GetHeight()))
                    .Append(",\"sign\":").Append(sign != null ? Json.Str(RichTextTag.Replace(sign, "").Trim()) : "null")
                    .Append(",\"signRaw\":").Append(Json.Str(sign))
                    .Append(",\"items\":[");
                var first = true;
                foreach (var item in withItems ? listed : new List<ItemDrop.ItemData>())
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append("{\"prefab\":").Append(Json.Str(ItemPrefab(item)))
                        .Append(",\"name\":").Append(Json.Str(Localize(item.m_shared.m_name)))
                        .Append(",\"stack\":").Append(N(item.m_stack))
                        .Append(",\"quality\":").Append(N(item.m_quality))
                        .Append('}');
                }
                sb.Append("]}");
                hits.Add(new KeyValuePair<float, string>(dist, sb.ToString()));
            }

            hits.Sort((a, b) => a.Key.CompareTo(b.Key));
            var out_ = new StringBuilder();
            out_.Append("{\"ok\":true,\"radius\":").Append(N(radius))
                .Append(",\"origin\":").Append(Vec(origin))
                .Append(",\"item\":").Append(itemFilter != null ? Json.Str(itemFilter) : "null")
                .Append(",\"withItems\":").Append(B(withItems))
                .Append(",\"count\":").Append(N(hits.Count))
                .Append(",\"containers\":[");
            for (var i = 0; i < hits.Count; i++)
            {
                if (i > 0) out_.Append(',');
                out_.Append(hits[i].Value);
            }
            out_.Append("]}");
            return out_.ToString();
        }

        private static bool Contains(string text, string part)
        {
            return text != null && text.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // ---- shared helpers (main thread) ----

        /// <summary>The container's ZNetView, resolved exactly like <c>Container.Awake</c> (carts use the Vagon's).</summary>
        public static ZNetView NetView(Container c)
        {
            if (c == null) return null;
            return c.m_rootObjectOverride != null
                ? c.m_rootObjectOverride.GetComponent<ZNetView>()
                : c.GetComponent<ZNetView>();
        }

        public static string Id(ZDO zdo)
        {
            return zdo.m_uid.ToString(); // "<userID>:<id>"
        }

        /// <summary>
        ///     In use as seen from this client: the owner's local flag (container open or cart
        ///     attached, <c>Vagon.InUse</c>), otherwise the ZDO "InUse" flag the owner publishes
        ///     in <c>Container.UpdateUseVisual</c> plus the cart's attach flag.
        /// </summary>
        public static bool InUse(Container c, ZNetView view)
        {
            if (view.IsOwner()) return c.IsInUse() || (c.m_wagon != null && c.m_wagon.InUse());
            return view.GetZDO().GetInt(ZDOVars.s_inUse) == 1 || (c.m_wagon != null && c.m_wagon.IsAttached());
        }

        public static Container FindLoaded(string id)
        {
            foreach (var c in UnityEngine.Object.FindObjectsByType<Container>(FindObjectsSortMode.None))
            {
                var view = NetView(c);
                if (view == null || !view.IsValid() || c.GetInventory() == null) continue;
                if (Id(view.GetZDO()) == id) return c;
            }
            return null;
        }

        /// <summary>Position of a known but unloaded ZDO, or null when the id is unknown.</summary>
        public static Vector3? KnownZdoPosition(string id)
        {
            var parts = id.Split(':');
            if (parts.Length != 2 ||
                !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var user) ||
                !uint.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ||
                ZDOMan.instance == null)
                return null;
            var zdo = ZDOMan.instance.GetZDO(new ZDOID(user, n));
            return zdo != null ? zdo.GetPosition() : (Vector3?)null;
        }

        /// <summary>Mirror of <c>Container.Interact</c>'s guard-stone check plus the private <c>Container.CheckAccess</c>.</summary>
        public static bool HasAccess(Container c, long playerId)
        {
            if (c.m_checkGuardStone && !PrivateArea.CheckAccess(c.transform.position, 0f, false)) return false;
            switch (c.m_privacy)
            {
                case Container.PrivacySetting.Public: return true;
                case Container.PrivacySetting.Private:
                    var piece = c.GetComponent<Piece>();
                    return piece != null && piece.GetCreator() == playerId;
                default: return false;
            }
        }

        public static string ItemPrefab(ItemDrop.ItemData item)
        {
            return item.m_dropPrefab != null ? item.m_dropPrefab.name : item.m_shared.m_name;
        }

        internal static string PrefabName(ZDO zdo, GameObject fallback)
        {
            var scene = ZNetScene.instance;
            var prefab = scene != null ? scene.GetPrefab(zdo.GetPrefab()) : null;
            return prefab != null ? prefab.name : fallback.name;
        }

        private static string Localize(string token)
        {
            return Localization.instance != null ? Localization.instance.Localize(token) : token;
        }

        internal static List<KeyValuePair<Vector3, string>> LoadedSigns()
        {
            var list = new List<KeyValuePair<Vector3, string>>();
            foreach (var s in UnityEngine.Object.FindObjectsByType<Sign>(FindObjectsSortMode.None))
            {
                var view = s != null ? s.GetComponent<ZNetView>() : null;
                if (view == null || !view.IsValid()) continue;
                // The text the author wrote, as Sign.UpdateText reads it (s_text, default m_defaultText).
                list.Add(new KeyValuePair<Vector3, string>(s.transform.position,
                    view.GetZDO().GetString(ZDOVars.s_text, s.m_defaultText)));
            }
            return list;
        }

        // Closest qualifying sign by XZ distance, with a small penalty for height so a sign
        // right above wins over one level with the lid.
        internal static string NearestSign(List<KeyValuePair<Vector3, string>> signs, Vector3 at)
        {
            string best = null;
            var bestScore = float.MaxValue;
            foreach (var s in signs)
            {
                var rise = s.Key.y - at.y;
                if (rise < SignMinRise || rise > SignMaxRise) continue;
                var dx = s.Key.x - at.x;
                var dz = s.Key.z - at.z;
                var horizontal = Mathf.Sqrt(dx * dx + dz * dz);
                if (horizontal > SignMaxHorizontal) continue;
                var score = horizontal + 0.25f * Mathf.Abs(rise);
                if (score < bestScore)
                {
                    bestScore = score;
                    best = s.Value;
                }
            }
            return best;
        }

        // ---- JSON value helpers (culture-invariant; non-finite -> null) ----

        public static string N(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return "null";
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }

        public static string N(int v)
        {
            return v.ToString(CultureInfo.InvariantCulture);
        }

        private static string B(bool v)
        {
            return v ? "true" : "false";
        }

        internal static string Vec(Vector3 v)
        {
            return "{\"x\":" + N(v.x) + ",\"y\":" + N(v.y) + ",\"z\":" + N(v.z) + "}";
        }
    }

    /// <summary>
    ///     transfer_items: a job in the shared action slot, advanced by <see cref="Tick" />.
    ///
    ///     The right to change a container is gained the way the game gains it when a player
    ///     opens one (<c>Container.Interact</c> -> <c>RPC_RequestOpen</c> on the current owner,
    ///     which refuses when the container or its cart is in use, else force-sends the ZDO,
    ///     hands ownership over with <c>ZDO.SetOwner</c> and answers <c>RPC_OpenResponse(true)</c>).
    ///     A container this client already owns skips the round trip, like the owner-side
    ///     branch of <c>RPC_RequestOpen</c> for its own uid. Once owned and reloaded from the
    ///     latest ZDO data, each container is locked with <c>Container.SetInUse(true)</c> (what
    ///     <c>InventoryGui.UpdateContainer</c> does for an open chest), the stacks are moved with
    ///     <c>Inventory.MoveItemToThis</c> (each change fires <c>m_onChanged</c> ->
    ///     <c>Container.OnContainerChanged</c> -> <c>Save</c> into the ZDO "items" key), and
    ///     both are released with <c>SetInUse(false)</c>, as <c>InventoryGui.CloseContainer</c>
    ///     does. Ownership stays with this client afterwards, exactly as after closing a chest.
    ///
    ///     The owner's answer, <c>Container.RPC_OpenResponse(granted)</c>, would open the chest
    ///     window (<c>InventoryGui.Show</c>) or show "$msg_inuse". A prefix consumes the answers
    ///     to the requests this client's transfer jobs sent (matched per container, per answering
    ///     peer, oldest first) and skips the original: a grant or refusal is recorded on the job,
    ///     a refusal fails it with in_use at once, and a late answer to a finished job is
    ///     swallowed with nothing locked (ownership stays here, as after closing a chest). Any
    ///     answer without a matching request (the human opening a chest) runs untouched.
    /// </summary>
    internal static partial class Actions
    {
        public const int TransferTimeoutMs = 15000;
        private const int TransferGrantTimeoutMs = 5000; // owner must answer RPC_RequestOpen within this
        private const int TransferSyncTimeoutMs = 4000;  // Container.CheckForChanges reloads every 1 s
        private const float LateAnswerWindowSec = 15f;   // unanswered retired/human requests are kept this long (> grant timeout)

        // The id that names the local player's own inventory as a transfer side.
        public const string PlayerSideId = "player";

        private sealed class TransferSide
        {
            public bool IsPlayer;   // the local player's inventory: no ownership, no lock
            public Inventory Inventory;
            public Container Container;
            public ZNetView View;
            public string Id;
            public bool WasOwner;   // owned before the job started: local inventory is authoritative
            public bool Requested;  // RPC_RequestOpen sent
            public long RequestedAtMs;
            public bool Granted;    // RPC_OpenResponse(true) arrived
            public bool Refused;    // RPC_OpenResponse(false) arrived
            public long OwnedAtMs = -1;
            public uint RevisionAtOwned; // Container.m_lastRevision when ownership was first seen
            public bool Held;       // SetInUse(true) by this job
        }

        private sealed class TransferJob : Job
        {
            public string FromId;
            public string ToId;
            public HashSet<string> Items; // null = every item
            public int Amount;            // per-prefab cap; <= 0 = all
            public string Mode;           // items | stackAll | takeAll
            public bool TransferRadius;   // a container paired with "player" may be anywhere in the transfer radius (load_station)
            public bool Validated;
            public long PlayerId;
            public TransferSide From;
            public TransferSide To;
            public string Error;
            public string Detail;
            public string Body;
        }

        // Containers locked by the active transfer job. Main thread only
        // (touched from Tick, under Gate).
        private static readonly List<Container> TransferHeld = new List<Container>();

        // One RPC_RequestOpen waiting for its RPC_OpenResponse: sent by a transfer job, or by
        // the human through Container.Interact (Job == null: its answer runs vanilla).
        private sealed class OpenRequest
        {
            public TransferJob Job;
            public TransferSide Side;
            public long Peer;     // owner the request was routed to; the answer's sender
            public float SentAt;  // Time.realtimeSinceStartup
            public bool Retired;  // the job ended; kept only to swallow a late answer
        }

        // Outstanding requests per container, oldest first. Main thread only (under Gate).
        private static readonly Dictionary<Container, List<OpenRequest>> PendingOpens =
            new Dictionary<Container, List<OpenRequest>>();

        // The transfer job whose holds and requests are live; ended on every terminal path.
        private static TransferJob _transferActive;

        private static readonly FieldInfo GuiCurrentContainerField =
            typeof(InventoryGui).GetField("m_currentContainer", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo ContainerLastRevisionField =
            typeof(Container).GetField("m_lastRevision", BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>
        ///     HTTP-thread side: queue a transfer and block until it stops. Returns the tool's
        ///     JSON payload.
        /// </summary>
        public static string TransferItems(string from, string to, HashSet<string> items, int amount, string mode)
        {
            var job = new TransferJob { FromId = from, ToId = to, Items = items, Amount = amount, Mode = mode };
            if (!Begin(job)) return Json.Error("busy");
            if (!Await(job, TransferTimeoutMs)) return Json.Error("timed out waiting for the game to tick");
            if (job.Body != null) return job.Body;
            return "{\"ok\":false,\"error\":" + Json.Str(job.Error ?? job.Stopped) +
                   ",\"detail\":" + Json.Str(job.Detail) + "}";
        }

        // Caller holds Gate (Tick).
        private static void TickTransferGuarded(TransferJob job)
        {
            try { TickTransfer(job); }
            catch (Exception ex)
            {
                Plugin.Log?.LogError($"[ValheimMCP] transfer job threw: {ex}");
                FailTransfer(job, "error", ex.Message);
            }
        }

        /// <summary>
        ///     End a transfer job that is no longer current (cancelled from another thread or
        ///     detached by <c>Await</c>): release its locks and retire its open requests.
        ///     Caller holds Gate, main thread.
        /// </summary>
        private static void ReleaseOrphanedTransferHolds()
        {
            if (_transferActive != null && !IsLiveTransfer(_transferActive) && !IsStoreTransfer(_transferActive)) EndTransfer(_transferActive);
            PrunePendingOpens();
        }

        // Every terminal path (success, failure, exception, cancel, detach) ends here.
        private static void EndTransfer(TransferJob job)
        {
            ReleaseTransferHolds();
            RetireOpenRequests(job);
            if (_transferActive == job) _transferActive = null;
        }

        // A finished job's requests: answered ones are already gone; an unanswered one is kept
        // LateAnswerWindowSec after sending (longer than the grant timeout), so a late grant
        // opens no window. A human's later open is its own FIFO entry and is never consumed by it.
        private static void RetireOpenRequests(TransferJob job)
        {
            foreach (var list in PendingOpens.Values)
                foreach (var r in list)
                    if (r.Job == job) r.Retired = true;
            PrunePendingOpens();
        }

        private static void PrunePendingOpens()
        {
            if (PendingOpens.Count == 0) return;
            var now = Time.realtimeSinceStartup;
            var empty = new List<Container>();
            foreach (var kv in PendingOpens)
            {
                kv.Value.RemoveAll(r => (r.Retired || r.Job == null) && now - r.SentAt > LateAnswerWindowSec);
                if (kv.Key == null || kv.Value.Count == 0) empty.Add(kv.Key);
            }
            foreach (var k in empty) PendingOpens.Remove(k);
        }

        private static void ReleaseTransferHolds()
        {
            var gui = GuiContainer();
            foreach (var c in TransferHeld)
            {
                // A chest the human has open in the GUI keeps its lock (the GUI re-asserts it
                // every frame and releases it on close).
                if (c != null && c.IsOwner() && c != gui) c.SetInUse(false);
            }
            TransferHeld.Clear();
        }

        // Caller holds Gate.
        private static void TickTransfer(TransferJob job)
        {
            _transferActive = job;
            var p = Player.m_localPlayer;
            if (p == null)
            {
                FailTransfer(job, "not_in_game", null);
                return;
            }
            if (!job.Validated)
            {
                if (!ValidateTransfer(job, p)) return;
                job.Validated = true;
            }

            var now = job.Clock.ElapsedMilliseconds;
            if (now > TransferTimeoutMs)
            {
                FailTransfer(job, "no_ownership", "timed out acquiring the containers");
                return;
            }

            var a = AcquireSide(job, job.From, now);
            if (a < 0) return;
            var b = AcquireSide(job, job.To, now);
            if (b < 0 || a == 0 || b == 0) return;

            job.Body = MoveStacks(job);
            EndTransfer(job);
            Finish(job, "done");
        }

        private static bool ValidateTransfer(TransferJob job, Player p)
        {
            if (job.FromId == job.ToId)
            {
                FailTransfer(job, "same_container", null);
                return false;
            }
            job.From = ResolveSide(job, job.FromId, "from", p);
            if (job.From == null) return false;
            job.To = ResolveSide(job, job.ToId, "to", p);
            if (job.To == null) return false;
            if (job.From.Container == job.To.Container)
            {
                FailTransfer(job, "same_container", null);
                return false;
            }
            // Container.StackAll moves the player's stacks into a chest (InventoryGui.OnStackAll);
            // take all moves a chest's items to the player (InventoryGui.OnTakeAll).
            if ((job.Mode == "stackAll" && (!job.From.IsPlayer || job.To.IsPlayer)) ||
                (job.Mode == "takeAll" && (job.From.IsPlayer || !job.To.IsPlayer)))
            {
                FailTransfer(job, "bad_mode", job.Mode == "stackAll"
                    ? "stackAll moves from \"player\" to a container"
                    : "takeAll moves from a container to \"player\"");
                return false;
            }
            // The inventory window refuses every move while the player teleports.
            if ((job.From.IsPlayer || job.To.IsPlayer) && p.IsTeleporting())
            {
                FailTransfer(job, "teleporting", null);
                return false;
            }

            foreach (var side in new[] { job.From, job.To })
            {
                if (side.IsPlayer) continue;
                var other = side == job.From ? job.To : job.From;
                var role = side == job.From ? "from" : "to";
                if (other.IsPlayer && !job.TransferRadius)
                {
                    // The player's own inventory only meets a chest the player opened, from
                    // interaction reach.
                    if (!InteractReach.InRange(p, side.View.gameObject, out var d, out var reach))
                    {
                        FailTransfer(job, "too_far", role + " " + side.Id + " is " + Containers.N(d) +
                                                     " m from the player's eye (reach " + Containers.N(reach) +
                                                     " m); walk to it first");
                        return false;
                    }
                }
                else
                {
                    var dist = Vector3.Distance(p.transform.position, side.Container.transform.position);
                    if (dist > Containers.MaxTransferDistance)
                    {
                        FailTransfer(job, "too_far", role + " " + side.Id + " is " + Containers.N(dist) + " m away (max " +
                                                     Containers.N(Containers.MaxTransferDistance) + ")");
                        return false;
                    }
                }
            }

            job.PlayerId = Game.instance.GetPlayerProfile().GetPlayerID();
            foreach (var side in new[] { job.From, job.To })
            {
                if (side.IsPlayer) continue;
                if (!Containers.HasAccess(side.Container, job.PlayerId))
                {
                    FailTransfer(job, "no_ownership", side.Id + ": access denied (private container or ward)");
                    return false;
                }
            }
            return true;
        }

        private static TransferSide ResolveSide(TransferJob job, string id, string role, Player p)
        {
            if (string.Equals(id, PlayerSideId, StringComparison.OrdinalIgnoreCase))
                return new TransferSide { IsPlayer = true, Id = PlayerSideId, Inventory = p.GetInventory() };
            var c = Containers.FindLoaded(id);
            if (c == null)
            {
                var known = Containers.KnownZdoPosition(id);
                if (known.HasValue)
                    FailTransfer(job, "not_loaded", role + " " + id + " is " +
                                                    Containers.N(Vector3.Distance(p.transform.position, known.Value)) +
                                                    " m away and not loaded");
                else
                    FailTransfer(job, "not_found", role + " " + id + " is not a known container id");
                return null;
            }
            var view = Containers.NetView(c);
            return new TransferSide
                { Container = c, Inventory = c.GetInventory(), View = view, Id = id, WasOwner = view.IsOwner() };
        }

        // 1 = owned and locked by this job, 0 = waiting, -1 = failed (job finished).
        private static int AcquireSide(TransferJob job, TransferSide side, long now)
        {
            if (side.IsPlayer) return 1;
            var c = side.Container;
            if (c == null || side.View == null || !side.View.IsValid())
            {
                FailTransfer(job, "not_loaded", side.Id + " was unloaded");
                return -1;
            }

            if (side.Held)
            {
                if (!c.IsOwner())
                {
                    FailTransfer(job, "no_ownership", side.Id + ": lost ownership while locked");
                    return -1;
                }
                return 1;
            }

            if (side.Refused)
            {
                FailTransfer(job, "in_use", side.Id + ": the owner refused (in use or cart attached)");
                return -1;
            }

            if (c.IsOwner())
            {
                // RPC_RequestOpen's owner does SetOwner before answering, so wait for the
                // answer too; it is consumed here and cannot surface after the job.
                if (side.Requested && !side.Granted)
                {
                    // Already the owner and not in use: the state the owner-side branch of
                    // RPC_RequestOpen accepts for its own uid. The answer, if it still comes, is
                    // consumed by the prefix.
                    if (!Containers.InUse(c, side.View)) side.Granted = true;
                }
                if (side.Requested && !side.Granted)
                {
                    if (now - side.RequestedAtMs > TransferGrantTimeoutMs)
                    {
                        FailTransfer(job, "no_ownership", side.Id + ": the owner did not answer the open request");
                        return -1;
                    }
                    return 0;
                }
                if (side.OwnedAtMs < 0)
                {
                    side.OwnedAtMs = now;
                    side.RevisionAtOwned = LastLoadedRevision(c);
                }
                // Write only from an inventory reloaded from the newest ZDO data. The one
                // exception is the chest open in this client's InventoryGui, whose local
                // inventory is what the game itself saves from.
                var openHere = c.IsInUse() && c == GuiContainer();
                if (!openHere && !InventorySynced(c, side, now - side.OwnedAtMs))
                {
                    // m_inUse stuck true with no window open: Load never runs, so it cannot sync.
                    if (c.IsInUse())
                    {
                        FailTransfer(job, "in_use", side.Id + ": marked in use locally with no window open; inventory cannot reload");
                        return -1;
                    }
                    if (now - side.OwnedAtMs > TransferSyncTimeoutMs)
                    {
                        FailTransfer(job, "no_ownership", side.Id + ": inventory did not reload from the latest data");
                        return -1;
                    }
                    return 0;
                }
                // Owner-side branch of RPC_RequestOpen for our own uid: granted even when in use
                // (that can only be this client's own GUI or a cart this player pulls).
                c.SetInUse(true);
                side.Held = true;
                TransferHeld.Add(c);
                return 1;
            }

            // Not the owner.
            if (side.WasOwner || side.OwnedAtMs >= 0)
            {
                FailTransfer(job, "in_use", side.Id + ": another player took the container");
                return -1;
            }
            if (Containers.InUse(c, side.View))
            {
                FailTransfer(job, "in_use", side.Id + " is in use by another player");
                return -1;
            }
            if (!side.Requested)
            {
                if (!PendingOpens.TryGetValue(c, out var list))
                    PendingOpens[c] = list = new List<OpenRequest>();
                list.Add(new OpenRequest
                {
                    Job = job, Side = side, Peer = side.View.GetZDO().GetOwner(), SentAt = Time.realtimeSinceStartup
                });
                side.View.InvokeRPC("RPC_RequestOpen", job.PlayerId);
                side.Requested = true;
                side.RequestedAtMs = now;
                return 0;
            }
            if (now - side.RequestedAtMs > TransferGrantTimeoutMs)
            {
                FailTransfer(job, "no_ownership",
                    side.Id + (side.Granted ? ": granted but ownership never arrived" : ": the owner did not answer the open request"));
                return -1;
            }
            return 0;
        }

        // Is the local Inventory the stored one, so a Save from it cannot overwrite newer item
        // data? Container.Load (from CheckForChanges, every 1 s, skipped while m_inUse) only
        // compares ZDO.DataRevision with m_lastRevision, and on a cart ZSyncTransform bumps the
        // revision nearly every frame, so revision equality alone may never hold. Once this
        // client owns the ZDO nobody else writes its "items" key (the previous owner force-sent
        // it before SetOwner), so either check below proves the local copy is final:
        //  - the payload Container.Save would write equals the stored "items" bytes; or
        //  - Container.Load ran after ownership arrived (m_lastRevision moved), or the
        //    revision has not moved since the last Load.
        private static bool InventorySynced(Container c, TransferSide side, long ownedForMs)
        {
            var zdo = side.View.GetZDO();
            var stored = zdo.GetByteArray(ZDOVars.s_items);
            var inv = c.GetInventory();
            if (stored == null)
            {
                // Nothing stored yet (Load returns early too): only an empty inventory is current.
                if (inv.NrOfItems() == 0) return true;
            }
            else
            {
                var pkg = new ZPackage();
                inv.Save(pkg);
                if (SameBytes(pkg.GetArray(), stored)) return true;
            }
            if (ContainerLastRevisionField == null) return ownedForMs > 1500;
            var last = LastLoadedRevision(c);
            return last == zdo.DataRevision || last != side.RevisionAtOwned;
        }

        private static uint LastLoadedRevision(Container c)
        {
            return ContainerLastRevisionField?.GetValue(c) is uint v ? v : 0u;
        }

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (var i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        private static Container GuiContainer()
        {
            var gui = InventoryGui.instance;
            if (gui == null || GuiCurrentContainerField == null) return null;
            return GuiCurrentContainerField.GetValue(gui) as Container;
        }

        // Container.RPC_OpenResponse(long uid, bool granted) is the owner's answer to
        // RPC_RequestOpen (granted -> InventoryGui.Show, refused -> "$msg_inuse"). Answers to a
        // transfer job's own requests are consumed here and the original is skipped; every
        // other answer (a chest the human opened) runs untouched.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Container), "RPC_OpenResponse")]
        private static bool Container_RPC_OpenResponse_Prefix(Container __instance, long uid, bool granted)
        {
            if (PendingOpens.Count == 0) return true;
            lock (Gate)
            {
                PrunePendingOpens();
                if (!PendingOpens.TryGetValue(__instance, out var list)) return true;
                // The routed request reaches exactly the peer it was sent to, and only that peer
                // answers (a peer that is no longer the owner does not answer at all), so match
                // the oldest request sent to the answering peer.
                var r = list.Find(x => x.Peer == uid);
                if (r == null) return true;
                list.Remove(r);
                if (list.Count == 0) PendingOpens.Remove(__instance);
                if (r.Job == null) return true; // the human's own open: vanilla
                if (!r.Retired && (IsLiveTransfer(r.Job) || IsStoreTransfer(r.Job)))
                {
                    if (granted) r.Side.Granted = true;
                    else r.Side.Refused = true;
                }
                // A late grant for a finished job: the owner already handed ownership over and
                // nothing was locked, which is the state a chest is left in after closing it.
                return false;
            }
        }

        // Container.Interact sends RPC_RequestOpen when !hold and the guard-stone and privacy
        // checks pass (Containers.HasAccess mirrors both, without the ward flash). Record that
        // human request in the same per-container FIFO, before it is sent (an owner answers its
        // own request synchronously), so its answer is matched to it and runs vanilla.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Container), nameof(Container.Interact))]
        private static void Container_Interact_Prefix(Container __instance, bool hold)
        {
            if (hold || Game.instance == null) return;
            var view = Containers.NetView(__instance);
            if (view == null || !view.IsValid()) return;
            if (!Containers.HasAccess(__instance, Game.instance.GetPlayerProfile().GetPlayerID())) return;
            lock (Gate)
            {
                if (!PendingOpens.TryGetValue(__instance, out var list))
                    PendingOpens[__instance] = list = new List<OpenRequest>();
                list.Add(new OpenRequest { Peer = view.GetZDO().GetOwner(), SentAt = Time.realtimeSinceStartup });
            }
        }

        private static void FailTransfer(TransferJob job, string error, string detail)
        {
            job.Error = error;
            job.Detail = detail;
            EndTransfer(job);
            Finish(job, error);
        }

        // Both containers are owned and locked by this job. Runs in a single frame.
        private static string MoveStacks(TransferJob job)
        {
            var from = job.From.Inventory;
            var to = job.To.Inventory;
            if (job.Mode == "stackAll" || job.Mode == "takeAll") return MoveAllMode(job, from, to);
            var p = Player.m_localPlayer;

            // Per prefab, in first-seen order: wanted (capped) and moved.
            var order = new List<string>();
            var wanted = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var moved = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var equipped = new List<string>();
            var quest = new List<string>();
            foreach (var item in from.GetAllItemsInGridOrder())
            {
                var prefab = Containers.ItemPrefab(item);
                if (job.Items != null && !job.Items.Contains(prefab)) continue;
                // The inventory window never moves quest items out of the player's inventory.
                if (job.From.IsPlayer && item.m_shared.m_questItem)
                {
                    if (!quest.Contains(prefab)) quest.Add(prefab);
                    continue;
                }
                // Equipped gear leaves the player only when named; the inventory window
                // unequips it on the way out (InventoryGui.OnSelectedItem, Move modifier).
                if (job.From.IsPlayer && p.IsItemEquiped(item))
                {
                    if (job.Items == null)
                    {
                        if (!equipped.Contains(prefab)) equipped.Add(prefab);
                        continue;
                    }
                    p.RemoveEquipAction(item);
                    p.UnequipItem(item);
                }
                if (!wanted.ContainsKey(prefab))
                {
                    order.Add(prefab);
                    wanted[prefab] = 0;
                    moved[prefab] = 0;
                }
                wanted[prefab] += item.m_stack;
            }
            if (job.Amount > 0)
                foreach (var prefab in order)
                    wanted[prefab] = Math.Min(wanted[prefab], job.Amount);

            // A stack that does not fit does not end the pass: later stacks (other prefabs, or
            // the same prefab at another quality) may still top up existing stacks in the target.
            var full = false;
            foreach (var item in new List<ItemDrop.ItemData>(from.GetAllItemsInGridOrder()))
            {
                var prefab = Containers.ItemPrefab(item);
                if (!wanted.ContainsKey(prefab)) continue;
                var want = Math.Min(item.m_stack, wanted[prefab] - moved[prefab]);
                if (want <= 0) continue;

                var done = MoveOne(from, to, item, want);
                moved[prefab] += done;
                if (done < want) full = true;
            }

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"from\":").Append(Json.Str(job.FromId))
                .Append(",\"to\":").Append(Json.Str(job.ToId))
                .Append(",\"moved\":[");
            var first = true;
            foreach (var prefab in order)
            {
                if (moved[prefab] <= 0) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"prefab\":").Append(Json.Str(prefab))
                    .Append(",\"amount\":").Append(Containers.N(moved[prefab])).Append('}');
            }
            sb.Append("],\"left\":[");
            first = true;
            foreach (var prefab in order)
            {
                var rest = wanted[prefab] - moved[prefab];
                if (rest <= 0) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"prefab\":").Append(Json.Str(prefab))
                    .Append(",\"amount\":").Append(Containers.N(rest))
                    .Append(",\"reason\":\"target_full\"}");
            }
            foreach (var prefab in quest)
            {
                if (wanted.ContainsKey(prefab)) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"prefab\":").Append(Json.Str(prefab)).Append(",\"amount\":0,\"reason\":\"quest_item\"}");
            }
            foreach (var prefab in equipped)
            {
                if (wanted.ContainsKey(prefab)) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"prefab\":").Append(Json.Str(prefab)).Append(",\"amount\":0,\"reason\":\"equipped\"}");
            }
            if (job.Items != null)
                foreach (var requested in job.Items)
                {
                    if (wanted.ContainsKey(requested)) continue;
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append("{\"prefab\":").Append(Json.Str(requested))
                        .Append(",\"amount\":0,\"reason\":\"not_in_source\"}");
                }
            sb.Append(']');
            AppendTransferTail(sb, job, from, to, full);
            return sb.ToString();
        }

        private static void AppendTransferTail(StringBuilder sb, TransferJob job, Inventory from, Inventory to, bool full)
        {
            sb.Append(",\"stopped\":").Append(Json.Str(full ? "target_full" : "completed"))
                .Append(",\"slotsUsed\":{\"from\":").Append(Containers.N(from.NrOfItems()))
                .Append(",\"to\":").Append(Containers.N(to.NrOfItems())).Append('}')
                .Append(",\"elapsedMs\":").Append(job.Clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture))
                .Append('}');
        }

        // The inventory window's two buttons, run on the open (owned and locked) container:
        // "place stacks" is Inventory.StackAll(player) on the chest (only items the chest already
        // holds, never equipped ones); "take all" is the player's Inventory.MoveAll(chest).
        private static string MoveAllMode(TransferJob job, Inventory from, Inventory to)
        {
            var before = CountByPrefab(from);
            if (job.Mode == "stackAll") to.StackAll(from);
            else to.MoveAll(from);
            var after = CountByPrefab(from);

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"mode\":").Append(Json.Str(job.Mode))
                .Append(",\"from\":").Append(Json.Str(job.FromId))
                .Append(",\"to\":").Append(Json.Str(job.ToId))
                .Append(",\"moved\":[");
            var first = true;
            foreach (var kv in before)
            {
                after.TryGetValue(kv.Key, out var rest);
                if (kv.Value - rest <= 0) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"prefab\":").Append(Json.Str(kv.Key))
                    .Append(",\"amount\":").Append(Containers.N(kv.Value - rest)).Append('}');
            }
            sb.Append("],\"left\":[");
            // What stays behind after take all did not fit; after place stacks it simply has no
            // matching stack in the chest, so it is not listed.
            var full = false;
            first = true;
            if (job.Mode == "takeAll")
                foreach (var kv in after)
                {
                    if (kv.Value <= 0) continue;
                    full = true;
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append("{\"prefab\":").Append(Json.Str(kv.Key))
                        .Append(",\"amount\":").Append(Containers.N(kv.Value))
                        .Append(",\"reason\":\"target_full\"}");
                }
            sb.Append(']');
            AppendTransferTail(sb, job, from, to, full);
            return sb.ToString();
        }

        private static Dictionary<string, int> CountByPrefab(Inventory inv)
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in inv.GetAllItems())
            {
                var prefab = Containers.ItemPrefab(item);
                counts.TryGetValue(prefab, out var n);
                counts[prefab] = n + item.m_stack;
            }
            return counts;
        }

        // Move up to `want` units of `item` from `from` into `to`: onto existing stacks first,
        // then into an empty slot. Returns the units moved.
        private static int MoveOne(Inventory from, Inventory to, ItemDrop.ItemData item, int want)
        {
            var before = item.m_stack;
            if (want >= before)
            {
                // Whole stack: the same call the GUI's shift-click uses. Inventory.AddItem tops
                // up existing stacks unit by unit, then places this very ItemData (durability,
                // variant, crafter, custom data kept) in an empty slot; on a full target it
                // leaves the remainder in `from`. Fires Changed on both inventories.
                to.MoveItemToThis(from, item);
                return from.ContainsItem(item) ? before - item.m_stack : before;
            }

            // Part of a stack: the GUI's split path, slot by slot. MoveItemToThis(from, item,
            // amount, x, y) adds to a same-type stack at (x, y) or puts a Clone of the item
            // (all fields kept) with `amount` into an empty (x, y).
            var left = want;
            foreach (var target in new List<ItemDrop.ItemData>(to.GetAllItems()))
            {
                if (left <= 0) break;
                if (target == item || !target.IsSameType(item)) continue;
                var space = target.m_shared.m_maxStackSize - target.m_stack;
                if (space <= 0) continue;
                var n = Math.Min(space, left);
                var stackBefore = item.m_stack;
                to.MoveItemToThis(from, item, n, target.m_gridPos.x, target.m_gridPos.y);
                left -= stackBefore - item.m_stack;
            }
            if (left > 0 && FindEmptySlot(to, item, out var x, out var y))
            {
                var stackBefore = item.m_stack;
                to.MoveItemToThis(from, item, left, x, y);
                left -= stackBefore - item.m_stack;
            }
            return want - left;
        }

        // Mirror of Inventory.FindEmptySlot(TopFirst(item)): weapons/tools/etc fill from the
        // top row, everything else from the bottom row.
        private static bool FindEmptySlot(Inventory inv, ItemDrop.ItemData item, out int x, out int y)
        {
            var t = item.m_shared.m_itemType;
            var topFirst = item.IsWeapon() || t == ItemDrop.ItemData.ItemType.Tool ||
                           t == ItemDrop.ItemData.ItemType.Shield || t == ItemDrop.ItemData.ItemType.Utility ||
                           t == ItemDrop.ItemData.ItemType.Misc || t == ItemDrop.ItemData.ItemType.Trinket;
            var w = inv.GetWidth();
            var h = inv.GetHeight();
            for (var i = 0; i < h; i++)
            {
                var row = topFirst ? i : h - 1 - i;
                for (var col = 0; col < w; col++)
                {
                    if (inv.GetItemAt(col, row) != null) continue;
                    x = col;
                    y = row;
                    return true;
                }
            }
            x = y = -1;
            return false;
        }
    }
}

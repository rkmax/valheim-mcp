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
    ///     remove_piece / repair_piece: the hammer's middle click and its repair click on a piece.
    ///
    ///     Repair is the game's own private <c>Player.Repair(tool, piece)</c>, run on the piece the
    ///     job names by setting <c>m_hoveringPiece</c> (what <c>UpdateWearNTearHover</c> sets from
    ///     the camera ray) just before the call: build-station range, ward access,
    ///     <c>WearNTear.Repair</c>, stamina, eitr and tool durability are all the game's.
    ///
    ///     <c>Player.RemovePiece</c> picks its piece with a camera raycast, so its body is
    ///     replicated on the named piece instead: <c>m_canBeRemoved</c>, no-build zones, ward
    ///     access, the private <c>CheckCanRemovePiece</c> (build station in range),
    ///     <c>Piece.CanBeRemoved</c> (non-empty chests and loaded ships refuse),
    ///     <c>IRemoved.OnRemoved</c> and <c>WearNTear.Remove</c> (which returns the resources),
    ///     plus what the input path around it pays: the remove delay, the attack-stamina gate,
    ///     <c>GetBuildStamina</c>, the tool's <c>GetPlaceDurability</c>, noise, the build skill's
    ///     remove debt and the removal stat. Both need a hammer-type tool, which the job equips
    ///     when it is carried but not in hand, as the build menu requires.
    /// </summary>
    internal static partial class Actions
    {
        private const int PieceJobTimeoutMs = 8000;
        // remove_piece pickup: how long the drops get to fall and come to rest, and how far from the
        // removed piece a new drop still counts as its own (DropResources spawns them at the piece).
        private const int PickupSettleMs = 1500;
        private const float PickupRadius = 8f;

        private static readonly AccessTools.FieldRef<List<ItemDrop>> ItemDropInstancesRef =
            AccessTools.StaticFieldRefAccess<List<ItemDrop>>(AccessTools.Field(typeof(ItemDrop), "s_instances"));

        private static readonly AccessTools.FieldRef<Player, Piece> HoveringPieceRef =
            AccessTools.FieldRefAccess<Player, Piece>("m_hoveringPiece");
        private static readonly AccessTools.FieldRef<Player, int> BuildRemoveDebtRef =
            AccessTools.FieldRefAccess<Player, int>("m_buildRemoveDebt");
        private static readonly AccessTools.FieldRef<Character, ZSyncAnimation> ZanimRef =
            AccessTools.FieldRefAccess<Character, ZSyncAnimation>("m_zanim");
        private static readonly MethodInfo PlayerRepair = AccessTools.Method(typeof(Player), "Repair",
            new[] { typeof(ItemDrop.ItemData), typeof(Piece) });
        private static readonly MethodInfo PlayerCheckCanRemovePiece = AccessTools.Method(typeof(Player), "CheckCanRemovePiece");
        private static readonly MethodInfo PlayerGetBuildStamina = AccessTools.Method(typeof(Player), "GetBuildStamina");
        private static readonly MethodInfo PlayerGetPlaceDurability = AccessTools.Method(typeof(Player), "GetPlaceDurability");
        private static readonly FieldInfo PlayerBuildPieces = AccessTools.Field(typeof(Player), "m_buildPieces");

        private sealed class PieceJob : Job
        {
            public string Id;
            public Vector3? Point;
            public bool Repair;
            public bool Pickup;
            public int Step; // 0 resolve + equip, 1 wait for place mode, 2 act, 3 pick up the drops
            public GameObject Root;
            public ItemDrop.ItemData Tool;
            public string Error;
            public string Body;
            // pickup: drops already near the piece before the removal, the removal's own drops by
            // instance id with their item and stack, what was picked, and the removal's reply fields.
            public HashSet<int> DropsBefore;
            public Dictionary<int, ItemDrop> Drops;
            public Dictionary<int, KeyValuePair<string, int>> DropItems;
            public List<string> Picked;
            public long RemovedMs;
            public string RemovedName;
            public Vector3 RemovedAt;
            public List<string> Messages;
        }

        /// <summary>HTTP-thread side: run remove_piece / repair_piece and block until it stops.</summary>
        public static string PieceAction(string id, Vector3? point, bool repair, bool pickup = false)
        {
            var job = new PieceJob { Id = id, Point = point, Repair = repair, Pickup = pickup && !repair };
            if (!Begin(job)) return Json.Error("busy");
            if (!Await(job, PieceJobTimeoutMs)) return Json.Error("timed out waiting for the game to tick");
            return job.Error ?? job.Body ?? Interaction.Err(job.Stopped, null);
        }

        // Caller holds Gate.
        private static void TickPiece(PieceJob job)
        {
            var p = Player.m_localPlayer;
            if (p == null)
            {
                FailPiece(job, "not_in_game", null);
                return;
            }
            if (job.Clock.ElapsedMilliseconds > PieceJobTimeoutMs)
            {
                FailPiece(job, "timeout", job.Step == 1 ? "the hammer did not come into hand" : null);
                return;
            }
            switch (job.Step)
            {
                case 0:
                {
                    var err = Interaction.Resolve<Piece>(p, job.Id, job.Point, out var root);
                    if (err != null)
                    {
                        job.Error = err;
                        Finish(job, "error");
                        return;
                    }
                    if (PieceOf(root) == null)
                    {
                        // An id resolves to any loaded object (a grown vine, a pickable, a tree); only
                        // a Piece is the hammer's to remove or repair. Not "gone": the object is there.
                        FailPiece(job, "unsupported", Interaction.PrefabOf(root) + " is not a built piece " +
                                                      "(no Piece component), so the hammer cannot " +
                                                      (job.Repair ? "repair" : "remove") + " it");
                        return;
                    }
                    job.Root = root;
                    job.Tool = FindHammer(p, job.Repair);
                    if (job.Tool == null)
                    {
                        FailPiece(job, "no_tool", "carry a hammer (a tool whose build menu can " +
                                                   (job.Repair ? "repair" : "remove pieces") + ")");
                        return;
                    }
                    if (!p.IsItemEquiped(job.Tool)) p.EquipItem(job.Tool);
                    job.Step = 1;
                    return;
                }
                case 1:
                    if (p.IsItemEquiped(job.Tool) && p.InPlaceMode()) job.Step = 2;
                    return;
                case 3:
                    TickPickup(job, p);
                    return;
                default:
                    if (p.InAttack() || p.InDodge()) return;
                    // The input path's gates: remove / place delay since the last tool use.
                    var delay = job.Repair ? p.m_placeDelay : p.m_removeDelay;
                    if (Time.time - LastToolUseTimeRef(p) <= delay) return;
                    if (job.Repair) RepairNow(job, p);
                    else RemoveNow(job, p);
                    return;
            }
        }

        private static ItemDrop.ItemData FindHammer(Player p, bool repair)
        {
            ItemDrop.ItemData found = null;
            foreach (var item in p.GetInventory().GetAllItems())
            {
                var table = item.m_shared.m_buildPieces;
                if (table == null) continue;
                var ok = repair ? HasRepairPiece(table) : table.m_canRemovePieces;
                if (!ok) continue;
                if (found == null || p.IsItemEquiped(item)) found = item;
            }
            return found;
        }

        private static bool HasRepairPiece(PieceTable table)
        {
            foreach (var go in table.m_pieces)
            {
                var piece = go != null ? go.GetComponent<Piece>() : null;
                if (piece != null && piece.m_repairPiece) return true;
            }
            return false;
        }

        private static Piece PieceOf(GameObject root)
        {
            return root.GetComponent<Piece>() ?? root.GetComponentInChildren<Piece>();
        }

        private static string ReachError(Player p, Piece piece)
        {
            // RemovePiece and UpdateWearNTearHover: the hit point closer than m_maxPlaceDistance.
            var d = InteractReach.FromEye(p, piece.gameObject);
            return d < p.m_maxPlaceDistance
                ? null
                : Containers.N(d) + " m from the player's eye (reach " + Containers.N(p.m_maxPlaceDistance) + " m); walk to it first";
        }

        private static void RepairNow(PieceJob job, Player p)
        {
            var piece = job.Root != null ? PieceOf(job.Root) : null;
            if (piece == null)
            {
                FailPiece(job, "gone", null);
                return;
            }
            var wnt = piece.GetComponent<WearNTear>();
            if (wnt == null)
            {
                FailPiece(job, "unsupported", Interaction.PrefabOf(job.Root) + " has no health to repair");
                return;
            }
            var reach = ReachError(p, piece);
            if (reach != null)
            {
                FailPiece(job, "too_far", reach);
                return;
            }
            if (!p.HaveStamina(job.Tool.m_shared.m_attack.m_attackStamina))
            {
                FailPiece(job, "no_stamina", null);
                return;
            }
            var before = wnt.GetHealthPercentage();
            LookToward(p, piece.transform.position, true);
            Interaction.BeginCapture();
            try
            {
                HoveringPieceRef(p) = piece;
                PlayerRepair.Invoke(p, new object[] { job.Tool, piece });
            }
            finally
            {
                job.Body = PieceBody(job, p, piece, wnt.GetHealthPercentage() > before ? "repaired" : "not_repaired",
                    before, wnt.GetHealthPercentage(), Interaction.EndCapture());
            }
            Finish(job, "done");
        }

        private static void RemoveNow(PieceJob job, Player p)
        {
            var piece = job.Root != null ? PieceOf(job.Root) : null;
            if (piece == null)
            {
                FailPiece(job, "gone", null);
                return;
            }
            var reach = ReachError(p, piece);
            if (reach != null)
            {
                FailPiece(job, "too_far", reach);
                return;
            }
            if (!p.HaveStamina(job.Tool.m_shared.m_attack.m_attackStamina))
            {
                FailPiece(job, "no_stamina", null);
                return;
            }
            var wnt = piece.GetComponent<WearNTear>();
            Interaction.BeginCapture();
            string refused = null;
            try
            {
                // UpdatePlacement's tool check: feasts and dropped-item pieces need m_canRemoveFeasts.
                var table = job.Tool.m_shared.m_buildPieces;
                var feastLike = piece.GetComponent<Feast>() != null ||
                                (piece.GetComponent<ItemDrop>() is ItemDrop drop && drop.IsPiece());
                if (feastLike ? !table.m_canRemoveFeasts : !table.m_canRemovePieces) refused = "wrong_tool";
                else if (!piece.m_canBeRemoved) refused = "cannot_be_removed";
                else if (Location.IsInsideNoBuildLocation(piece.transform.position))
                {
                    p.Message(MessageHud.MessageType.Center, "$msg_nobuildzone");
                    refused = "no_build_zone";
                }
                else if (!PrivateArea.CheckAccess(piece.transform.position))
                {
                    p.Message(MessageHud.MessageType.Center, "$msg_privatezone");
                    refused = "private_zone";
                }
                else if (!(PlayerCheckCanRemovePiece.Invoke(p, new object[] { piece }) is bool can && can))
                    refused = "missing_station";
                else if (piece.GetComponent<ZNetView>() == null) refused = "cannot_be_removed";
                else if (!piece.CanBeRemoved())
                {
                    p.Message(MessageHud.MessageType.Center, "$msg_cantremovenow");
                    refused = "cannot_remove_now";
                }
                else if (wnt == null) refused = "unsupported";

                if (refused == null)
                {
                    var name = piece.m_name;
                    var pos = piece.transform.position;
                    if (job.Pickup) job.DropsBefore = DropIdsNear(pos);
                    LookToward(p, pos, true);
                    piece.GetComponent<IRemoved>()?.OnRemoved();
                    wnt.Remove();
                    // The hammer input path around RemovePiece.
                    var tool = job.Tool;
                    p.FaceLookDirection();
                    ZanimRef(p)?.SetTrigger(tool.m_shared.m_attack.m_attackAnimation);
                    LastToolUseTimeRef(p) = Time.time;
                    p.AddNoise(50f);
                    if (PlayerGetBuildStamina.Invoke(p, null) is float stamina) p.UseStamina(stamina);
                    if (PlayerBuildPieces.GetValue(p) is PieceTable built && built.m_skill != Skills.SkillType.None &&
                        BuildRemoveDebtRef(p) < 20)
                    {
                        BuildRemoveDebtRef(p)++;
                        if (built.m_skill == Skills.SkillType.Crafting)
                            Game.instance.IncrementPlayerStat(PlayerStatType.BuildPiecesRemoved);
                    }
                    if (tool.m_shared.m_useDurability && PlayerGetPlaceDurability.Invoke(p, new object[] { tool }) is float wear)
                        tool.m_durability -= wear * Game.m_durabilityRate;
                    tool.m_shared.m_destroyEffect.Create(pos, Quaternion.identity, null, 1f, -1, p.GetZDOID());
                    if (job.Pickup)
                    {
                        // The drops fall from the piece for a moment; TickPickup takes them as they land.
                        job.Messages = new List<string> { Interaction.EndCapture() };
                        job.RemovedName = name;
                        job.RemovedAt = pos;
                        job.RemovedMs = job.Clock.ElapsedMilliseconds;
                        job.Drops = new Dictionary<int, ItemDrop>();
                        job.DropItems = new Dictionary<int, KeyValuePair<string, int>>();
                        job.Picked = new List<string>();
                        job.Step = 3;
                        return;
                    }
                    job.Body = PieceBody(job, p, null, "removed", float.NaN, float.NaN, Interaction.EndCapture(), name, pos);
                }
            }
            finally
            {
                if (job.Body == null && job.Step != 3)
                {
                    var messages = Interaction.EndCapture();
                    job.Error = "{\"ok\":false,\"error\":" + Json.Str(refused ?? "error") +
                                ",\"detail\":" + Json.Str(refused == "unsupported" ? "only WearNTear pieces are removed" : null) +
                                ",\"messages\":" + messages + "}";
                }
            }
            Finish(job, "done");
        }

        private static HashSet<int> DropIdsNear(Vector3 pos)
        {
            var ids = new HashSet<int>();
            foreach (var d in ItemDropInstancesRef())
                if (d != null && Vector3.Distance(d.transform.position, pos) <= PickupRadius) ids.Add(d.GetInstanceID());
            return ids;
        }

        // remove_piece pickup: the removal's new drops, picked with the Use press (ItemDrop.Interact,
        // so a full inventory or tar refuses as for a human) as each one is in reach and pickable,
        // until all are gone or PickupSettleMs has passed; the rest are listed with ids for interact.
        // A drop that vanishes without that press went to the game's own 2 m auto pickup (or another
        // player): it is listed in picked with by "auto".
        private static void TickPickup(PieceJob job, Player p)
        {
            foreach (var d in ItemDropInstancesRef())
            {
                if (d == null || job.DropsBefore.Contains(d.GetInstanceID()) || job.Drops.ContainsKey(d.GetInstanceID())) continue;
                if (Vector3.Distance(d.transform.position, job.RemovedAt) > PickupRadius) continue;
                job.Drops[d.GetInstanceID()] = d;
                job.DropItems[d.GetInstanceID()] = new KeyValuePair<string, int>(d.m_itemData.m_shared.m_name, d.m_itemData.m_stack);
            }
            foreach (var key in new List<int>(job.Drops.Keys))
            {
                var d = job.Drops[key];
                var nview = d != null ? d.GetComponent<ZNetView>() : null;
                if (nview == null || !nview.IsValid())
                {
                    AddPicked(job, key, "auto");
                    continue;
                }
                // ItemDrop.Pickup itself waits 0.5 s after the spawn and for ownership.
                if (p.InAttack() || p.InDodge() || !d.CanPickup() || Interaction.Guard(p, d.gameObject) != null) continue;
                Interaction.BeginCapture();
                try
                {
                    Interaction.Use(p, d, false, false);
                }
                finally
                {
                    job.Messages.Add(Interaction.EndCapture());
                }
                if (!nview.IsValid()) AddPicked(job, key, "use");
            }
            var elapsed = job.Clock.ElapsedMilliseconds - job.RemovedMs;
            // Done early once every drop seen is taken; with none seen yet, wait out the window
            // (a piece another peer owns drops its resources after the RPC round trip).
            if (elapsed < PickupSettleMs && !(job.Drops.Count == 0 && job.Picked.Count > 0)) return;

            var left = new StringBuilder("[");
            foreach (var d in job.Drops.Values)
            {
                if (d == null) continue;
                if (left.Length > 1) left.Append(',');
                var why = !d.CanPickup(false) ? "not_owner" : Interaction.Guard(p, d.gameObject) != null ? "too_far" : "not_picked";
                left.Append("{\"id\":").Append(Json.Str(Interaction.IdOf(d.gameObject)))
                    .Append(",\"item\":").Append(Json.Str(d.m_itemData.m_shared.m_name))
                    .Append(",\"stack\":").Append(Containers.N(d.m_itemData.m_stack))
                    .Append(",\"pos\":").Append(Containers.Vec(d.transform.position))
                    .Append(",\"distance\":").Append(Containers.N(InteractReach.FromEye(p, d.gameObject)))
                    .Append(",\"reason\":").Append(Json.Str(why)).Append('}');
            }
            left.Append(']');
            var body = PieceBody(job, p, null, "removed", float.NaN, float.NaN, MergeMessages(job.Messages), job.RemovedName, job.RemovedAt);
            job.Body = body.Substring(0, body.Length - 1) + ",\"picked\":[" + string.Join(",", job.Picked) + "],\"left\":" + left + "}";
            Finish(job, "done");
        }

        private static void AddPicked(PieceJob job, int key, string by)
        {
            var it = job.DropItems[key];
            job.Picked.Add("{\"item\":" + Json.Str(it.Key) + ",\"stack\":" + Containers.N(it.Value) + ",\"by\":" + Json.Str(by) + "}");
            job.Drops.Remove(key);
        }

        // Concatenates the JSON string arrays EndCapture returned.
        private static string MergeMessages(List<string> arrays)
        {
            var parts = new List<string>();
            foreach (var a in arrays)
                if (a.Length > 2) parts.Add(a.Substring(1, a.Length - 2));
            return "[" + string.Join(",", parts) + "]";
        }

        private static string PieceBody(PieceJob job, Player p, Piece piece, string result, float before, float after,
            string messages, string removedName = null, Vector3? removedAt = null)
        {
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"id\":").Append(Json.Str(job.Id ?? (piece != null ? Interaction.IdOf(piece.gameObject) : null)))
                .Append(",\"prefab\":").Append(Json.Str(piece != null ? Interaction.PrefabOf(piece.gameObject) : removedName))
                .Append(",\"result\":").Append(Json.Str(result));
            if (removedAt.HasValue) sb.Append(",\"pos\":").Append(Containers.Vec(removedAt.Value));
            if (!float.IsNaN(before))
                sb.Append(",\"healthBefore\":").Append(Containers.N(before)).Append(",\"healthAfter\":").Append(Containers.N(after));
            sb.Append(",\"tool\":").Append(Json.Str(Consume.PrefabName(job.Tool)))
                .Append(",\"toolDurability\":").Append(job.Tool.m_shared.m_useDurability ? Containers.N(job.Tool.m_durability) : "null")
                .Append(",\"stamina\":").Append(Containers.N(p.GetStamina()))
                .Append(",\"messages\":").Append(messages)
                .Append(",\"elapsedMs\":").Append(job.Clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture))
                .Append('}');
            return sb.ToString();
        }

        private static void FailPiece(PieceJob job, string error, string detail)
        {
            job.Error = Interaction.Err(error, detail);
            Finish(job, error);
        }
    }
}

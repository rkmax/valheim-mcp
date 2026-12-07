using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>What a <c>build</c> call asks for, parsed on the HTTP thread.</summary>
    internal sealed class BuildRequest
    {
        public string Piece;
        public readonly List<BuildTarget> Targets = new List<BuildTarget>();
        public bool DryRun;
        public float SnapTolerance;
        public bool NoSnap; // hold AltPlace while aiming: the ghost ignores snap points
        public int TimeoutMs;
    }

    internal sealed class BuildTarget
    {
        public float X, Z;
        public float Y = float.NaN; // NaN = ground height
        public float Rotation;      // compass degrees, snapped to the game's rotation steps
        public float Face = float.NaN; // compass degrees the aim ray travels horizontally; NaN = straight down
        public float Yaw = float.NaN;  // free piece yaw in degrees; NaN = Rotation in the game's steps
        public int AnchorSnap = -1;    // snap point of the new piece pinned to the aim point; -1 = the game's choice
        public Vector3? TargetPiece;   // position of an existing piece whose snap point TargetSnap is the aim point
        public int TargetSnap = -1;
        public string TargetId;        // targetSnap.id: the piece's ZDOID string, used instead of the nearest-piece lookup
        public Piece TargetPieceRef;   // resolved on the main thread
        public string TargetPieceId;   // resolved on the main thread: the id of the piece the snap point belongs to
        public string TargetPieceName; // resolved on the main thread
        public string TargetSnapName;
        public Vector3? TargetSnapPos;
        public Vector3? TargetOffset;  // targetSnap.offset (world metres) added to the snap point; null = none given
        public Vector3? TargetPoint;   // TargetSnapPos + TargetOffset: the aim point and the anchor's expected position
        public Vector3? Anchor;        // where the ghost's AnchorSnap point ended up
        public string Result;
        public string Detail;
        public Vector3? Ghost;
        public float GhostYaw = float.NaN;
        public Vector3? Placed;          // the pose Player.PlacePiece got for this point
        public float PlacedYaw = float.NaN;
    }

    /// <summary>
    ///     The <c>build</c> job: the <c>plant</c> job's placement path for any piece a carried build
    ///     tool lists (hammer: walls, floors, chests, stations, torches...; hoe: level, raise, pave
    ///     ground; cultivator: cultivate, plant). It equips the tool, selects the piece with
    ///     <c>Player.SetSelectedPiece</c> (refused unless the character has unlocked it), sets the
    ///     build rotation (<c>m_placeRotation</c>, the same 22.5° steps the scroll wheel turns),
    ///     points the placement ray straight down onto the target (the <c>PieceRayTest</c> prefix
    ///     the plant job uses), or horizontally along <c>face</c> for pieces hung on a side, and,
    ///     once <c>UpdatePlacementGhost</c> reports the ghost valid, presses Attack for one frame
    ///     inside <c>UpdatePlacement</c>, so <c>TryPlacePiece</c>, snapping, support, cost, stamina,
    ///     durability and skill are the game's. dryRun stops before the press and reports what the
    ///     ghost would do.
    /// </summary>
    internal static partial class Actions
    {
        public const int BuildMaxTargets = 50;
        public const int BuildDefaultMsPerTarget = 8000;
        private const int StaminaStallMs = 15000; // stamina not rising this long ends the wait (encumbered...)
        private const float TargetPieceRadius = 0.3f; // a targetSnap position matches a piece within this
        private const float TargetSnapTolerance = 0.02f; // anchor-to-target-snap distance accepted as attached
        internal const int LevelWalkTimeoutMs = 30000;  // a walk onto a built floor, at most
        private const int MinLevelWalkMs = 5000;       // job time below which a floor walk is not started
        internal const int BuildWalkReserveMs = 3000;   // job time kept for aiming and placing after a walk
        internal const int StraightWalkTimeoutMs = 15000; // the straight walk toward a target, at most
        private const float FloatUlp = 1.1920929e-7f;  // 2^-23: float spacing relative to magnitude

        // Main thread: the ghost's position right before the game's snapping moved it
        // (FindClosestSnapPoints, skipped with AltPlace) in the last UpdatePlacementGhost.
        private static bool _preSnapSet;
        private static Vector3 _preSnap;
        // Under Gate: the pose of the piece the build job's click placed.
        private static bool _placedSet;
        private static Vector3 _placedPos;
        private static Quaternion _placedRot;

        private static readonly AccessTools.FieldRef<Player, int> PlaceRotationRef =
            AccessTools.FieldRefAccess<Player, int>("m_placeRotation");
        private static readonly AccessTools.FieldRef<Player, float> PlaceRotationDegreesRef =
            AccessTools.FieldRefAccess<Player, float>("m_placeRotationDegrees");

        private sealed class BuildJob : Job
        {
            public override MoveJob NestedWalk => Walk;
            public override bool WatchesInput => true;
            public override bool UsesPlacementHooks => true;
            public BuildRequest Request;
            public Player Player;
            public PlantStep Step = PlantStep.Resolve;
            public ItemDrop.ItemData Tool;
            public Piece Piece;
            public string Error;
            public int Index;
            public MoveJob Walk;
            public long StepSinceMs;
            public long StaminaWaitedMs;                 // total time spent waiting for stamina to regenerate
            public long RestTickMs, RestRiseMs;          // last Rest tick; last time stamina rose
            public float RestStamina;                    // stamina at that rise
            public int AimFrame;
            public float ToolUseBefore;
            public int Attempts;
            public int Unreachable;
            public bool LevelWalk; // the current walk follows a navmesh path onto a built floor
            public string Body;
        }

        /// <summary>HTTP-thread side: run the build job and block until it stops.</summary>
        public static string Build(BuildRequest req)
        {
            var job = new BuildJob { Request = req };
            if (!Begin(job)) return Json.Error("busy");
            if (!Await(job, req.TimeoutMs)) return Json.Error("timed out waiting for the game to tick");
            if (job.Piece == null || (job.Error != null && job.Index == 0))
                return Json.Error(job.Error ?? job.Stopped);
            return job.Body ?? BuildJson(job, false);
        }

        // Caller holds Gate.
        private static void TickBuild(BuildJob job)
        {
            var p = Player.m_localPlayer;
            if (p == null || (job.Player != null && job.Player != p))
            {
                FinishBuild(job, "not_in_game");
                return;
            }
            job.Player = p;
            if (p.IsDead())
            {
                FinishBuild(job, "dead");
                return;
            }
            var now = job.Clock.ElapsedMilliseconds;
            if (now > job.Request.TimeoutMs)
            {
                FinishBuild(job, "timeout");
                return;
            }
            var targets = job.Request.Targets;

            switch (job.Step)
            {
                case PlantStep.Resolve:
                {
                    job.Error = ResolveBuild(job, p);
                    if (job.Error != null)
                    {
                        Finish(job, "error");
                        return;
                    }
                    if (!p.IsItemEquiped(job.Tool)) p.EquipItem(job.Tool);
                    EnterBuild(job, PlantStep.Equip);
                    return;
                }
                case PlantStep.Equip:
                    if (!p.IsItemEquiped(job.Tool) || !p.InPlaceMode())
                    {
                        if (now - job.StepSinceMs > 3000) FailBuild(job, "could not equip " + Consume.PrefabName(job.Tool));
                        return;
                    }
                    if (!p.SetSelectedPiece(job.Piece))
                    {
                        FailBuild(job, "'" + job.Piece.gameObject.name + "' is not unlocked for this character");
                        return;
                    }
                    EnterBuild(job, PlantStep.Next);
                    return;
                case PlantStep.Next:
                {
                    if (job.Index >= targets.Count)
                    {
                        FinishBuild(job, "completed");
                        return;
                    }
                    var t = targets[job.Index];
                    if (t.AnchorSnap >= 0)
                    {
                        var count = SnapPointCount(job.Piece);
                        if (t.AnchorSnap >= count)
                        {
                            t.Detail = job.Piece.gameObject.name + " has " + count + " snap points";
                            SkipBuild(job, "bad_anchor_snap");
                            return;
                        }
                    }
                    if (t.TargetPiece.HasValue && !t.TargetSnapPos.HasValue)
                    {
                        var miss = ResolveTargetSnap(t);
                        if (miss != null)
                        {
                            SkipBuild(job, miss);
                            return;
                        }
                    }
                    if (float.IsNaN(t.Y))
                    {
                        if (!ZoneSystem.instance.GetGroundHeight(new Vector3(t.X, 0f, t.Z), out var gy))
                        {
                            SkipBuild(job, "no_ground");
                            return;
                        }
                        t.Y = gy;
                    }
                    var target = new Vector3(t.X, t.Y, t.Z);
                    var reach = Reach(p, target);
                    if (reach == 0 || (reach < 0 && job.Request.DryRun))
                    {
                        EnterBuild(job, PlantStep.Aim);
                        return;
                    }
                    // A dry run never moves the player: a point out of reach is reported, not walked to.
                    if (job.Request.DryRun)
                    {
                        t.Detail = "dryRun does not walk; out of placement reach from where the player stands";
                        SkipBuild(job, "out_of_reach");
                        return;
                    }
                    // Out of reach, over a built floor more than 1 m above the ground (the first piece
                    // surface within 6 m under it): walk onto that floor over floors, stairs and ladders
                    // (navmesh path, as move_to with y), when the navmesh has a full path there and the
                    // job has the time for it. Anything else walks straight, as before.
                    StartBuildWalk(job, p, t, target, ElevatedFloorY(p, target), now);
                    return;
                }
                case PlantStep.Walk:
                {
                    TickMove(job.Walk);
                    var stopped = job.Walk.Stopped;
                    if (stopped == null) return;
                    job.Walk = null;
                    if (stopped == "dead" || stopped == "not_in_game")
                    {
                        FinishBuild(job, stopped);
                        return;
                    }
                    var t = targets[job.Index];
                    var at = new Vector3(t.X, t.Y, t.Z);
                    if (Reach(p, at) == 0)
                    {
                        EnterBuild(job, PlantStep.Aim);
                        return;
                    }
                    if (job.LevelWalk)
                    {
                        // The path over floors did not bring the target into reach: try the straight walk.
                        StartBuildWalk(job, p, t, at, float.NaN, now);
                        return;
                    }
                    t.Detail = "walk " + stopped;
                    SkipBuild(job, "unreachable");
                    if (++job.Unreachable >= MaxConsecutiveUnreachable) FinishBuild(job, "stuck");
                    return;
                }
                case PlantStep.Rest:
                    job.StaminaWaitedMs += now - job.RestTickMs;
                    job.RestTickMs = now;
                    // Wait until the next placement is affordable; stop only when stamina stops rising.
                    if (p.HaveStamina(job.Tool.m_shared.m_attack.m_attackStamina)) EnterBuild(job, PlantStep.Aim);
                    else if (p.GetStamina() > job.RestStamina + 0.001f)
                    {
                        job.RestStamina = p.GetStamina();
                        job.RestRiseMs = now;
                    }
                    else if (now - job.RestRiseMs > StaminaStallMs) FinishBuild(job, "no_stamina");
                    return;
                case PlantStep.Aim:
                {
                    var tool = job.Tool;
                    if (!p.IsItemEquiped(tool) || !p.InPlaceMode())
                    {
                        FailBuild(job, "the build tool was unequipped");
                        return;
                    }
                    if (tool.m_shared.m_useDurability && tool.m_durability <= 0f)
                    {
                        FinishBuild(job, "tool_broken");
                        return;
                    }
                    if (!job.Request.DryRun && !p.NoCostCheat() && !p.HaveRequirements(job.Piece, Player.RequirementMode.CanBuild))
                    {
                        FinishBuild(job, "out_of_materials");
                        return;
                    }
                    if (!job.Request.DryRun && !p.HaveStamina(tool.m_shared.m_attack.m_attackStamina))
                    {
                        EnterBuild(job, PlantStep.Rest);
                        job.RestTickMs = job.RestRiseMs = job.StepSinceMs;
                        job.RestStamina = p.GetStamina();
                        return;
                    }
                    if (p.GetSelectedPiece() == null || p.GetSelectedPiece().gameObject.name != job.Piece.gameObject.name)
                        p.SetSelectedPiece(job.Piece);
                    var t = targets[job.Index];
                    var step = PlaceRotationDegreesRef(p);
                    PlaceRotationRef(p) = ((int)Math.Round(t.Rotation / step) % 16 + 16) % 16;
                    var target = new Vector3(t.X, t.Y, t.Z);
                    _aim = target;
                    _aimDir = float.IsNaN(t.Face) ? Vector3.down : Quaternion.Euler(0f, t.Face, 0f) * Vector3.forward;
                    _hasAim = true;
                    _noSnap = job.Request.NoSnap;
                    _yaw = t.Yaw;
                    _anchorSnap = t.AnchorSnap;
                    _hasSnapTarget = t.TargetSnapPos.HasValue;
                    _snapTargetCenter = t.TargetPiece ?? target;
                    _snapTargetPiece = t.TargetSnapPos.HasValue ? t.TargetPieceRef : null;
                    LookToward(p, target, true);
                    job.AimFrame = Time.frameCount;
                    EnterBuild(job, PlantStep.AwaitGhost);
                    return;
                }
                case PlantStep.AwaitGhost:
                {
                    if (Time.frameCount < job.AimFrame + 2) return;
                    if (!job.Request.DryRun && Time.time - LastToolUseTimeRef(p) <= p.m_placeDelay + 0.05f) return;
                    var t = targets[job.Index];
                    var ghost = PlacementGhostRef(p);
                    if (ghost != null)
                    {
                        t.Ghost = ghost.transform.position;
                        t.GhostYaw = ghost.transform.rotation.eulerAngles.y;
                    }
                    var status = PlacementStatusRef(p);
                    if (status != Player.PlacementStatus.Valid)
                    {
                        SkipBuild(job, StatusName(status));
                        return;
                    }
                    if (ghost == null)
                    {
                        SkipBuild(job, "no_ghost");
                        return;
                    }
                    var gp = ghost.transform.position;
                    var snapMove = _preSnapSet ? Vector3.Distance(gp, _preSnap) : 0f;
                    // Rounding of that distance: a few float steps at the ghost's coordinates
                    // (about 0.005 m at 10000 m from the origin), never below 1e-4 m.
                    var snapEps = Mathf.Max(1e-4f, 4f * FloatUlp * Mathf.Max(Mathf.Abs(gp.x), Mathf.Max(Mathf.Abs(gp.y), Mathf.Abs(gp.z))));
                    if (t.AnchorSnap >= 0)
                    {
                        var snaps = new List<Transform>();
                        ghost.GetComponent<Piece>().GetSnapPoints(snaps);
                        if (t.AnchorSnap < snaps.Count) gp = snaps[t.AnchorSnap].position;
                        t.Anchor = gp;
                    }
                    if (t.TargetSnapPos.HasValue)
                    {
                        var off = Vector3.Distance(gp, t.TargetPoint ?? t.TargetSnapPos.Value);
                        if (off > TargetSnapTolerance)
                        {
                            t.Detail = "anchor " + off.ToString("0.###", CultureInfo.InvariantCulture) + " m from the target snap point";
                            SkipBuild(job, "target_snap_missed");
                            return;
                        }
                    }
                    else if (new Vector2(gp.x - t.X, gp.z - t.Z).magnitude > job.Request.SnapTolerance)
                    {
                        SkipBuild(job, "snapped_away");
                        return;
                    }
                    // The game's snapping moves the ghost by at most its 0.5 m snap radius, in any
                    // direction: up or down too, which the XZ check above cannot see.
                    else if (snapMove > job.Request.SnapTolerance + snapEps)
                    {
                        t.Detail = "the game's snapping moved the ghost " + snapMove.ToString("0.###", CultureInfo.InvariantCulture) + " m";
                        SkipBuild(job, "snapped_away");
                        return;
                    }
                    if (job.Request.DryRun)
                    {
                        SkipBuild(job, "ok");
                        return;
                    }
                    job.ToolUseBefore = LastToolUseTimeRef(p);
                    job.Attempts++;
                    _placedSet = false;
                    _pendingClick = true;
                    _clickConsumed = false;
                    EnterBuild(job, PlantStep.Confirm);
                    return;
                }
                case PlantStep.Confirm:
                {
                    var t = targets[job.Index];
                    if (LastToolUseTimeRef(p) > job.ToolUseBefore)
                    {
                        t.Result = "placed";
                        if (_placedSet)
                        {
                            t.Placed = _placedPos;
                            t.PlacedYaw = _placedRot.eulerAngles.y;
                        }
                        job.Index++;
                        job.Attempts = 0;
                        job.Unreachable = 0;
                        EnterBuild(job, PlantStep.Next);
                        return;
                    }
                    var waited = now - job.StepSinceMs;
                    if (!_clickConsumed)
                    {
                        if (waited > ClickConsumeTimeoutMs) FinishBuild(job, "input_blocked");
                        return;
                    }
                    if (waited <= PlaceConfirmTimeoutMs) return;
                    if (job.Attempts < MaxPlaceAttempts)
                    {
                        EnterBuild(job, PlantStep.AwaitGhost);
                        return;
                    }
                    t.Detail = StatusName(PlacementStatusRef(p));
                    SkipBuild(job, "not_placed");
                    return;
                }
            }
        }

        // The piece and the carried tool that lists it (the equipped one first). Error or null.
        private static string ResolveBuild(BuildJob job, Player p)
        {
            var name = job.Request.Piece;
            var all = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var item in p.GetInventory().GetAllItems())
            {
                var table = item.m_shared.m_buildPieces;
                if (table == null) continue;
                foreach (var go in table.m_pieces)
                {
                    if (go == null) continue;
                    all.Add(go.name);
                    if (!string.Equals(go.name, name, StringComparison.OrdinalIgnoreCase)) continue;
                    var piece = go.GetComponent<Piece>();
                    if (piece == null) continue;
                    if (job.Tool == null || p.IsItemEquiped(item))
                    {
                        job.Tool = item;
                        job.Piece = piece;
                    }
                }
            }
            if (job.Piece != null) return null;
            if (all.Count == 0) return "no carried tool builds anything (carry a hammer, hoe or cultivator)";
            var close = new List<string>();
            foreach (var n in all)
                if (n.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0 && close.Count < 60) close.Add(n);
            return close.Count > 0
                ? "unknown piece '" + name + "'; did you mean: " + string.Join(", ", close)
                : "unknown piece '" + name + "' (" + all.Count + " pieces on the carried tools, e.g. " +
                  string.Join(", ", new List<string>(all).GetRange(0, Math.Min(40, all.Count))) + ")";
        }

        private static int SnapPointCount(Piece piece)
        {
            var snaps = new List<Transform>();
            piece.GetSnapPoints(snaps);
            return snaps.Count;
        }

        // targetSnap: the piece with id TargetId, else the placed piece nearest TargetPiece (within TargetPieceRadius), and the world
        // position of its snap point TargetSnap, which becomes the aim point. Skip result or null.
        private static string ResolveTargetSnap(BuildTarget t)
        {
            Piece best = null;
            if (t.TargetId != null)
            {
                var parts = t.TargetId.Split(':');
                if (parts.Length != 2 ||
                    !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var user) ||
                    !uint.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var num))
                {
                    t.Detail = t.TargetId + " is not a piece id (\"<userID>:<id>\", as inspect_pieces returns)";
                    return "no_target_piece";
                }
                var go = ZNetScene.instance != null ? ZNetScene.instance.FindInstance(new ZDOID(user, num)) : null;
                best = go != null ? go.GetComponent<Piece>() : null;
                if (best == null)
                {
                    t.Detail = "no loaded piece with id " + t.TargetId;
                    return "no_target_piece";
                }
            }
            else
            {
                var pieces = new List<Piece>();
                Piece.GetAllPiecesInRadius(t.TargetPiece.Value, TargetPieceRadius, pieces);
                var bestD = float.MaxValue;
                foreach (var pc in pieces)
                {
                    if (pc == null) continue;
                    var d = Vector3.Distance(pc.transform.position, t.TargetPiece.Value);
                    if (d < bestD)
                    {
                        best = pc;
                        bestD = d;
                    }
                }
                if (best == null)
                {
                    t.Detail = "no piece within " + N(TargetPieceRadius) + " m of the targetSnap position";
                    return "no_target_piece";
                }
            }
            t.TargetPieceRef = best;
            t.TargetPieceId = Interaction.IdOf(best.gameObject);
            t.TargetPieceName = Utils.GetPrefabName(best.gameObject);
            t.TargetPiece = best.transform.position;
            var snaps = new List<Transform>();
            best.GetSnapPoints(snaps);
            if (t.TargetSnap >= snaps.Count)
            {
                t.Detail = t.TargetPieceName + " has " + snaps.Count + " snap points";
                return "bad_target_snap";
            }
            var s = snaps[t.TargetSnap];
            t.TargetSnapName = s.name;
            t.TargetSnapPos = s.position;
            var point = s.position + (t.TargetOffset ?? Vector3.zero);
            t.TargetPoint = point;
            t.X = point.x;
            t.Y = point.y;
            t.Z = point.z;
            return null;
        }

        /// <summary>
        ///     The built floor a build target sits over: the first piece surface up to 6 m under the
        ///     target, when it is more than 1 m above the ground there; NaN otherwise, and inside a
        ///     dungeon. An out-of-reach target over such a floor is walked to along a navmesh path
        ///     onto it (<see cref="StartBuildWalk" />). Main thread.
        /// </summary>
        internal static float ElevatedFloorY(Player p, Vector3 target)
        {
            if (!p.InInterior() && ZoneSystem.instance.GetGroundHeight(target, out var gy) &&
                Physics.Raycast(target + Vector3.up * 0.5f, Vector3.down, out var hit, 6.5f,
                    LayerMask.GetMask("piece"), QueryTriggerInteraction.Ignore) &&
                hit.point.y > gy + 1f)
                return hit.point.y;
            return float.NaN;
        }

        // Walk toward an out-of-reach target: straight (stop 2 m short, or step back from a target too
        // close), or onto the floor at floorY along a navmesh path when floorY is set, the path is full
        // and the job has the time left for it. The floor walk ends StraightWalkTimeoutMs +
        // BuildWalkReserveMs before the job's timeout, so the straight walk it falls back to still gets
        // its full time, and aiming and placing still fit.
        private static void StartBuildWalk(BuildJob job, Player p, BuildTarget t, Vector3 target, float floorY, long now)
        {
            var left = job.Request.TimeoutMs - now - BuildWalkReserveMs - StraightWalkTimeoutMs;
            var pos = p.transform.position;
            Vector3 walkTo;
            float stop;
            if (Reach(p, target) > 0)
            {
                walkTo = target;
                stop = PlantWalkStopDistance;
            }
            else
            {
                var away = new Vector3(pos.x - t.X, 0f, pos.z - t.Z);
                if (away.sqrMagnitude < 1e-4f) away = -p.transform.forward;
                walkTo = target + away.normalized * PlantWalkStopDistance;
                stop = 0.3f;
            }
            job.Walk = new MoveJob
            {
                Target = new Vector3(walkTo.x, 0f, walkTo.z), StopDistance = stop, Run = false,
                TimeoutMs = StraightWalkTimeoutMs, Distance = float.NaN
            };
            job.LevelWalk = false;
            if (!float.IsNaN(floorY) && left >= MinLevelWalkMs &&
                Navigation.Query(walkTo.x, floorY, walkTo.z, Pathfinding.AgentType.Humanoid, out var lp, true) == null && lp.Full)
            {
                job.Walk.Waypoints = lp.Waypoints;
                job.Walk.Path = lp;
                job.Walk.Levels = true;
                job.Walk.TimeoutMs = (int)Math.Min(LevelWalkTimeoutMs, left);
                job.LevelWalk = true;
            }
            EnterBuild(job, PlantStep.Walk);
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Player), "UpdatePlacementGhost")]
        private static void Player_UpdatePlacementGhost_SnapPrefix()
        {
            _preSnapSet = false;
        }

        // build's snap guard: where UpdatePlacementGhost had posed the ghost before snapping it.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Player), "FindClosestSnapPoints")]
        private static void Player_FindClosestSnapPoints_Prefix(Player __instance, Transform ghost)
        {
            if (__instance != Player.m_localPlayer || ghost == null) return;
            _preSnap = ghost.position;
            _preSnapSet = true;
        }

        // The pose a build job's click placed its piece at (TryPlacePiece: the ghost's transform).
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Player), nameof(Player.PlacePiece))]
        private static void Player_PlacePiece_Prefix(Player __instance, Vector3 pos, Quaternion rot)
        {
            if (!_inUpdatePlacement || __instance != Player.m_localPlayer) return;
            lock (Gate)
            {
                if (!_hasAim || !_clickConsumed) return;
                _placedPos = pos;
                _placedRot = rot;
                _placedSet = true;
            }
        }

        private static void EnterBuild(BuildJob job, PlantStep step)
        {
            job.Step = step;
            job.StepSinceMs = job.Clock.ElapsedMilliseconds;
        }

        private static void SkipBuild(BuildJob job, string result)
        {
            job.Request.Targets[job.Index].Result = result;
            job.Index++;
            job.Attempts = 0;
            EnterBuild(job, PlantStep.Next);
        }

        private static void FailBuild(BuildJob job, string error)
        {
            job.Error = error;
            FinishBuild(job, "error");
        }

        private static void FinishBuild(BuildJob job, string reason)
        {
            job.Stopped = reason;
            if (job.Piece != null) job.Body = BuildJson(job, true);
            Finish(job, reason);
        }

        private static string BuildJson(BuildJob job, bool live)
        {
            int placed = 0, ok = 0, skipped = 0, pending = 0;
            var states = new ResultState.Counts();
            foreach (var t in job.Request.Targets)
            {
                states.Add(ResultState.Row(ResultState.Build, t.Result ?? "not_attempted").State);
                if (t.Result == "placed") placed++;
                else if (t.Result == "ok") ok++;
                else if (t.Result == null) pending++;
                else skipped++;
            }
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"dryRun\":").Append(job.Request.DryRun ? "true" : "false")
                .Append(",\"piece\":").Append(Json.Str(job.Request.Piece))
                .Append(",\"stopped\":").Append(Json.Str(job.Error != null ? "error: " + job.Error : job.Stopped))
                .Append(ResultState.StopJson(ResultState.Build, job.Error != null ? "error: " + job.Error : job.Stopped))
                .Append(",\"requested\":").Append(Containers.N(job.Request.Targets.Count));
            if (job.Request.DryRun) sb.Append(",\"okPoints\":").Append(Containers.N(ok));
            else sb.Append(",\"placed\":").Append(Containers.N(placed));
            sb.Append(",\"skipped\":").Append(Containers.N(skipped))
                .Append(",\"notAttempted\":").Append(Containers.N(pending))
                .Append(states.Json());
            if (live && job.Tool != null)
                sb.Append(",\"tool\":").Append(Json.Str(Consume.PrefabName(job.Tool)))
                    .Append(",\"toolDurability\":").Append(job.Tool.m_shared.m_useDurability ? Containers.N(job.Tool.m_durability) : "null");
            if (live && job.Request.DryRun && job.Piece != null && Player.m_localPlayer != null)
                sb.Append(",\"canAfford\":").Append(Player.m_localPlayer.HaveRequirements(job.Piece, Player.RequirementMode.CanBuild) ? "true" : "false");
            sb.Append(",\"elapsedMs\":").Append(job.Clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture))
                .Append(",\"staminaWaitMs\":").Append(job.StaminaWaitedMs.ToString(CultureInfo.InvariantCulture))
                .Append(",\"results\":[");
            for (var i = 0; i < job.Request.Targets.Count; i++)
            {
                var t = job.Request.Targets[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"x\":").Append(N(t.X)).Append(",\"y\":").Append(N(t.Y)).Append(",\"z\":").Append(N(t.Z))
                    .Append(",\"rotation\":").Append(N(t.Rotation))
                    .Append(",\"result\":").Append(Json.Str(t.Result ?? "not_attempted"))
                    .Append(ResultState.RowJson(ResultState.Build, t.Result ?? "not_attempted"));
                if (!float.IsNaN(t.Face)) sb.Append(",\"face\":").Append(N(t.Face));
                if (!float.IsNaN(t.Yaw)) sb.Append(",\"yaw\":").Append(N(t.Yaw));
                if (t.AnchorSnap >= 0) sb.Append(",\"anchorSnap\":").Append(Containers.N(t.AnchorSnap));
                if (t.TargetPiece.HasValue)
                {
                    sb.Append(",\"targetSnap\":{\"index\":").Append(Containers.N(t.TargetSnap))
                        .Append(",\"piecePosition\":").Append(Containers.Vec(t.TargetPiece.Value));
                    if (t.TargetPieceId != null) sb.Append(",\"id\":").Append(Json.Str(t.TargetPieceId));
                    if (t.TargetPieceName != null) sb.Append(",\"piece\":").Append(Json.Str(t.TargetPieceName));
                    if (t.TargetSnapName != null) sb.Append(",\"snapName\":").Append(Json.Str(t.TargetSnapName));
                    if (t.TargetSnapPos.HasValue) sb.Append(",\"snap\":").Append(Containers.Vec(t.TargetSnapPos.Value));
                    if (t.TargetOffset.HasValue) sb.Append(",\"offset\":").Append(Containers.Vec(t.TargetOffset.Value));
                    if (t.TargetOffset.HasValue && t.TargetPoint.HasValue) sb.Append(",\"point\":").Append(Containers.Vec(t.TargetPoint.Value));
                    sb.Append('}');
                }
                if (t.Anchor.HasValue) sb.Append(",\"anchor\":").Append(Containers.Vec(t.Anchor.Value));
                if (t.Detail != null) sb.Append(",\"detail\":").Append(Json.Str(t.Detail));
                if (t.Ghost.HasValue)
                    sb.Append(",\"ghost\":").Append(Containers.Vec(t.Ghost.Value)).Append(",\"ghostYaw\":").Append(N(t.GhostYaw));
                sb.Append('}');
            }
            sb.Append("]}");
            return sb.ToString();
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using HarmonyLib;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     Player actions driven across frames. A job is created from the HTTP thread
    ///     (<see cref="Swing" /> / <see cref="MoveTo" /> block until it finishes),
    ///     advanced by <see cref="Tick" /> from the plugin's Update on the main thread,
    ///     and finished with a stop reason. One job slot is shared by every action.
    ///
    ///     Swings go through <c>Humanoid.StartAttack(Character target, bool secondaryAttack)</c>,
    ///     the same public entry point the input path (<c>Player.PlayerAttackInput</c>)
    ///     uses, so stamina, animation, hit detection and skill gain happen normally.
    ///     Like that path, it is called every frame while swings remain: it returns
    ///     false while an attack is still playing and true exactly once per started swing.
    ///
    ///     Movement rides the game's own input path: a Harmony prefix on
    ///     <c>Player.SetControls(...)</c> (called once per FixedUpdate by
    ///     <c>PlayerController</c>) rewrites <c>movedir</c>/<c>run</c> while a move job
    ///     runs, and any real human input ends the job instantly.
    /// </summary>
    [HarmonyPatch]
    internal static partial class Actions
    {
        public const int SwingMaxCount = 20;
        public const float MoveDefaultStopDistance = 1.5f;
        public const int MoveDefaultTimeoutMs = 20000;
        public const int MoveMaxTimeoutMs = 300000;
        private const float StuckMinProgress = 0.3f; // meters of XZ progress...
        private const int StuckWindowMs = 3000;      // ...required within this window

        // Path mode corners. A waypoint counts as reached within CornerReach, or within the
        // BaseAI reach (0.5 m, 1 m running) when the capsule sweep to the next one is clear.
        private const float CornerReach = 0.3f;
        // Feet clearance of the swept capsule: steps up to the navmesh agentClimb (0.3 m) pass.
        private const float SweepStepClearance = 0.35f;
        // Within this XZ distance of a turn summing more than SharpTurnDegrees, move at walk speed.
        private const float SharpTurnRadius = 2f;
        private const float SharpTurnDegrees = 45f;

        // Path mode replans: at most MoveMaxReplans per job, each polling the navmesh every
        // ReplanPollMs for up to Navigation.DefaultWaitMs; a replan after the first needs the
        // player at least ReplanMinProgress (XZ) closer to the target than at the previous one.
        private const int MoveMaxReplans = 8;
        private const int ReplanPollMs = 250;
        private const float ReplanMinProgress = 1f;

        // Slope running gives up below this fraction of max stamina and resumes from the second.
        private const float SlopeRunMinStamina = 0.1f;
        private const float SlopeRunResumeStamina = 0.5f;

        // jump:true on move_to: jump when under StuckMinProgress for MoveJumpAfterMs, at most MoveMaxJumps times.
        private const int MoveJumpAfterMs = 1000;
        private const int MoveMaxJumps = 5;
        // Level mode (move_to y, upper-floor build walks): arrival also needs the feet within
        // LevelArriveDy of the level the path ends on, and a waypoint counts as reached only
        // within LevelWaypointDy of its height (stair corners stack in XZ on a spiral stair).
        private const float LevelArriveDy = 1f;
        private const float LevelWaypointDy = 1.2f;

        private static readonly AccessTools.FieldRef<Character, Vector3> LastGroundNormalRef =
            AccessTools.FieldRefAccess<Character, Vector3>("m_lastGroundNormal");
        private static readonly AccessTools.FieldRef<Character, Vector3> GroundTiltNormalRef =
            AccessTools.FieldRefAccess<Character, Vector3>("m_groundTiltNormal");

        private abstract class Job
        {
            // Multi-step jobs that walk between steps steer through a nested MoveJob, and any
            // human input ends them even while they stand still.
            public virtual MoveJob NestedWalk => null;
            public virtual bool WatchesInput => false;
            // Plant and build jobs steer the placement ray and press the place click.
            public virtual bool UsesPlacementHooks => false;
            public string Stopped;
            public readonly Stopwatch Clock = Stopwatch.StartNew();
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
        }

        private sealed class SwingJob : Job
        {
            public int Requested;
            public bool Secondary;
            public int Started;
            public float Stamina;
            public int TimeoutMs;
            public float AimYaw = float.NaN; // face this yaw (and wait for the body to turn) before each swing
        }

        private sealed class MoveJob : Job
        {
            public Vector3 Target; // y ignored
            public string Label;   // the status line's name for the target (the pin), else null
            public float StopDistance;
            public bool Run;
            public int TimeoutMs;
            public Player Player; // bound on the first tick; a different local player drops the job
            public float Distance;
            public Vector3 LastProgressPos;
            public long LastProgressMs;
            public bool Started;
            public List<Vector3> Waypoints; // path mode: navmesh corners to steer through, else null
            public int Waypoint;
            public Navigation.PathResult Path; // path mode: the path being walked, replaced by each replan
            public int Replans;
            public float ReplanDistance = float.PositiveInfinity; // XZ to the target when the last replan began
            public string ReplanReason; // non-null while a replan queries the navmesh: the stop it stands in for
            public long ReplanSinceMs;
            public long ReplanQueryMs;
            public bool Winded; // slope running paused until stamina recovers
            public bool JumpWhenStuck;
            public bool PendingJump; // the next SetControls presses jump
            public int Jumps;
            public long LastJumpMs = -100000;
            // Level mode: Path carries the target y and ladder links; replans keep both.
            public bool Levels;
            // The height to arrive at: where a full path ends (the navmesh level under the target),
            // else the requested y.
            public float LevelY => Path != null && Path.Full && Path.Waypoints.Count > 0
                ? Path.Waypoints[Path.Waypoints.Count - 1].y
                : Path?.To.y ?? 0f;
            // Arrived: within StopDistance (XZ) and, in level mode, on the target's level.
            public bool AtTarget(Vector3 pos, float distanceXZ) =>
                distanceXZ <= StopDistance && (!Levels || Mathf.Abs(pos.y - LevelY) <= LevelArriveDy);

            // Steer toward the current waypoint in path mode, else straight at the target.
            public Vector3 SteerPoint => Waypoints != null && Waypoint < Waypoints.Count ? Waypoints[Waypoint] : Target;
        }

        private static readonly object Gate = new object();
        private static Job _current;

        // ---- swing ----

        /// <summary>Hard timeout for a swing job: 3s per swing plus 2s of slack.</summary>
        public static int SwingTimeoutMs(int count)
        {
            return count * 3000 + 2000;
        }

        /// <summary>
        ///     HTTP-thread side: queue <paramref name="count" /> swings and block until the
        ///     job stops. Returns the tool's JSON payload.
        /// </summary>
        public static string Swing(int count, bool secondary, float aimYaw = float.NaN)
        {
            var job = new SwingJob { Requested = count, Secondary = secondary, TimeoutMs = SwingTimeoutMs(count), AimYaw = aimYaw };
            if (!Begin(job)) return Json.Error("busy");
            if (!Await(job, job.TimeoutMs)) return Json.Error("timed out waiting for the game to tick");

            if (job.Stopped == "not_in_game" && job.Started == 0) return Json.Error("not in game");
            return "{\"ok\":true,\"requested\":" + job.Requested.ToString(CultureInfo.InvariantCulture) +
                   ",\"started\":" + job.Started.ToString(CultureInfo.InvariantCulture) +
                   ",\"stopped\":" + Json.Str(job.Stopped) +
                   ",\"stamina\":" + N(job.Stamina) +
                   ",\"elapsedMs\":" + job.Clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + "}";
        }

        // ---- move_to ----

        /// <summary>
        ///     HTTP-thread side: walk to (x, z) and block until the job stops. Straight line
        ///     unless <paramref name="path" /> (from <see cref="Navigation.Find" />) is given,
        ///     then through its waypoints. Returns the tool's JSON payload.
        /// </summary>
        public static string MoveTo(float x, float z, float stopDistance, bool run, int timeoutMs,
            Navigation.PathResult path = null, string label = null, bool jump = false, bool levels = false)
        {
            var job = new MoveJob
            {
                Target = new Vector3(x, 0f, z), Label = label, StopDistance = stopDistance, Run = run,
                TimeoutMs = timeoutMs, Distance = float.NaN, Waypoints = path?.Waypoints, Path = path,
                JumpWhenStuck = jump, Levels = levels && path != null
            };
            if (!Begin(job)) return Json.Error("busy");
            if (!Await(job, job.TimeoutMs)) return Json.Error("timed out waiting for the game to tick");

            if (job.Stopped == "not_in_game" && !job.Started) return Json.Error("not in game");
            // The job is finished, so its last path (the latest replan's) is no longer written.
            path = job.Path;
            var pathJson = path == null
                ? ""
                : ",\"path\":{\"found\":" + (path.Full ? "true" : "false") +
                  ",\"length\":" + N(Navigation.Length(path.Waypoints)) +
                  ",\"waypoints\":" + path.Waypoints.Count.ToString(CultureInfo.InvariantCulture) +
                  ",\"reached\":" + job.Waypoint.ToString(CultureInfo.InvariantCulture) +
                  ",\"replans\":" + job.Replans.ToString(CultureInfo.InvariantCulture) +
                  ",\"blocker\":" + Navigation.BlockerJson(path.Blocker) +
                  (job.Levels ? ",\"ladders\":" + path.Ladders.Count.ToString(CultureInfo.InvariantCulture) : "") + "}";
            return "{\"ok\":true,\"stopped\":" + Json.Str(job.Stopped) + ResultState.StopJson(ResultState.MoveTo, job.Stopped) +
                   ",\"distance\":" + N(job.Distance) + pathJson +
                   (job.JumpWhenStuck ? ",\"jumps\":" + job.Jumps.ToString(CultureInfo.InvariantCulture) : "") +
                   ",\"elapsedMs\":" + job.Clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + "}";
        }

        // ---- look_at ----

        /// <summary>
        ///     Turn the player's look (the yaw <c>StartAttack</c> swings along and the eye
        ///     the camera follows) toward a world point. MUST be called on the main thread.
        /// </summary>
        public static string LookAt(float x, float y, float z)
        {
            var p = Player.m_localPlayer;
            if (p == null) return Json.Error("not in game");
            LookToward(p, new Vector3(x, y, z), true);
            return "{\"ok\":true,\"yaw\":" + N(p.GetLookYaw().eulerAngles.y) + "}";
        }

        // Feeds Player.SetMouseLook (the mouse path: m_lookYaw *= yawDelta, m_lookPitch -= y,
        // then the eye is refreshed) with the deltas that land exactly on the target.
        private static void LookToward(Player p, Vector3 target, bool includePitch)
        {
            var origin = p.m_eye != null ? p.m_eye.position : p.transform.position;
            var d = target - origin;
            var horizontal = Mathf.Sqrt(d.x * d.x + d.z * d.z);
            if (horizontal < 1e-4f && !includePitch) return;

            var currentYaw = p.GetLookYaw().eulerAngles.y;
            var targetYaw = horizontal < 1e-4f ? currentYaw : Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg;
            var yawDelta = Mathf.DeltaAngle(currentYaw, targetYaw);

            var pitchDelta = 0f;
            if (includePitch)
            {
                // m_eye.rotation = m_lookYaw * Euler(m_lookPitch, 0, 0) → forward.y = -sin(pitch).
                var currentPitch = -Mathf.Asin(Mathf.Clamp(p.GetLookDir().y, -1f, 1f)) * Mathf.Rad2Deg;
                var targetPitch = Mathf.Clamp(-Mathf.Atan2(d.y, horizontal) * Mathf.Rad2Deg, -89f, 89f);
                pitchDelta = currentPitch - targetPitch; // SetMouseLook subtracts y
            }

            p.SetMouseLook(new Vector2(yawDelta, pitchDelta));
        }

        // ---- job slot ----

        private static bool Begin(Job job)
        {
            lock (Gate)
            {
                if (_current != null) return false;
                _current = job;
                return true;
            }
        }

        // Tick enforces the job's own timeout; the extra slack only covers a game that is
        // not ticking at all (paused / not loaded), in which case we detach the job.
        private static bool Await(Job job, int timeoutMs)
        {
            if (job.Done.Wait(timeoutMs + 2000)) return true;
            lock (Gate)
            {
                if (_current == job) _current = null;
                // A detached plant job must not keep steering the placement ray or clicking.
                if (job.UsesPlacementHooks) ClearPlantHooks();
            }
            return false;
        }

        /// <summary>Stop the running job (if any) with reason "cancelled". Safe from any thread.</summary>
        public static string Cancel()
        {
            lock (Gate)
            {
                // For a move job the next SetControls (every FixedUpdate) then passes the
                // human's (zero) movedir through untouched, which clears m_moveDir.
                if (_current != null) Finish(_current, "cancelled");
            }
            return "{\"ok\":true}";
        }

        /// <summary>Advance the running job by one frame. MUST be called from the main thread.</summary>
        public static void Tick()
        {
            lock (Gate)
            {
                ReleaseOrphanedTransferHolds();
                switch (_current)
                {
                    case SwingJob swing: TickSwing(swing); break;
                    case MoveJob move: TickMove(move); break;
                    case PlantJob plant:
                        try { TickPlant(plant); }
                        catch (Exception ex)
                        {
                            Plugin.Log?.LogError($"[ValheimMCP] plant job threw: {ex}");
                            FinishWithError(plant, ex.Message);
                        }
                        break;
                    case TransferJob transfer: TickTransferGuarded(transfer); break;
                    case StationJob station:
                        try { TickStation(station); }
                        catch (Exception ex)
                        {
                            Plugin.Log?.LogError($"[ValheimMCP] station job threw: {ex}");
                            station.Error = Interaction.Err("error", ex.Message);
                            Finish(station, "error");
                        }
                        break;
                    case PieceJob piece:
                        try { TickPiece(piece); }
                        catch (Exception ex)
                        {
                            Plugin.Log?.LogError($"[ValheimMCP] piece job threw: {ex}");
                            piece.Error = Interaction.Err("error", ex.Message);
                            Finish(piece, "error");
                        }
                        break;
                    case CraftJob craft:
                        try { TickCraft(craft); }
                        catch (Exception ex)
                        {
                            Plugin.Log?.LogError($"[ValheimMCP] craft job threw: {ex}");
                            craft.Error = Interaction.Err("error", ex.Message);
                            Finish(craft, "error");
                        }
                        break;
                    case BuildJob build:
                        try { TickBuild(build); }
                        catch (Exception ex)
                        {
                            Plugin.Log?.LogError($"[ValheimMCP] build job threw: {ex}");
                            build.Error = ex.Message;
                            FinishBuild(build, "error");
                        }
                        break;
                    case ControlJob control: TickControl(control); break;
                    case PortalJob portal:
                        try { TickPortal(portal); }
                        catch (Exception ex)
                        {
                            Plugin.Log?.LogError($"[ValheimMCP] portal job threw: {ex}");
                            portal.Error = Interaction.Err("error", ex.Message);
                            Finish(portal, "error");
                        }
                        break;
                    case LoadJob load:
                        try { TickLoad(load); }
                        catch (Exception ex)
                        {
                            Plugin.Log?.LogError($"[ValheimMCP] load job threw: {ex}");
                            load.Error = LoadError("error", "Error: " + ex.Message, ex.ToString());
                            Finish(load, "error");
                        }
                        break;
                    case StoreJob store:
                        try { TickStore(store); }
                        catch (Exception ex)
                        {
                            Plugin.Log?.LogError($"[ValheimMCP] store job threw: {ex}");
                            store.Error = StoreError("error", "Error: " + ex.Message, ex.ToString());
                            Finish(store, "error");
                        }
                        break;
                    case HarvestJob harvest:
                        try { TickHarvest(harvest); }
                        catch (Exception ex)
                        {
                            Plugin.Log?.LogError($"[ValheimMCP] harvest job threw: {ex}");
                            harvest.Error = ex.Message;
                            Finish(harvest, "error");
                        }
                        break;
                }
            }
        }

        // Caller holds Gate.
        private static void TickSwing(SwingJob job)
        {
            var p = Player.m_localPlayer;
            if (p == null)
            {
                Finish(job, "not_in_game");
                return;
            }

            job.Stamina = p.GetStamina();
            if (p.IsDead())
            {
                Finish(job, "dead");
                return;
            }

            var weapon = p.GetCurrentWeapon();
            // GetCurrentWeapon() falls back to the unarmed (fists) item for players,
            // so "no weapon" means null or fists; a weapon lacking the requested
            // attack can never swing either.
            if (weapon == null || (p.m_unarmedWeapon != null && weapon == p.m_unarmedWeapon.m_itemData) ||
                (job.Secondary ? !weapon.HaveSecondaryAttack() : !weapon.HavePrimaryAttack()))
            {
                Finish(job, "no_weapon");
                return;
            }

            if (job.Clock.ElapsedMilliseconds > job.TimeoutMs)
            {
                Finish(job, "timeout");
                return;
            }

            // Mirror PlayerAttackInput: no swinging while in build/place mode.
            if (p.InPlaceMode()) return;

            // A melee sweep goes along the body's forward (Attack.GetMeleeAttackDir). Attack.Start snaps the body
            // to the look yaw unless "attack towards look direction" is off (AttackTowardsPlayerLookDir), and an idle
            // body does not turn on its own, so wait for the look yaw then; otherwise for the body.
            if (!float.IsNaN(job.AimYaw))
            {
                var eye = p.m_eye != null ? p.m_eye.position : p.transform.position;
                LookToward(p, eye + Quaternion.Euler(0f, job.AimYaw, 0f) * Vector3.forward * 10f, false);
                var facing = p.AttackTowardsPlayerLookDir ? p.transform.eulerAngles.y : p.GetLookYaw().eulerAngles.y;
                if (Mathf.Abs(Mathf.DeltaAngle(facing, job.AimYaw)) > 2f) return;
            }

            if (p.StartAttack(null, job.Secondary))
            {
                job.Started++;
                if (job.Started >= job.Requested) Finish(job, "completed");
                return;
            }

            // Idle but unable to start: Attack.Start refuses when stamina < cost + 0.1
            // (cost = m_attackStamina reduced by skill/gear). The base cost is an upper
            // bound, so this never fires while the game would still have accepted the
            // swing; it may misattribute a different transient block when stamina sits
            // between the reduced and the base cost.
            if (!p.InAttack())
            {
                var attack = job.Secondary ? weapon.m_shared.m_secondaryAttack : weapon.m_shared.m_attack;
                if (attack != null && attack.m_attackStamina > 0f && !p.HaveStamina(attack.m_attackStamina + 0.1f))
                    Finish(job, "no_stamina");
            }
        }

        // Caller holds Gate. Owns every state-based stop (arrived / stuck / timeout / dead /
        // not_in_game); the SetControls prefix only steers and detects human input, so the
        // two never race over the same decision.
        private static void TickMove(MoveJob job)
        {
            var p = Player.m_localPlayer;
            if (p == null || (job.Player != null && job.Player != p))
            {
                Finish(job, "not_in_game");
                return;
            }

            var pos = p.transform.position;
            if (!job.Started)
            {
                job.Player = p;
                job.Started = true;
                job.LastProgressPos = pos;
                job.LastProgressMs = job.Clock.ElapsedMilliseconds;
            }

            job.Distance = DistanceXZ(pos, job.Target);
            if (p.IsDead())
            {
                Finish(job, "dead");
                return;
            }
            if (job.AtTarget(pos, job.Distance))
            {
                Finish(job, "arrived");
                return;
            }
            if (job.ReplanReason != null)
            {
                TickReplan(job, pos);
                return;
            }
            if (job.Waypoints != null)
            {
                // BaseAI.MoveTo passes a waypoint within 0.5 m (1 m running) XZ and turns to the next,
                // cutting the corner by that much. The navmesh is eroded only by the agent radius
                // (0.4 m), so at a wall corner that cut drags the player's capsule into the wall:
                // the early pass also needs a clear sweep to the next waypoint, else the waypoint
                // itself has to be reached.
                var reach = job.Run ? 1f : 0.5f;
                while (job.Waypoint < job.Waypoints.Count)
                {
                    var d = DistanceXZ(pos, job.Waypoints[job.Waypoint]);
                    var last = job.Waypoint == job.Waypoints.Count - 1;
                    if (job.Levels && Mathf.Abs(pos.y - job.Waypoints[job.Waypoint].y) > LevelWaypointDy) break;
                    if (d < CornerReach ||
                        (d < reach && (last || CanSweep(p, pos, job.Waypoints[job.Waypoint + 1]))))
                        job.Waypoint++;
                    else break;
                }
                // Past the last waypoint SteerPoint is the target itself, which only makes sense
                // when the path ends there; a partial path that ran out short of it stops here.
                // In level mode a partial path ends on another level even when it ends under the target.
                if (job.Waypoint >= job.Waypoints.Count &&
                    (job.Waypoints.Count == 0 || (job.Levels && !job.Path.Full) ||
                     DistanceXZ(job.Waypoints[job.Waypoints.Count - 1], job.Target) > job.StopDistance))
                {
                    Replan(job, "path_end");
                    return;
                }
            }

            var now = job.Clock.ElapsedMilliseconds;
            if (now > job.TimeoutMs)
            {
                Finish(job, "timeout");
                return;
            }
            if (DistanceXZ(pos, job.LastProgressPos) >= StuckMinProgress)
            {
                job.LastProgressPos = pos;
                job.LastProgressMs = now;
            }
            else if (job.JumpWhenStuck && job.Jumps < MoveMaxJumps && now - job.LastProgressMs > MoveJumpAfterMs &&
                     now - job.LastJumpMs > MoveJumpAfterMs && p.IsOnGround() && !p.IsCrouching())
            {
                // Hop a step or root that blocks the capsule, as a player would; each jump gets a
                // fresh stuck window. (While crouched, jump is a dodge roll, so it is not sent.)
                job.Jumps++;
                job.PendingJump = true;
                job.LastJumpMs = now;
                job.LastProgressMs = now;
            }
            else if (now - job.LastProgressMs > StuckWindowMs)
            {
                if (job.Waypoints != null) Replan(job, "stuck");
                else Finish(job, "stuck");
            }
        }

        // Caller holds Gate. Path mode: instead of stopping on `reason` (path_end / stuck), query
        // the navmesh again from the player's position. A path that runs out at a named blocker
        // (a solid mud pile or root the navmesh ends against) stops as "blocked" at once, since
        // only clearing it opens the way; so does a refused replan on a path that names one.
        private static void Replan(MoveJob job, string reason)
        {
            var blocked = job.Path.Blocker != null;
            if (reason == "path_end" && blocked)
            {
                Finish(job, "blocked");
                return;
            }
            if (job.Replans >= MoveMaxReplans || job.ReplanDistance - job.Distance < ReplanMinProgress)
            {
                Finish(job, blocked ? "blocked" : reason);
                return;
            }
            job.Replans++;
            job.ReplanDistance = job.Distance;
            job.ReplanReason = reason;
            job.ReplanSinceMs = job.Clock.ElapsedMilliseconds;
            job.ReplanQueryMs = job.ReplanSinceMs - ReplanPollMs; // first query on the next tick
        }

        // Caller holds Gate. One replan poll; the player stands still meanwhile (the SetControls
        // prefix leaves movedir alone). Like Navigation.Find, it asks again while the tiles around
        // the endpoints build, then walks the last answer, partial or not.
        private static void TickReplan(MoveJob job, Vector3 pos)
        {
            var now = job.Clock.ElapsedMilliseconds;
            if (now > job.TimeoutMs)
            {
                Finish(job, "timeout");
                return;
            }
            if (now - job.ReplanQueryMs < ReplanPollMs) return;
            job.ReplanQueryMs = now;
            if (Navigation.Query(job.Target.x, job.Levels ? job.Path.To.y : (float?)null, job.Target.z, job.Path.Agent,
                    out var r, job.Levels) != null)
            {
                Finish(job, job.ReplanReason);
                return;
            }
            if (!r.Full && now - job.ReplanSinceMs < Navigation.DefaultWaitMs) return;
            if (r.Waypoints.Count == 0)
            {
                Finish(job, job.ReplanReason);
                return;
            }
            job.Path = r;
            job.Waypoints = r.Waypoints;
            job.Waypoint = 0;
            job.ReplanReason = null;
            job.LastProgressPos = pos;
            job.LastProgressMs = now;
        }

        // Prefix on the single input choke point. PlayerController.FixedUpdate builds
        // movedir in look space (z = forward along the look yaw, x = strafe right) and
        // SetControls turns it into the world-space m_moveDir, so the bot expresses its
        // heading in that same space after pointing the look at the target.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Player), nameof(Player.SetControls))]
        private static void Player_SetControls_Prefix(Player __instance, ref Vector3 movedir, ref bool attack,
            ref bool attackHold, ref bool secondaryAttack, ref bool secondaryAttackHold, ref bool block,
            ref bool blockHold, ref bool jump, ref bool crouch, ref bool run, bool autoRun, ref bool dodge)
        {
            lock (Gate)
            {
                // Plant and harvest jobs walk through a nested MoveJob between steps.
                var job = _current as MoveJob ?? _current?.NestedWalk;
                if ((job == null && !(_current?.WatchesInput ?? false)) || __instance != Player.m_localPlayer) return;
                if (job != null && job.Player != null && job.Player != __instance) return;

                // Takeover rule: any real input ends the job and the call goes through untouched.
                if (movedir != Vector3.zero || attack || secondaryAttack || block || jump || crouch || autoRun || dodge)
                {
                    Finish(_current, "human_input");
                    return;
                }
                if (_current is ControlJob control)
                {
                    InjectControl(control, ref movedir, ref attack, ref attackHold, ref secondaryAttack,
                        ref secondaryAttackHold, ref block, ref blockHold, ref jump, ref crouch, ref dodge);
                    return;
                }
                if (job == null || job.ReplanReason != null) return;
                if (job.PendingJump)
                {
                    jump = true;
                    job.PendingJump = false;
                }

                var pos = __instance.transform.position;
                var toTarget = job.Target - pos;
                toTarget.y = 0f;
                if (job.AtTarget(pos, toTarget.magnitude))
                {
                    movedir = Vector3.zero; // arrived; TickMove finishes the job
                    return;
                }

                var steer = job.SteerPoint;
                var toSteer = steer - pos;
                toSteer.y = 0f;
                LookToward(__instance, new Vector3(steer.x, pos.y, steer.z), false);
                var forward = __instance.GetLookYaw() * Vector3.forward;
                var right = Vector3.Cross(Vector3.up, forward);
                var dir = toSteer.normalized;
                movedir = new Vector3(Vector3.Dot(dir, right), 0f, Vector3.Dot(dir, forward));
                run = job.Run;
                // Slow to walk speed into a sharp turn. Jog speed scales with |movedir| (only running
                // normalizes it), the way BaseAI's smooth movement scales its move dir.
                // Not on a ladder climb: Character.OnAutoJump needs |moveDir| >= 0.5 along the ladder.
                var climbing = job.Path != null && job.Path.Climbs.Contains(job.Waypoint);
                if (job.Waypoints != null && !climbing && SharpTurnAhead(job, pos) && __instance.m_speed > 0f)
                {
                    run = false;
                    movedir *= Mathf.Clamp(__instance.m_walkSpeed / __instance.m_speed, 0.2f, 1f);
                }
                // Past the player slide angle the ground slides a walking player back down;
                // Character.ApplySlide skips the slip only while running (a player's wall run),
                // so run there, sharp turn or not, until stamina runs low.
                var stamina = __instance.GetStamina();
                if (stamina < __instance.GetMaxStamina() * SlopeRunMinStamina) job.Winded = true;
                else if (stamina >= __instance.GetMaxStamina() * SlopeRunResumeStamina) job.Winded = false;
                if (!job.Winded && SteepGround(__instance)) run = true;
            }
        }

        // The ground angle Character.ApplySlide tests: over Character.m_minSlideDegreesPlayer
        // (38°) the player slips unless running. The navmesh (agentSlope 85°) routes over it.
        private static bool SteepGround(Player p)
        {
            if (!p.IsOnGround()) return false;
            var normal = p.m_groundTilt != Character.GroundTiltType.None ? GroundTiltNormalRef(p) : LastGroundNormalRef(p);
            return Mathf.Acos(Mathf.Clamp01(normal.y)) * Mathf.Rad2Deg > Character.m_minSlideDegreesPlayer;
        }

        // True when the player's capsule can travel straight from `from` to `to` (feet positions)
        // without touching solid geometry (BaseAI.m_solidRayMask layers).
        private static bool CanSweep(Player p, Vector3 from, Vector3 to)
        {
            var radius = p.GetRadius();
            var low = SweepStepClearance + radius;
            var high = Mathf.Max(low, p.GetHeight() - radius);
            var delta = to - from;
            var dist = delta.magnitude;
            if (dist < 1e-3f) return true;
            // Slightly thinner than the collider so a capsule already grazing a wall still sweeps.
            return !Physics.CapsuleCast(from + Vector3.up * low, from + Vector3.up * high, radius * 0.9f,
                delta / dist, dist, Navigation.SolidMask, QueryTriggerInteraction.Ignore);
        }

        // Sum of the heading changes at the waypoints within SharpTurnRadius ahead, from the
        // current heading (player to current waypoint), over SharpTurnDegrees. The game's
        // CleanPath splits a corner into several shallower ones, hence the sum.
        private static bool SharpTurnAhead(MoveJob job, Vector3 pos)
        {
            var pts = job.Waypoints;
            if (pts.Count == 0) return false;
            var heading = pts[Math.Min(job.Waypoint, pts.Count - 1)] - pos;
            heading.y = 0f;
            var total = 0f;
            for (var k = job.Waypoint; k + 1 < pts.Count && DistanceXZ(pos, pts[k]) <= SharpTurnRadius; k++)
            {
                var seg = pts[k + 1] - pts[k];
                seg.y = 0f;
                if (seg.sqrMagnitude < 1e-4f) continue;
                if (heading.sqrMagnitude >= 1e-4f) total += Vector3.Angle(heading, seg);
                heading = seg;
            }
            return total > SharpTurnDegrees;
        }

        // Caller holds Gate.
        private static void Finish(Job job, string reason)
        {
            job.Stopped = reason;
            if (job.UsesPlacementHooks) ClearPlantHooks();
            if (_current == job)
            {
                _endStatus = Ended(job);
                _current = null;
            }
            job.Done.Set();
        }

        private static float DistanceXZ(Vector3 a, Vector3 b)
        {
            var dx = a.x - b.x;
            var dz = a.z - b.z;
            return Mathf.Sqrt(dx * dx + dz * dz);
        }

        private static string N(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return "null";
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }
}

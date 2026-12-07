using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using BepInEx;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     <c>build_plan</c> and <c>plan_status</c>: build a whole plan file (docs/plan-schema.md) with
    ///     the <c>build</c> job, unattended. Runs on the HTTP thread that called <c>build_plan</c> and
    ///     drives the existing blocking jobs one after another: each step reads the world on the main
    ///     thread (pieces already standing at their pose are marked done, the rest get a
    ///     <see cref="PieceInspect.PredictSupport(string, Vector3, Quaternion, GameObject, out PieceInspect.SupportPrediction)" />
    ///     at their pose), picks the pieces that would stand now (grounded first, then lower y, then
    ///     nearer the player), groups the first one's prefab into a chunk of at most
    ///     <see cref="Actions.BuildMaxTargets" />, fetches the chunk's missing materials from nearby
    ///     containers (<see cref="Navigation.Find" /> + <see cref="Actions.MoveTo" /> +
    ///     <see cref="Actions.TransferItems" />) and places it with <see cref="Actions.Build" />, so every
    ///     placement is the game's (cost, stamina, reach, ward, no-build, station). Progress is written
    ///     to <c>&lt;plan&gt;.state.json</c> after every chunk; a call that stops for any reason leaves the
    ///     state consistent and the next call continues from it.
    /// </summary>
    internal static class Blueprint
    {
        public const int MaxTimeoutMs = 600000;      // the plant/build cap
        public const int DefaultFetchRadius = 30;
        public const float DoneDistance = 0.05f;     // an existing piece within this of the pose is the plan's
        public const float DoneYawDegrees = 1f;
        public const float DefaultSnapTolerance = 0.05f;
        private const float TargetPieceRadius = 0.3f; // build's targetSnap match radius
        private const float CandidateRadius = 12f;    // a placed piece's pivot lies within this of its aim point
        private const float IndexMargin = CandidateRadius + 4f; // snap-point reach of a targetSnapRef past its target
        private const float RotationStep = 22.5f;     // Player.m_placeRotationDegrees
        private const int MinChunkBudgetMs = 10000;   // stop with timeout rather than start a chunk with less
        private const int MainThreadMs = 5000;
        internal const int SliceMs = 25;              // main-thread planning time per frame (a unit already running finishes)

        private static readonly Regex NamePattern = new Regex("^[A-Za-z0-9_-][A-Za-z0-9_.-]{0,63}$", RegexOptions.Compiled);
        private static readonly object StatusLock = new object();
        private static Run _active;      // under StatusLock
        private static volatile bool _cancel;

        public static string PlansDir => Path.Combine(Paths.ConfigPath, "ValheimMCP", "plans");

        // ---- plan model ----

        internal sealed class PlanPiece
        {
            public int Index;
            public string Id;
            public string Prefab;
            public bool HasXZ;
            public float X, Z;
            public float Y = float.NaN;    // NaN = ground height
            public float Yaw = float.NaN;  // free yaw; NaN = Rotation in 22.5-degree steps
            public float Rotation;
            public float Face = float.NaN;
            public bool NoSnap;
            public int AnchorSnap = -1;
            public Vector3? TargetSnapPos; // targetSnap: an existing piece's position (world)
            public string TargetRef;       // targetSnapRef: another plan piece's id
            public int TargetIndex = -1;
            public string Hash;            // the piece's definition (PieceHash): a done record survives a plan edit while it matches

            public float ExpectedYaw => !float.IsNaN(Yaw)
                ? Yaw
                : (((int)Math.Round(Rotation / RotationStep) % 16 + 16) % 16) * RotationStep;
        }

        internal sealed class Plan
        {
            public string Name;
            public string Hash;
            public Vector3 Origin;
            public readonly List<PlanPiece> Pieces = new List<PlanPiece>();
            public readonly Dictionary<string, PlanPiece> ById = new Dictionary<string, PlanPiece>(StringComparer.Ordinal);
        }

        internal sealed class DoneRecord
        {
            public Vector3 Pos;
            public float Yaw;
            public string How; // placed | found
        }

        internal sealed class Failure
        {
            public string Reason;
            public string Detail;
            public int Attempts;
        }

        internal sealed class State
        {
            public readonly Dictionary<string, DoneRecord> Done = new Dictionary<string, DoneRecord>(StringComparer.Ordinal);
            public readonly Dictionary<string, Failure> Failures = new Dictionary<string, Failure>(StringComparer.Ordinal);
            public string Stopped;
            public string Updated;
        }

        // Live progress of the running call, read by plan_status.
        private sealed class Run
        {
            public Plan Plan;
            public State State;
            public string Step = "starting";
            public string ChunkPiece;
            public int ChunkSize;
            public int Placed, Found, Failed;
            public readonly Stopwatch Clock = Stopwatch.StartNew();
        }

        // A pending piece resolved against the current world (main thread).
        internal sealed class Resolved
        {
            public PlanPiece Piece;
            public Vector3 Aim;           // build target x, y, z
            public Vector3? TargetPiece;  // build TargetPiece (the target's exact position)
            public Vector3 Pos;           // the piece's expected pivot
            public Quaternion Rot;
            public string Blocker;        // why it cannot be attempted now
            public string BlockerDetail;
            public bool Stands;
            public bool Grounded;
            public float Support = float.NaN, MinSupport = float.NaN;
            public float Distance;
        }

        private sealed class StepResult
        {
            public string Error;
            public int FoundNow;
            public readonly List<Resolved> Standing = new List<Resolved>();
            public readonly List<Resolved> Stuck = new List<Resolved>();
        }

        private sealed class Need
        {
            public string Prefab, Name, Token;
            public int PerPiece, Required, Have, InContainers;
        }

        private sealed class Source
        {
            public string Id, Prefab;
            public Vector3 Pos;
            public float Distance;
        }

        private sealed class Fetched
        {
            public string Prefab, Name, Container;
            public int Amount;
        }

        /// <summary>cancel_actions: stop a running plan between jobs (the job itself is stopped by Actions.Cancel).</summary>
        public static void Cancel()
        {
            lock (StatusLock)
                if (_active != null) _cancel = true;
        }

        // ---- build_plan ----

        /// <summary>HTTP-thread side: run (or dry-run) a plan and block until it stops.</summary>
        public static string BuildPlan(string name, Dictionary<string, object> inline, bool dryRun, int maxPieces,
            bool fetchMaterials, float fetchRadius, float snapTolerance, int timeoutMs)
        {
            var err = LoadPlan(name, inline, out var plan);
            if (err != null) return Json.Error(err);
            if (!MainThreadDispatcher.RunBlocking(() => Validate(plan), MainThreadMs, out var verr, out var vex))
                return Json.Error("timed out validating the plan (game not ticking?)");
            if (vex != null) return Json.Error(vex.Message);
            if (verr != null) return Json.Error(verr);

            var run = new Run { Plan = plan, State = LoadState(plan) };
            lock (StatusLock)
            {
                if (_active != null) return Json.Error("a plan is already running: " + _active.Plan.Name);
                _active = run;
                _cancel = false;
            }
            try
            {
                return dryRun ? DryRun(run, fetchRadius, timeoutMs) : Execute(run, maxPieces, fetchMaterials, fetchRadius, snapTolerance, timeoutMs);
            }
            finally
            {
                lock (StatusLock)
                {
                    _active = null;
                    _cancel = false;
                }
            }
        }

        private static string DryRun(Run run, float fetchRadius, int timeoutMs)
        {
            var plan = run.Plan;
            var step = new StepResult();
            var sstop = RunSliced(StepWork(run, step), run.Clock, timeoutMs, () => _cancel, out var sdetail);
            if (sstop != null)
                return Json.Error(sdetail ?? (sstop == "timeout" ? "planning did not finish within timeoutMs" : sstop));
            if (step.Error != null) return Json.Error(step.Error);
            var chunk = PickChunk(step.Standing, Actions.BuildMaxTargets);
            var pending = new List<PlanPiece>();
            foreach (var pc in plan.Pieces)
                if (!run.State.Done.ContainsKey(pc.Id)) pending.Add(pc);
            if (!Main(() => Costs(pending, true, fetchRadius), out var needs, out var merr)) return Json.Error(merr);

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"plan\":").Append(Json.Str(plan.Name)).Append(",\"dryRun\":true");
            Counts(sb, run);
            sb.Append(",\"foundPlaced\":").Append(Containers.N(step.FoundNow));
            sb.Append(",\"next\":");
            if (chunk.Count == 0) sb.Append("null");
            else
            {
                sb.Append("{\"piece\":").Append(Json.Str(chunk[0].Piece.Prefab)).Append(",\"ids\":[");
                for (var i = 0; i < chunk.Count; i++) sb.Append(i > 0 ? "," : "").Append(Json.Str(chunk[i].Piece.Id));
                sb.Append("]}");
            }
            sb.Append(",\"standNow\":[");
            for (var i = 0; i < step.Standing.Count; i++) sb.Append(i > 0 ? "," : "").Append(Json.Str(step.Standing[i].Piece.Id));
            sb.Append(']');
            StuckJson(sb, step.Stuck, run);
            sb.Append(",\"cost\":[");
            for (var i = 0; i < needs.Count; i++)
            {
                var n = needs[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"item\":").Append(Json.Str(n.Prefab)).Append(",\"name\":").Append(Json.Str(n.Name))
                    .Append(",\"need\":").Append(Containers.N(n.Required))
                    .Append(",\"have\":").Append(Containers.N(n.Have))
                    .Append(",\"inContainers\":").Append(Containers.N(n.InContainers))
                    .Append('}');
            }
            sb.Append(']');
            FailuresJson(sb, run);
            StatesJson(sb, run, step.Stuck);
            sb.Append(",\"stateFile\":").Append(Json.Str(StatePath(plan.Name)))
                .Append(",\"elapsedMs\":").Append(run.Clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture)).Append('}');
            return sb.ToString();
        }

        private static string Execute(Run run, int maxPieces, bool fetchMaterials, float fetchRadius, float snapTolerance, int timeoutMs)
        {
            var plan = run.Plan;
            var attempted = new HashSet<string>(StringComparer.Ordinal); // pieces tried this call: never twice
            var fetched = new List<Fetched>();
            var chunks = new StringBuilder();
            var chunkCount = 0;
            List<Need> missing = null;
            List<Resolved> stuck = null;
            var lastPass = new ResultState.LastPass<List<Resolved>>(); // the last planning pass's stuck pieces, for states
            string stopped = null, detail = null;
            var attempts = 0;

            while (stopped == null)
            {
                if (_cancel) { stopped = "cancelled"; break; }
                var left = timeoutMs - run.Clock.ElapsedMilliseconds;
                if (left < MinChunkBudgetMs) { stopped = "timeout"; break; }
                if (maxPieces > 0 && attempts >= maxPieces) { stopped = "max_pieces"; break; }

                SetStep(run, "planning", null, 0);
                var step = new StepResult();
                stopped = RunSliced(StepWork(run, step), run.Clock, timeoutMs, () => _cancel, out detail);
                if (stopped != null) break;
                if (step.Error != null) { stopped = "error"; detail = step.Error; break; }
                lastPass.Planned(step.Stuck);
                if (step.FoundNow > 0) SaveState(run, null);
                if (Remaining(run) == 0) { stopped = "completed"; break; }

                var candidates = step.Standing.FindAll(r => !attempted.Contains(r.Piece.Id));
                if (candidates.Count == 0)
                {
                    stuck = step.Stuck;
                    foreach (var r in step.Standing)
                        if (attempted.Contains(r.Piece.Id)) { r.Blocker = "failed"; stuck.Add(r); }
                    stopped = step.Stuck.Exists(r => r.Blocker != "failed") ? "stuck_support" : "failed_pieces";
                    break;
                }
                var room = Actions.BuildMaxTargets;
                if (maxPieces > 0) room = Math.Min(room, maxPieces - attempts);
                var chunk = PickChunk(candidates, room);
                var piecesOf = chunk.ConvertAll(r => r.Piece);

                // Materials for the whole chunk, fetched once, then trimmed to what the inventory covers.
                SetStep(run, "materials", chunk[0].Piece.Prefab, chunk.Count);
                if (!Main(() => Costs(piecesOf, false, 0f), out var needs, out var merr)) { stopped = StopOf(merr); detail = merr; break; }
                if (Short(needs) && fetchMaterials)
                {
                    SetStep(run, "fetching", chunk[0].Piece.Prefab, chunk.Count);
                    stopped = Fetch(needs, fetchRadius, fetched, out detail);
                    if (stopped != null) break;
                    if (!Main(() => Costs(piecesOf, false, 0f), out needs, out merr)) { stopped = StopOf(merr); detail = merr; break; }
                }
                var affordable = Affordable(needs, chunk.Count);
                if (affordable == 0)
                {
                    missing = needs.FindAll(n => n.Have < n.Required);
                    stopped = "out_of_materials";
                    break;
                }
                if (affordable < chunk.Count) chunk = chunk.GetRange(0, affordable);

                // Place the chunk with the build job.
                var req = new BuildRequest
                {
                    Piece = chunk[0].Piece.Prefab, NoSnap = chunk[0].Piece.NoSnap, SnapTolerance = snapTolerance
                };
                foreach (var r in chunk) req.Targets.Add(Target(r));
                // The build call's default time (8 s a point + 15 s), and, for each point over a built
                // floor (the build job walks onto it over the navmesh when out of reach), a full floor
                // walk, plus once the straight walk it falls back to and the time to place after it:
                // the build job starts a floor walk only with that much left. Within the plan's time.
                var chunkAims = chunk.ConvertAll(r => r.Aim);
                if (!Main(() => ElevatedCount(chunkAims), out var elevated, out merr)) { stopped = StopOf(merr); detail = merr; break; }
                long want = req.Targets.Count * Actions.BuildDefaultMsPerTarget + 15000;
                if (elevated > 0)
                    want += (long)elevated * Actions.LevelWalkTimeoutMs + Actions.StraightWalkTimeoutMs + Actions.BuildWalkReserveMs;
                var budget = (int)Math.Min(want, timeoutMs - run.Clock.ElapsedMilliseconds);
                req.TimeoutMs = Math.Max(budget, 1000);
                // cancel_actions during planning, materials or the last transfer: nothing is building
                // yet for Actions.Cancel to stop, so check right before the job starts.
                if (_cancel) { stopped = "cancelled"; break; }
                foreach (var r in chunk) attempted.Add(r.Piece.Id);
                SetStep(run, "building", req.Piece, chunk.Count);
                var body = Actions.Build(req);
                var parsed = Parse(body);
                var jobStopped = parsed != null && parsed.TryGetValue("stopped", out var so) ? so as string : null;
                var ok = parsed != null && parsed.TryGetValue("ok", out var oko) && oko is bool okb && okb;

                var placedHere = 0;
                lock (StatusLock) // plan_status reads the same tables
                    for (var i = 0; i < chunk.Count; i++)
                    {
                        var pc = chunk[i].Piece;
                        var t = req.Targets[i];
                        if (t.Result == "placed")
                        {
                            run.State.Done[pc.Id] = new DoneRecord
                            {
                                Pos = t.Placed ?? t.Ghost ?? chunk[i].Pos,
                                Yaw = !float.IsNaN(t.PlacedYaw) ? t.PlacedYaw : float.IsNaN(t.GhostYaw) ? pc.ExpectedYaw : t.GhostYaw,
                                How = "placed"
                            };
                            run.State.Failures.Remove(pc.Id);
                            placedHere++;
                            run.Placed++;
                        }
                        else if (t.Result != null)
                        {
                            run.State.Failures.TryGetValue(pc.Id, out var f);
                            run.State.Failures[pc.Id] = new Failure
                                { Reason = t.Result, Detail = t.Detail, Attempts = (f != null ? f.Attempts : 0) + 1 };
                            run.Failed++;
                        }
                        else attempted.Remove(pc.Id); // not attempted: eligible again
                        if (t.Result != null) attempts++;
                    }
                lastPass.Placed(placedHere);
                if (chunkCount++ > 0) chunks.Append(',');
                chunks.Append("{\"piece\":").Append(Json.Str(req.Piece)).Append(",\"count\":").Append(Containers.N(chunk.Count))
                    .Append(",\"placed\":").Append(Containers.N(placedHere))
                    .Append(",\"stopped\":").Append(Json.Str(ok ? jobStopped : ErrorOf(parsed, body))).Append('}');
                SaveState(run, null);

                if (!ok) { stopped = "error"; detail = ErrorOf(parsed, body); break; }
                if (jobStopped == "completed") continue;
                stopped = jobStopped ?? "error";
                if (stopped.StartsWith("error", StringComparison.Ordinal)) { detail = stopped; stopped = "error"; }
                if (stopped == "out_of_materials")
                {
                    // The build job stops so whenever HaveRequirements(CanBuild) fails, which also covers
                    // a required crafting station out of range.
                    var next = chunk.Find(r => !run.State.Done.ContainsKey(r.Piece.Id));
                    if (next != null && Main(() => Costs(new List<PlanPiece> { next.Piece }, false, 0f), out var one, out _))
                    {
                        missing = one.FindAll(n => n.Have < n.Required);
                        if (missing.Count == 0)
                        {
                            Main(() => StationOf(next.Piece.Prefab), out var station, out _);
                            if (station != null)
                            {
                                stopped = "missing_station";
                                detail = station + " must be in range of the player";
                                missing = null;
                            }
                        }
                    }
                }
            }

            SetStep(run, "stopped", null, 0);
            SaveState(run, stopped);
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"plan\":").Append(Json.Str(plan.Name)).Append(",\"dryRun\":false")
                .Append(",\"stopped\":").Append(Json.Str(stopped))
                .Append(ResultState.StopJson(ResultState.BuildPlan, stopped));
            if (detail != null) sb.Append(",\"detail\":").Append(Json.Str(detail));
            Counts(sb, run);
            sb.Append(",\"placedThisCall\":").Append(Containers.N(run.Placed))
                .Append(",\"foundThisCall\":").Append(Containers.N(run.Found))
                .Append(",\"failedThisCall\":").Append(Containers.N(run.Failed));
            sb.Append(",\"chunks\":[").Append(chunks).Append(']');
            sb.Append(",\"fetched\":[");
            for (var i = 0; i < fetched.Count; i++)
            {
                var f = fetched[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"item\":").Append(Json.Str(f.Prefab)).Append(",\"name\":").Append(Json.Str(f.Name))
                    .Append(",\"amount\":").Append(Containers.N(f.Amount)).Append(",\"container\":").Append(Json.Str(f.Container)).Append('}');
            }
            sb.Append(']');
            if (missing != null)
            {
                sb.Append(",\"missing\":[");
                for (var i = 0; i < missing.Count; i++)
                {
                    var n = missing[i];
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"item\":").Append(Json.Str(n.Prefab)).Append(",\"name\":").Append(Json.Str(n.Name))
                        .Append(",\"need\":").Append(Containers.N(n.Required)).Append(",\"have\":").Append(Containers.N(n.Have))
                        .Append(",\"short\":").Append(Containers.N(n.Required - n.Have)).Append('}');
                }
                sb.Append(']');
            }
            // A stop after the last pass with nothing placed since (out_of_materials, a build job stop) still lists that
            // pass's stuck pieces, so every piece states counts as stuck has its row.
            var current = stuck ?? lastPass.Current;
            if (stuck != null) StuckJson(sb, stuck, run);
            else if (current != null && current.Count > 0) StuckJson(sb, current, run);
            FailuresJson(sb, run);
            StatesJson(sb, run, current);
            sb.Append(",\"stateFile\":").Append(Json.Str(StatePath(plan.Name)))
                .Append(",\"elapsedMs\":").Append(run.Clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture)).Append('}');
            return sb.ToString();
        }

        // How many of the aims sit over a built floor the build job would walk onto (Actions.ElevatedFloorY). Main thread.
        private static int ElevatedCount(List<Vector3> aims)
        {
            var p = Player.m_localPlayer;
            if (p == null) throw new InvalidOperationException("not in game");
            var n = 0;
            foreach (var a in aims)
                if (!float.IsNaN(Actions.ElevatedFloorY(p, a))) n++;
            return n;
        }

        // Chunk: the first candidate's prefab and noSnap, every candidate sharing them, in order.
        private static List<Resolved> PickChunk(List<Resolved> sorted, int room)
        {
            var chunk = new List<Resolved>();
            if (sorted.Count == 0 || room <= 0) return chunk;
            var first = sorted[0].Piece;
            foreach (var r in sorted)
            {
                if (chunk.Count >= room) break;
                if (string.Equals(r.Piece.Prefab, first.Prefab, StringComparison.OrdinalIgnoreCase) && r.Piece.NoSnap == first.NoSnap)
                    chunk.Add(r);
            }
            return chunk;
        }

        private static BuildTarget Target(Resolved r)
        {
            var pc = r.Piece;
            var t = new BuildTarget
            {
                X = r.Aim.x, Y = r.Aim.y, Z = r.Aim.z, Rotation = pc.Rotation, Yaw = pc.Yaw, Face = pc.Face, AnchorSnap = pc.AnchorSnap
            };
            if (r.TargetPiece.HasValue)
            {
                t.TargetPiece = r.TargetPiece;
                t.TargetSnap = pc.TargetIndex;
            }
            return t;
        }

        private static bool Short(List<Need> needs)
        {
            return needs.Exists(n => n.Have < n.Required);
        }

        private static int Affordable(List<Need> needs, int count)
        {
            var k = count;
            foreach (var n in needs)
                if (n.PerPiece > 0) k = Math.Min(k, n.Have / n.PerPiece);
            return k;
        }

        // Walk to the nearest containers holding each missing item and take the shortfall.
        // Returns a plan stop reason (the human took over, cancel, death) or null.
        private static string Fetch(List<Need> needs, float radius, List<Fetched> fetched, out string detail)
        {
            detail = null;
            foreach (var n in needs)
            {
                var shortBy = n.Required - n.Have;
                if (shortBy <= 0) continue;
                if (!Main(() => Sources(n.Token, radius), out var sources, out var merr)) { detail = merr; return StopOf(merr); }
                foreach (var s in sources)
                {
                    if (shortBy <= 0) break;
                    if (_cancel) return "cancelled";
                    Navigation.PathResult path = null;
                    if (Navigation.Find(s.Pos.x, s.Pos.y, s.Pos.z, Pathfinding.AgentType.Humanoid, Navigation.DefaultWaitMs, out var found) == null &&
                        found.Waypoints.Count > 0)
                        path = found;
                    if (_cancel) return "cancelled"; // the path query can take seconds
                    var move = Parse(Actions.MoveTo(s.Pos.x, s.Pos.z, 1.5f, false, Actions.MoveDefaultTimeoutMs, path));
                    var ms = move != null && move.TryGetValue("stopped", out var mso) ? mso as string : null;
                    if (ms == "human_input" || ms == "cancelled" || ms == "dead" || ms == "not_in_game") return ms;
                    if (move == null || !(move.TryGetValue("ok", out var mok) && mok is bool mb && mb)) { detail = "move: busy"; return "busy"; }
                    if (_cancel) return "cancelled"; // a cancel between the walk and the transfer
                    var body = Actions.TransferItems(s.Id, Actions.PlayerSideId,
                        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { s.Prefab }, shortBy, "items");
                    var tr = Parse(body);
                    if (tr == null || !(tr.TryGetValue("ok", out var tok) && tok is bool tb && tb))
                    {
                        if (ErrorOf(tr, body) == "busy") { detail = "transfer: busy"; return "busy"; }
                        continue; // in use, too far, no access: try the next container
                    }
                    var moved = 0;
                    if (tr.TryGetValue("moved", out var mo) && mo is List<object> ml)
                        foreach (var m in ml)
                            if (m is Dictionary<string, object> row && row.TryGetValue("amount", out var a) && a is double d)
                                moved += (int)d;
                    if (moved <= 0) continue;
                    shortBy -= moved;
                    fetched.Add(new Fetched { Prefab = s.Prefab, Name = n.Name, Container = s.Id, Amount = moved });
                }
            }
            return null;
        }

        // ---- main-thread reads ----

        internal static string Validate(Plan plan)
        {
            var scene = ZNetScene.instance;
            if (scene == null || Player.m_localPlayer == null) return "not in game";
            foreach (var pc in plan.Pieces)
            {
                var go = scene.GetPrefab(pc.Prefab);
                if (go == null || go.GetComponent<Piece>() == null) return "piece " + pc.Id + ": unknown piece prefab '" + pc.Prefab + "'";
                pc.Prefab = go.name;
                if (pc.AnchorSnap >= 0)
                {
                    var n = SnapLocals(go).Count;
                    if (pc.AnchorSnap >= n) return "piece " + pc.Id + ": " + go.name + " has " + n + " snap points (anchorSnap " + pc.AnchorSnap + ")";
                }
            }
            return null;
        }

        /// <summary>
        ///     One planning pass, run by <see cref="RunSliced" /> a few pieces per frame: done detection
        ///     to a fixpoint (so targetSnapRef chains resolve), then the pose and support prediction of
        ///     every pending piece that is not blocked. A piece is looked at again only when the piece
        ///     its targetSnapRef names is found done, the only change that alters its result, so each
        ///     piece costs one done check (plus one per such change) and one pose. The game's snap
        ///     search is answered from one <see cref="SnapCache" /> for the pass. Main thread.
        /// </summary>
        private static IEnumerator StepWork(Run run, StepResult res)
        {
            try
            {
                var p = Player.m_localPlayer;
                if (p == null || ZNetScene.instance == null)
                {
                    res.Error = "not in game";
                    yield break;
                }
                var state = run.State;
                var index = IndexFor(run.Plan, state);
                yield return null;
                var snaps = SnapCacheFor(index);
                if (snaps != null)
                    foreach (var unit in snaps.Fill())
                        yield return unit;

                var dependents = new Dictionary<string, List<PlanPiece>>(StringComparer.Ordinal);
                var queue = new Queue<PlanPiece>();
                foreach (var pc in run.Plan.Pieces)
                {
                    if (pc.TargetRef != null)
                    {
                        if (!dependents.TryGetValue(pc.TargetRef, out var list)) dependents[pc.TargetRef] = list = new List<PlanPiece>();
                        list.Add(pc);
                    }
                    if (!state.Done.ContainsKey(pc.Id)) queue.Enqueue(pc);
                }
                var latest = new Dictionary<string, Resolved>(StringComparer.Ordinal);
                while (queue.Count > 0)
                {
                    var pc = queue.Dequeue();
                    if (state.Done.ContainsKey(pc.Id)) continue;
                    if (Player.m_localPlayer == null || ZNetScene.instance == null)
                    {
                        res.Error = "not in game";
                        yield break;
                    }
                    var r = Resolve(pc, state, index);
                    latest[pc.Id] = r;
                    if (r.Blocker == null)
                    {
                        var existing = FindPlaced(r, index, snaps);
                        if (existing != null)
                        {
                            lock (StatusLock)
                            {
                                state.Done[pc.Id] = new DoneRecord
                                    { Pos = existing.transform.position, Yaw = existing.transform.rotation.eulerAngles.y, How = "found" };
                                state.Failures.Remove(pc.Id);
                                run.Found++;
                            }
                            res.FoundNow++;
                            if (dependents.TryGetValue(pc.Id, out var deps))
                                foreach (var d in deps)
                                    if (!state.Done.ContainsKey(d.Id)) queue.Enqueue(d);
                        }
                    }
                    yield return null;
                }

                var me = p.transform.position;
                foreach (var pc in run.Plan.Pieces)
                {
                    if (state.Done.ContainsKey(pc.Id) || !latest.TryGetValue(pc.Id, out var r)) continue;
                    if (r.Blocker != null)
                    {
                        res.Stuck.Add(r);
                        continue;
                    }
                    if (Player.m_localPlayer == null || ZNetScene.instance == null)
                    {
                        res.Error = "not in game";
                        yield break;
                    }
                    Pose(r, snaps);
                    var support = PieceInspect.PredictSupport(r.Piece.Prefab, r.Pos, r.Rot, null, out var info);
                    if (info.Error != null && ZNetScene.instance.GetPrefab(r.Piece.Prefab)?.GetComponent<WearNTear>() == null)
                    {
                        r.Stands = true; // no WearNTear: the game never weighs its support
                        r.Grounded = true;
                    }
                    else if (info.Error != null)
                    {
                        r.Blocker = "error";
                        r.BlockerDetail = info.Error;
                    }
                    else
                    {
                        r.Support = support;
                        r.MinSupport = info.MinSupport;
                        r.Stands = info.WouldStand;
                        r.Grounded = info.Source == "terrain" || info.Source == "static";
                        if (!r.Stands) r.Blocker = "no_support";
                    }
                    r.Distance = Vector3.Distance(me, r.Pos);
                    if (r.Stands) res.Standing.Add(r);
                    else res.Stuck.Add(r);
                    yield return null;
                }
                res.Standing.Sort((a, b) =>
                {
                    if (a.Grounded != b.Grounded) return a.Grounded ? -1 : 1;
                    var dy = a.Pos.y.CompareTo(b.Pos.y);
                    return dy != 0 ? dy : a.Distance.CompareTo(b.Distance);
                });
            }
            finally { ReleaseProbes(); }
        }

        // The build aim point (docs/plan-schema.md, "Pose"), or the blocker; Pose adds the pivot.
        internal static Resolved Resolve(PlanPiece pc, State state, PieceIndex index)
        {
            var r = new Resolved { Piece = pc, Rot = Quaternion.Euler(0f, pc.ExpectedYaw, 0f) };
            Vector3? targetAt = null;
            if (pc.TargetRef != null)
            {
                if (!state.Done.TryGetValue(pc.TargetRef, out var rec))
                {
                    r.Blocker = "waiting_for";
                    r.BlockerDetail = pc.TargetRef;
                    return r;
                }
                targetAt = rec.Pos;
            }
            else if (pc.TargetSnapPos.HasValue) targetAt = pc.TargetSnapPos;

            if (targetAt.HasValue)
            {
                var target = index.Nearest(targetAt.Value, TargetPieceRadius);
                if (target == null)
                {
                    r.Blocker = "no_target_piece";
                    r.BlockerDetail = "no piece within " + Containers.N(TargetPieceRadius) + " m of " + Containers.Vec(targetAt.Value);
                    return r;
                }
                var snaps = new List<Transform>();
                target.GetSnapPoints(snaps);
                if (pc.TargetIndex >= snaps.Count)
                {
                    r.Blocker = "bad_target_snap";
                    r.BlockerDetail = Utils.GetPrefabName(target.gameObject) + " has " + snaps.Count + " snap points";
                    return r;
                }
                r.Aim = snaps[pc.TargetIndex].position;
                r.TargetPiece = target.transform.position;
                return r;
            }

            var y = pc.Y;
            if (float.IsNaN(y))
            {
                if (!ZoneSystem.instance.GetGroundHeight(new Vector3(pc.X, 0f, pc.Z), out var gy))
                {
                    r.Blocker = "no_ground";
                    return r;
                }
                y = gy;
            }
            r.Aim = new Vector3(pc.X, y, pc.Z);
            return r;
        }

        // The expected pivot of a resolved, unblocked piece (docs/plan-schema.md, "Pose"). Main thread.
        internal static void Pose(Resolved r, SnapCache snaps)
        {
            r.Pos = PivotOf(r, null, snaps);
        }

        /// <summary>
        ///     Where <c>Player.UpdatePlacementGhost</c> puts the piece's pivot when the build job aims at
        ///     <c>r.Aim</c> (rotation <c>r.Rot</c>, snap target <c>r.TargetPiece</c>): <see cref="GhostOf" />,
        ///     then the game's snapping (<see cref="SnapOf" />) unless the piece is <c>noSnap</c>.
        ///     <paramref name="exclude" />: a placed piece taken out of the world, to ask where the game
        ///     would have put that very piece. <paramref name="snaps" />: the pass's snap search, or null.
        ///     Main thread.
        /// </summary>
        internal static Vector3 PivotOf(Resolved r, GameObject exclude, SnapCache snaps)
        {
            var ghost = GhostOf(r, exclude);
            return r.Piece.NoSnap ? ghost : SnapOf(r, ghost, exclude, snaps);
        }

        /// <summary>
        ///     The ghost's pivot before the game's own snapping: the job's ray
        ///     (<see cref="Actions.PlacementRay" />) gives the point and normal (normal up on terrain); ground and clip pieces on terrain sit at the point; an
        ///     <c>anchorSnap</c> puts that snap point on it; anything else is lifted off it by its colliders
        ///     (<see cref="RestOf" />). With no ray hit (the surface is a plan piece not built yet) the point
        ///     is the aim and the normal faces back along the ray. <paramref name="exclude" />: a placed
        ///     piece the ray passes through, to ask where the game would have put that very piece.
        ///     <paramref name="nearestToAim" />: the ray's hit nearest the aim point instead of its first
        ///     (<see cref="Actions.NearestPlacementHit" />). Main thread.
        /// </summary>
        private static Vector3 GhostOf(Resolved r, GameObject exclude, bool nearestToAim = false)
        {
            var pc = r.Piece;
            var prefab = ZNetScene.instance.GetPrefab(pc.Prefab);
            var piece = prefab.GetComponent<Piece>();
            var p = Player.m_localPlayer;
            if (p == null) return r.Aim;
            var dir = float.IsNaN(pc.Face) ? Vector3.down : Quaternion.Euler(0f, pc.Face, 0f) * Vector3.forward;
            var snapTarget = r.TargetPiece.HasValue;
            var point = r.Aim;
            var normal = -dir;
            var onTerrain = false;
            var mask = Actions.PlaceRayMask(p, piece.m_waterPiece || piece.m_noInWater);
            if (nearestToAim && !snapTarget
                    ? Actions.NearestPlacementHit(r.Aim, dir, mask, exclude, out var hit)
                    : Actions.PlacementRay(r.Aim, dir, snapTarget, r.TargetPiece ?? r.Aim, mask, exclude, out hit))
            {
                if (!snapTarget) point = hit.point; // the prefix reports a targetSnap's aim itself
                normal = hit.normal;
                onTerrain = hit.collider.GetComponent<Heightmap>() != null;
            }
            else if (snapTarget) normal = Vector3.up; // no ray near the snap point: the snap point itself is the hit
            if (onTerrain) normal = Vector3.up;

            // m_manualSnapPoint >= 0: point + rotation * -snapPoint.localPosition, in either branch.
            Vector3? anchored = null;
            if (pc.AnchorSnap >= 0)
            {
                var snaps = new List<Transform>();
                piece.GetSnapPoints(snaps);
                if (pc.AnchorSnap < snaps.Count) anchored = point + r.Rot * -snaps[pc.AnchorSnap].localPosition;
            }
            // Hoe/cultivator ops without noSnap use the ground height under the player's feet when
            // placed instead of the point's y (docs/plan-schema.md); the plan cannot know where the
            // player will stand, so the pose keeps the point.
            if (((piece.m_groundPiece || piece.m_clipGround) && onTerrain) || piece.m_clipEverything)
                return anchored ?? point;
            var rest = RestOf(prefab, r.Rot, normal, Actions.PlaceRayMask(p, false));
            if (!rest.HasColliders) return point; // the game leaves the ghost where it was; take the point
            if (anchored.HasValue) return anchored.Value;
            // With no usable collider the game's closest point stays Vector3.zero, so the lift is the
            // ghost's own position (point + normal * 50).
            var lift = rest.Found ? rest.Offset : point + normal * 50f;
            if (piece.m_waterPiece) lift.y = 3f;
            return point + lift;
        }

        private const float SnapRadius = 0.5f;          // UpdatePlacementGhost's FindClosestSnapPoints(ghost, 0.5f)
        private const float SnapSearchRadius = 10f;     // FindClosestSnapPoints' Piece.GetSnapPoints(ghost, 10f)
        private const float SnapOverlapDistance = 0.05f; // IsOverlappingOtherPiece

        /// <summary>
        ///     The game's snapping of a ghost at <paramref name="ghost" /> (UpdatePlacementGhost without
        ///     AltPlace): <c>FindClosestSnapPoints</c> takes the ghost's snap points (only the
        ///     <c>anchorSnap</c> one when given) and the snap points of every piece with a collider within
        ///     10 m of the ghost (<see cref="Piece.GetSnapPoints(Vector3, float, List{Transform}, List{Piece})" />,
        ///     which skips the ghost layer), pairs each with the nearest within 0.5 m and keeps the closest
        ///     pair (a, b); the ghost moves by b - a unless <c>IsOverlappingOtherPiece</c>: a piece of the
        ///     same prefab already within 0.05 m of the moved pivot (and, for <c>m_allowRotatedOverlap</c>,
        ///     turned at most 10° from it). <paramref name="exclude" />'s snap points and pivot are left out.
        ///     <paramref name="snaps" /> answers it without a physics query when it can; the game's query
        ///     below runs otherwise. Main thread.
        /// </summary>
        private static Vector3 SnapOf(Resolved r, Vector3 ghost, GameObject exclude, SnapCache snaps)
        {
            var prefab = ZNetScene.instance.GetPrefab(r.Piece.Prefab);
            var locals = SnapLocals(prefab);
            if (locals.Count == 0) return ghost;
            if (snaps != null && snaps.TrySnap(ghost, r.Rot, locals, r.Piece.AnchorSnap, exclude, prefab.name,
                    prefab.GetComponent<Piece>().m_allowRotatedOverlap, out var cached))
                return cached;
            var targets = new List<Transform>();
            var pieces = new List<Piece>();
            Piece.GetSnapPoints(ghost, SnapSearchRadius, targets, pieces);
            if (exclude != null)
            {
                targets.RemoveAll(t => t == null || t.IsChildOf(exclude.transform));
                pieces.RemoveAll(pc => pc == null || pc.transform.IsChildOf(exclude.transform));
            }
            var anchor = r.Piece.AnchorSnap;
            var found = false;
            var best = 9999999f;
            Vector3 a = default, b = default;
            for (var i = 0; i < locals.Count; i++)
            {
                if (anchor >= 0 && i != anchor) continue;
                var sp = ghost + r.Rot * locals[i];
                // FindClosestSnappoint: the nearest target within the radius.
                Transform closest = null;
                var dist = 999999f;
                foreach (var t in targets)
                {
                    var d = Vector3.Distance(t.position, sp);
                    if (!(d > SnapRadius) && d < dist)
                    {
                        closest = t;
                        dist = d;
                    }
                }
                if (closest == null || !(dist < best)) continue;
                best = dist;
                a = sp;
                b = closest.position;
                found = true;
            }
            if (!found) return ghost;
            var moved = b - (a - ghost);
            var allowRotated = prefab.GetComponent<Piece>().m_allowRotatedOverlap;
            foreach (var other in pieces)
                if (Vector3.Distance(moved, other.transform.position) < SnapOverlapDistance &&
                    (!allowRotated || !(Quaternion.Angle(other.transform.rotation, r.Rot) > 10f)) &&
                    other.gameObject.name.StartsWith(prefab.name, StringComparison.Ordinal))
                    return ghost;
            return moved;
        }

        private struct Rest
        {
            public bool HasColliders, Found;
            public Vector3 Offset;
        }

        private static readonly RestLru RestCache = new RestLru(4096);
        private static readonly Dictionary<string, GameObject> Probes = new Dictionary<string, GameObject>(StringComparer.Ordinal);

        // UpdatePlacementGhost's collider rule: the ghost at point + normal * 50 with the rotation,
        // the closest point to the ray point over its enabled, non-trigger, non-concave colliders,
        // lift = ghost position - that point. The ghost is the prefab moved rigidly, so with the
        // prefab's colliders unrotated at a pivot O, that closest point is ghost + rot * (C - O), C
        // the point closest to O + rot^-1 * (-50 * normal), and lift = rot * (O - C). C is measured on
        // one probe per prefab, made the way SetupPlacementGhost makes the ghost (PlanPreview.InertCopy,
        // colliders outside m_placeRayMask disabled) and kept until ReleaseProbes; the lift does not
        // depend on the point, so it is cached per prefab, rotation and normal (least recently used
        // dropped first). Main thread.
        private static Rest RestOf(GameObject prefab, Quaternion rot, Vector3 normal, int placeRayMask)
        {
            var key = prefab.name + "|" + rot.x.ToString("R", CultureInfo.InvariantCulture) + "," + rot.y.ToString("R", CultureInfo.InvariantCulture) +
                      "," + rot.z.ToString("R", CultureInfo.InvariantCulture) + "," + rot.w.ToString("R", CultureInfo.InvariantCulture) +
                      "|" + normal.x.ToString("R", CultureInfo.InvariantCulture) + "," + normal.y.ToString("R", CultureInfo.InvariantCulture) +
                      "," + normal.z.ToString("R", CultureInfo.InvariantCulture);
            if (RestCache.TryGet(key, out var known)) return known;

            var g = ProbeOf(prefab, placeRayMask);
            var rest = new Rest();
            var colliders = g.GetComponentsInChildren<Collider>();
            rest.HasColliders = colliders.Length != 0;
            var origin = g.transform.position;
            var query = origin + Quaternion.Inverse(rot) * (normal * -50f);
            var closest = Vector3.zero;
            var best = 999999f;
            foreach (var c in colliders)
            {
                if (c.isTrigger || !c.enabled) continue;
                var mesh = c as MeshCollider;
                if (mesh != null && !mesh.convex) continue;
                var cp = c.ClosestPoint(query);
                var d = Vector3.Distance(cp, query);
                if (d < best)
                {
                    closest = cp;
                    best = d;
                    rest.Found = true;
                }
            }
            if (rest.Found) rest.Offset = rot * (origin - closest);
            RestCache.Put(key, rest);
            return rest;
        }

        // The prefab's probe: unrotated at the world origin, on the ghost layer (no piece ray, snap
        // search or piece list sees it), alive until ReleaseProbes. Main thread.
        private static GameObject ProbeOf(GameObject prefab, int placeRayMask)
        {
            if (Probes.TryGetValue(prefab.name, out var g) && g != null) return g;
            g = PlanPreview.InertCopy(prefab, Vector3.zero, Quaternion.identity, null);
            foreach (var c in g.GetComponentsInChildren<Collider>())
                if (((1 << c.gameObject.layer) & placeRayMask) == 0) c.enabled = false;
            var ghostLayer = LayerMask.NameToLayer("ghost");
            foreach (var t in g.GetComponentsInChildren<Transform>()) t.gameObject.layer = ghostLayer;
            Probes[prefab.name] = g;
            return g;
        }

        /// <summary>Destroy the collider probes; every main-thread read that computes poses ends with it.</summary>
        internal static void ReleaseProbes()
        {
            foreach (var g in Probes.Values)
            {
                if (g == null) continue;
                g.SetActive(false);
                UnityEngine.Object.Destroy(g);
            }
            Probes.Clear();
        }

        // A bounded cache that drops the least recently used entry. Main thread.
        private sealed class RestLru
        {
            private readonly int _capacity;
            private readonly Dictionary<string, LinkedListNode<KeyValuePair<string, Rest>>> _map =
                new Dictionary<string, LinkedListNode<KeyValuePair<string, Rest>>>(StringComparer.Ordinal);
            private readonly LinkedList<KeyValuePair<string, Rest>> _order = new LinkedList<KeyValuePair<string, Rest>>(); // most recent first

            public RestLru(int capacity)
            {
                _capacity = capacity;
            }

            public bool TryGet(string key, out Rest value)
            {
                if (!_map.TryGetValue(key, out var node))
                {
                    value = default;
                    return false;
                }
                _order.Remove(node);
                _order.AddFirst(node);
                value = node.Value.Value;
                return true;
            }

            public void Put(string key, Rest value)
            {
                if (_map.TryGetValue(key, out var old)) _order.Remove(old);
                else if (_map.Count >= _capacity)
                {
                    var last = _order.Last;
                    _order.RemoveLast();
                    _map.Remove(last.Value.Key);
                }
                _map[key] = _order.AddFirst(new KeyValuePair<string, Rest>(key, value));
            }
        }

        // Snap points of a prefab in Piece.GetSnapPoints order, in the root's local frame.
        internal static List<Vector3> SnapLocals(GameObject prefab)
        {
            var list = new List<Vector3>();
            var piece = prefab != null ? prefab.GetComponent<Piece>() : null;
            if (piece == null) return list;
            var snaps = new List<Transform>();
            piece.GetSnapPoints(snaps);
            var root = prefab.transform;
            var inv = Quaternion.Inverse(root.rotation);
            foreach (var s in snaps) list.Add(inv * (s.position - root.position));
            return list;
        }

        /// <summary>
        ///     The placed piece that is this plan piece: same prefab, yaw within <see cref="DoneYawDegrees" />,
        ///     and within <see cref="DoneDistance" /> of where the game would have placed it, computed with
        ///     that piece itself taken out of the world (built, it would take the ray and offer its own snap
        ///     points): the ghost before snapping, or, for a piece within the snap radius of it, the ghost
        ///     the game's snapping makes of it with the pieces standing now. The ghost comes from the
        ///     ray's first hit, then from its hit nearest the aim point: a piece built after this one
        ///     can cover the aim (a floor laid on a wall's top edge sits within the ray's 1.5 m above
        ///     the wall's base), so the first hit lands on it and the standing piece would read as
        ///     missing and be built again on top.
        /// </summary>
        internal static Piece FindPlaced(Resolved r, PieceIndex index, SnapCache snaps)
        {
            var pc = r.Piece;
            var near = new List<Piece>();
            index.Near(r.Aim, CandidateRadius, near);
            foreach (var c in near)
            {
                if (!string.Equals(Utils.GetPrefabName(c.gameObject), pc.Prefab, StringComparison.OrdinalIgnoreCase)) continue;
                if (Mathf.Abs(Mathf.DeltaAngle(c.transform.rotation.eulerAngles.y, pc.ExpectedYaw)) > DoneYawDegrees) continue;
                for (var pass = 0; pass < 2; pass++)
                {
                    var ghost = GhostOf(r, c.gameObject, pass == 1);
                    var d = Vector3.Distance(c.transform.position, ghost);
                    if (d < DoneDistance) return c;
                    if (!pc.NoSnap && d < SnapRadius + DoneDistance &&
                        Vector3.Distance(c.transform.position, SnapOf(r, ghost, c.gameObject, snaps)) < DoneDistance)
                        return c;
                }
            }
            return null;
        }

        /// <summary>
        ///     The loaded pieces around a plan, read once (<see cref="Piece.GetAllPiecesInRadius" /> walks
        ///     every loaded piece) and bucketed on a grid, so a planning pass costs one scan rather than
        ///     one per plan piece. A query outside the read sphere scans directly. Main thread, one pass.
        /// </summary>
        internal sealed class PieceIndex
        {
            private const float Cell = 8f;
            private readonly Vector3 _center;
            private readonly float _radius;
            public Vector3 Center => _center;
            public float Radius => _radius; // 0: nothing was read
            private readonly Dictionary<long, List<Piece>> _cells = new Dictionary<long, List<Piece>>();

            public PieceIndex(Vector3 center, float radius)
            {
                _center = center;
                _radius = radius;
                if (radius <= 0f) return;
                var all = new List<Piece>();
                Piece.GetAllPiecesInRadius(center, radius, all);
                foreach (var pc in all)
                {
                    if (pc == null) continue;
                    var pos = pc.transform.position;
                    var k = Key(CellOf(pos.x), CellOf(pos.z));
                    if (!_cells.TryGetValue(k, out var list)) _cells[k] = list = new List<Piece>();
                    list.Add(pc);
                }
            }

            private static int CellOf(float v) => Mathf.FloorToInt(v / Cell);
            private static long Key(int x, int z) => ((long)x << 32) ^ (uint)z;

            public void Near(Vector3 at, float radius, List<Piece> into)
            {
                if (Vector3.Distance(at, _center) + radius > _radius)
                {
                    Piece.GetAllPiecesInRadius(at, radius, into);
                    return;
                }
                int x0 = CellOf(at.x - radius), x1 = CellOf(at.x + radius), z0 = CellOf(at.z - radius), z1 = CellOf(at.z + radius);
                for (var x = x0; x <= x1; x++)
                for (var z = z0; z <= z1; z++)
                {
                    if (!_cells.TryGetValue(Key(x, z), out var list)) continue;
                    foreach (var pc in list)
                        if (pc != null && Vector3.Distance(at, pc.transform.position) < radius) into.Add(pc);
                }
            }

            public Piece Nearest(Vector3 at, float radius)
            {
                var near = new List<Piece>();
                Near(at, radius, near);
                Piece best = null;
                var bestD = float.MaxValue;
                foreach (var pc in near)
                {
                    var d = Vector3.Distance(pc.transform.position, at);
                    if (d < bestD)
                    {
                        best = pc;
                        bestD = d;
                    }
                }
                return best;
            }
        }

        /// <summary>The snap search of a pass over <paramref name="index" />'s sphere, or null when it read nothing.</summary>
        internal static SnapCache SnapCacheFor(PieceIndex index)
        {
            return index.Radius > 0f ? new SnapCache(index.Center, index.Radius + SnapSearchRadius) : null;
        }

        /// <summary>
        ///     <see cref="SnapOf" />'s snap search for every ghost of one planning pass, from one overlap
        ///     query over the pass's whole area (<see cref="Fill" />) instead of one
        ///     <see cref="Piece.GetSnapPoints(Vector3, float, List{Transform}, List{Piece})" /> per ghost:
        ///     the pieces whose colliders on the piece layers it returns, their snap points and pivots on
        ///     grids, and their colliders, which settle whether a piece has one within 10 m of a ghost
        ///     (the game's membership rule). A ghost whose 10 m sphere leaves the area, a membership the
        ///     colliders cannot settle (a non-convex mesh collider only partly inside, a collider within
        ///     1 cm of the 10 m edge), two different snap points at the same nearest distance (the game
        ///     keeps the first its own query returns), more colliders near the ghost than the game's query
        ///     buffer holds, or a piece destroyed since the fill is left to the game's own query, so the
        ///     answer is always the game's. Main thread, one pass.
        /// </summary>
        internal sealed class SnapCache
        {
            private const int GameBuffer = 2000;   // Piece.s_pieceColliders: the game's query sees at most this many
            private const float SnapCell = 1f;
            private const float CountCell = 4f;
            private const float Edge = 0.01f;      // membership closer than this to the 10 m edge is the game's to decide
            private const int FillUnit = 256;      // colliders per planning unit

            private struct Snap
            {
                public Transform T;
                public Piece Owner;
                public Vector3 Pos;
            }

            private readonly Vector3 _center;
            private readonly float _radius;
            private bool _ready;
            private int _total;
            private float _maxExtent;
            private readonly Dictionary<Piece, List<Collider>> _colliders = new Dictionary<Piece, List<Collider>>();
            private readonly Dictionary<Vector3Int, List<Snap>> _snaps = new Dictionary<Vector3Int, List<Snap>>();
            private readonly Dictionary<Vector3Int, List<Piece>> _pivots = new Dictionary<Vector3Int, List<Piece>>();
            private readonly Dictionary<Vector2Int, int> _counts = new Dictionary<Vector2Int, int>();

            public SnapCache(Vector3 center, float radius)
            {
                _center = center;
                _radius = radius;
            }

            /// <summary>Read the area: one unit per <see cref="FillUnit" /> colliders.</summary>
            public IEnumerable Fill()
            {
                var cols = Physics.OverlapSphere(_center, _radius, LayerMask.GetMask("piece", "piece_nonsolid"));
                _total = cols.Length;
                for (var i = 0; i < cols.Length; i++)
                {
                    var c = cols[i];
                    if (c != null)
                    {
                        var b = c.bounds;
                        _maxExtent = Mathf.Max(_maxExtent, b.extents.magnitude);
                        var ck = new Vector2Int(Mathf.FloorToInt(b.center.x / CountCell), Mathf.FloorToInt(b.center.z / CountCell));
                        _counts[ck] = (_counts.TryGetValue(ck, out var n) ? n : 0) + 1;
                        var owner = c.GetComponentInParent<Piece>();
                        if (owner != null)
                        {
                            if (!_colliders.TryGetValue(owner, out var list))
                            {
                                _colliders[owner] = list = new List<Collider>();
                                var pts = new List<Transform>();
                                owner.GetSnapPoints(pts);
                                foreach (var t in pts) Add(_snaps, CellOf(t.position, SnapCell), new Snap { T = t, Owner = owner, Pos = t.position });
                                Add(_pivots, CellOf(owner.transform.position, SnapCell), owner);
                            }
                            list.Add(c);
                        }
                    }
                    if ((i + 1) % FillUnit == 0) yield return null;
                }
                _ready = true;
            }

            private static void Add<TK, TV>(Dictionary<TK, List<TV>> grid, TK key, TV v)
            {
                if (!grid.TryGetValue(key, out var list)) grid[key] = list = new List<TV>();
                list.Add(v);
            }

            private static Vector3Int CellOf(Vector3 v, float cell)
            {
                return new Vector3Int(Mathf.FloorToInt(v.x / cell), Mathf.FloorToInt(v.y / cell), Mathf.FloorToInt(v.z / cell));
            }

            // 1: the piece has a collider within SnapSearchRadius of g; 0: it has none; -1: unknown.
            private int Member(Piece pc, Vector3 g)
            {
                if (!_colliders.TryGetValue(pc, out var cols)) return 0; // none in the area, so none near g
                var unknown = false;
                foreach (var c in cols)
                {
                    if (c == null || !c.enabled || !c.gameObject.activeInHierarchy) // changed since the fill
                    {
                        unknown = true;
                        continue;
                    }
                    var b = c.bounds;
                    if (b.SqrDistance(g) > (SnapSearchRadius + Edge) * (SnapSearchRadius + Edge)) continue;
                    var mesh = c as MeshCollider;
                    if (mesh != null && !mesh.convex)
                    {
                        // Its triangles lie within its bounds: inside when the whole box is.
                        var far = new Vector3(Mathf.Max(Mathf.Abs(g.x - b.min.x), Mathf.Abs(g.x - b.max.x)),
                            Mathf.Max(Mathf.Abs(g.y - b.min.y), Mathf.Abs(g.y - b.max.y)),
                            Mathf.Max(Mathf.Abs(g.z - b.min.z), Mathf.Abs(g.z - b.max.z)));
                        if (far.magnitude <= SnapSearchRadius - Edge) return 1;
                        unknown = true;
                        continue;
                    }
                    var d = Vector3.Distance(c.ClosestPoint(g), g);
                    if (d <= SnapSearchRadius - Edge) return 1;
                    if (d <= SnapSearchRadius + Edge) unknown = true;
                }
                return unknown ? -1 : 0;
            }

            // An upper bound on the colliders the game's query around g returns (each one's bounds
            // centre lies within SnapSearchRadius + its extent of g), counted only when it matters.
            private bool MayOverflow(Vector3 g)
            {
                if (_total <= GameBuffer) return false;
                var reach = SnapSearchRadius + _maxExtent;
                int x0 = Mathf.FloorToInt((g.x - reach) / CountCell), x1 = Mathf.FloorToInt((g.x + reach) / CountCell);
                int z0 = Mathf.FloorToInt((g.z - reach) / CountCell), z1 = Mathf.FloorToInt((g.z + reach) / CountCell);
                if ((long)(x1 - x0 + 1) * (z1 - z0 + 1) > 4096) return true;
                var n = 0;
                for (var x = x0; x <= x1; x++)
                for (var z = z0; z <= z1; z++)
                    if (_counts.TryGetValue(new Vector2Int(x, z), out var k))
                        n += k;
                return n > GameBuffer;
            }

            /// <summary>
            ///     SnapOf's answer for a ghost at <paramref name="ghost" />, when this pass can give it
            ///     exactly; false leaves it to the game's own query.
            /// </summary>
            public bool TrySnap(Vector3 ghost, Quaternion rot, List<Vector3> locals, int anchor, GameObject exclude,
                string prefabName, bool allowRotated, out Vector3 result)
            {
                result = ghost;
                if (!_ready || Vector3.Distance(ghost, _center) + SnapSearchRadius > _radius || MayOverflow(ghost)) return false;
                var ex = exclude != null ? exclude.transform : null;
                var found = false;
                var bestTie = false;
                var best = 9999999f;
                Vector3 a = default, b = default;
                for (var i = 0; i < locals.Count; i++)
                {
                    if (anchor >= 0 && i != anchor) continue;
                    var sp = ghost + rot * locals[i];
                    // FindClosestSnappoint over the members' snap points: the nearest within the radius.
                    var has = false;
                    var tie = false;
                    var dist = 999999f;
                    var closest = default(Vector3);
                    var lo = CellOf(sp - Vector3.one * SnapRadius, SnapCell);
                    var hi = CellOf(sp + Vector3.one * SnapRadius, SnapCell);
                    for (var x = lo.x; x <= hi.x; x++)
                    for (var y = lo.y; y <= hi.y; y++)
                    for (var z = lo.z; z <= hi.z; z++)
                    {
                        if (!_snaps.TryGetValue(new Vector3Int(x, y, z), out var list)) continue;
                        foreach (var s in list)
                        {
                            if (s.T == null || s.Owner == null) return false;
                            var d = Vector3.Distance(s.Pos, sp);
                            if (d > SnapRadius || d > dist) continue;
                            if (ex != null && s.T.IsChildOf(ex)) continue;
                            var m = Member(s.Owner, ghost);
                            if (m < 0) return false;
                            if (m == 0) continue;
                            if (d < dist)
                            {
                                dist = d;
                                closest = s.Pos;
                                has = true;
                                tie = false;
                            }
                            else if (!s.Pos.Equals(closest)) tie = true; // exact: Vector3 == is approximate
                        }
                    }
                    if (!has || !(dist < best)) continue;
                    best = dist;
                    a = sp;
                    b = closest;
                    bestTie = tie;
                    found = true;
                }
                if (!found) return true;
                if (bestTie) return false;
                var moved = b - (a - ghost);
                // IsOverlappingOtherPiece over the members.
                var plo = CellOf(moved - Vector3.one * SnapOverlapDistance, SnapCell);
                var phi = CellOf(moved + Vector3.one * SnapOverlapDistance, SnapCell);
                for (var x = plo.x; x <= phi.x; x++)
                for (var y = plo.y; y <= phi.y; y++)
                for (var z = plo.z; z <= phi.z; z++)
                {
                    if (!_pivots.TryGetValue(new Vector3Int(x, y, z), out var list)) continue;
                    foreach (var other in list)
                    {
                        if (other == null) return false;
                        if (ex != null && other.transform.IsChildOf(ex)) continue;
                        if (!(Vector3.Distance(moved, other.transform.position) < SnapOverlapDistance) ||
                            (allowRotated && Quaternion.Angle(other.transform.rotation, rot) > 10f) ||
                            !other.gameObject.name.StartsWith(prefabName, StringComparison.Ordinal))
                            continue;
                        var m = Member(other, ghost);
                        if (m < 0) return false;
                        if (m == 1) return true; // result stays the ghost
                    }
                }
                result = moved;
                return true;
            }
        }

        /// <summary>
        ///     An index over the sphere around every point a pass can look up: pending pieces' aims and
        ///     targetSnap positions, done pieces (targetSnapRef targets), plus the candidate radius.
        /// </summary>
        internal static PieceIndex IndexFor(Plan plan, State state)
        {
            var b = new Bounds();
            var any = false;
            var fallbackY = Player.m_localPlayer != null ? Player.m_localPlayer.transform.position.y : 0f;
            foreach (var pc in plan.Pieces)
            {
                if (state.Done.TryGetValue(pc.Id, out var rec)) Grow(ref b, ref any, rec.Pos);
                if (pc.TargetSnapPos.HasValue) Grow(ref b, ref any, pc.TargetSnapPos.Value);
                if (!pc.HasXZ) continue;
                var y = pc.Y;
                if (float.IsNaN(y) && !ZoneSystem.instance.GetGroundHeight(new Vector3(pc.X, 0f, pc.Z), out y)) y = fallbackY;
                Grow(ref b, ref any, new Vector3(pc.X, y, pc.Z));
            }
            return any ? new PieceIndex(b.center, b.extents.magnitude + IndexMargin) : new PieceIndex(Vector3.zero, 0f);
        }

        private static void Grow(ref Bounds b, ref bool any, Vector3 v)
        {
            if (any) b.Encapsulate(v);
            else b = new Bounds(v, Vector3.zero);
            any = true;
        }

        // Resource cost of the pieces, the way Player.HaveRequirements(CanBuild) and the placement's
        // ConsumeResources(m_resources, 0) count it: requirements with an item and m_amount > 0,
        // nothing under the piece's free-build global key or the no-cost cheat. PerPiece is set for a
        // single-prefab list (a chunk). withContainers: also count what loaded containers within the
        // radius hold (the dry run).
        private static List<Need> Costs(List<PlanPiece> pieces, bool withContainers, float radius)
        {
            var p = Player.m_localPlayer;
            if (p == null) throw new InvalidOperationException("not in game");
            var byToken = new Dictionary<string, Need>(StringComparer.Ordinal);
            var order = new List<Need>();
            var perPrefab = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var pc in pieces) perPrefab[pc.Prefab] = (perPrefab.TryGetValue(pc.Prefab, out var c) ? c : 0) + 1;
            foreach (var kv in perPrefab)
            {
                var piece = ZNetScene.instance.GetPrefab(kv.Key)?.GetComponent<Piece>();
                if (piece == null || p.NoCostCheat() || ZoneSystem.instance.GetGlobalKey(piece.FreeBuildKey())) continue;
                foreach (var req in piece.m_resources)
                {
                    if (req.m_resItem == null || req.m_amount <= 0) continue;
                    var token = req.m_resItem.m_itemData.m_shared.m_name;
                    if (!byToken.TryGetValue(token, out var n))
                    {
                        n = new Need { Prefab = req.m_resItem.gameObject.name, Token = token, Name = StationLoad.Localize(token) };
                        byToken[token] = n;
                        order.Add(n);
                    }
                    n.Required += req.m_amount * kv.Value;
                    if (perPrefab.Count == 1) n.PerPiece += req.m_amount;
                }
            }
            var inv = p.GetInventory();
            foreach (var n in order)
            {
                n.Have = inv.CountItems(n.Token);
                if (withContainers)
                {
                    foreach (var s in Sources(n.Token, radius))
                    {
                        var cont = Containers.FindLoaded(s.Id);
                        if (cont != null) n.InContainers += cont.GetInventory().CountItems(n.Token);
                    }
                }
            }
            return order;
        }

        // Loaded, accessible, not-in-use containers within radius holding the item, nearest first.
        private static List<Source> Sources(string token, float radius)
        {
            var p = Player.m_localPlayer;
            var list = new List<Source>();
            if (p == null) return list;
            var playerId = Game.instance.GetPlayerProfile().GetPlayerID();
            var me = p.transform.position;
            foreach (var c in UnityEngine.Object.FindObjectsByType<Container>(FindObjectsSortMode.None))
            {
                var view = Containers.NetView(c);
                var inv = c != null ? c.GetInventory() : null;
                if (view == null || !view.IsValid() || inv == null) continue;
                var d = Vector3.Distance(me, c.transform.position);
                if (d > radius || Containers.InUse(c, view) || !Containers.HasAccess(c, playerId)) continue;
                ItemDrop.ItemData sample = null;
                foreach (var it in inv.GetAllItems())
                    if (it.m_shared.m_name == token)
                    {
                        sample = it;
                        break;
                    }
                if (sample == null) continue;
                list.Add(new Source { Id = Containers.Id(view.GetZDO()), Prefab = Containers.ItemPrefab(sample), Pos = c.transform.position, Distance = d });
            }
            list.Sort((a, b) => a.Distance.CompareTo(b.Distance));
            return list;
        }

        private static string StationOf(string prefab)
        {
            var piece = ZNetScene.instance?.GetPrefab(prefab)?.GetComponent<Piece>();
            return piece != null && piece.m_craftingStation != null ? StationLoad.Localize(piece.m_craftingStation.m_name) : null;
        }

        private const string SlowMainError = "a planning read ran longer than 5 s on the main thread";

        // Run f on the main thread. A call the game has not started within MainThreadMs is abandoned
        // (it never runs); one already running is waited for, so it never touches the state while
        // this thread goes on, and reported as SlowMainError.
        private static bool Main<T>(Func<T> f, out T result, out string error)
        {
            error = null;
            result = default;
            var started = 0; // 0 queued, 1 running, -1 abandoned
            var finished = new ManualResetEventSlim(false); // not disposed: an abandoned call may still be dequeued
            T value = default;
            Exception thrown = null;
            var completed = MainThreadDispatcher.RunBlocking(() =>
            {
                if (Interlocked.CompareExchange(ref started, 1, 0) != 0) return 0;
                try { value = f(); }
                catch (Exception ex) { thrown = ex; }
                finally { finished.Set(); }
                return 0;
            }, MainThreadMs, out _, out _);
            if (!completed)
            {
                if (Interlocked.CompareExchange(ref started, -1, 0) == 0)
                {
                    error = "the game did not tick (paused or quit)";
                    return false;
                }
                finished.Wait();
                error = SlowMainError;
                return false;
            }
            if (thrown != null)
            {
                error = thrown.Message;
                return false;
            }
            result = value;
            return true;
        }

        // The plan stop reason for a failed Main call.
        private static string StopOf(string mainError)
        {
            return mainError == SlowMainError ? "main_thread_timeout" : "not_in_game";
        }

        /// <summary>
        ///     Run <paramref name="work" /> on the main thread one slice per frame: each frame it advances
        ///     until <see cref="SliceMs" /> is spent (the unit running then finishes), so a long planning
        ///     read never stalls a frame. Null once the work ends; otherwise a plan stop reason:
        ///     <c>timeout</c> once <paramref name="clock" /> passes <paramref name="deadlineMs" />,
        ///     <c>cancelled</c> when <paramref name="cancel" /> says so, or <see cref="StopOf" /> of a slice
        ///     that failed (the game not ticking, a unit over 5 s, an exception; <paramref name="detail" />
        ///     says which). Unfinished work is disposed on the main thread, which runs its finally blocks.
        ///     HTTP thread.
        /// </summary>
        internal static string RunSliced(IEnumerator work, Stopwatch clock, long deadlineMs, Func<bool> cancel, out string detail)
        {
            detail = null;
            var lastFrame = -1; // main thread only
            string stop;
            while (true)
            {
                if (cancel != null && cancel()) { stop = "cancelled"; break; }
                if (clock.ElapsedMilliseconds > deadlineMs) { stop = "timeout"; break; }
                if (!Main(() =>
                    {
                        if (Time.frameCount == lastFrame) return 0; // this frame had its slice
                        lastFrame = Time.frameCount;
                        var sw = Stopwatch.StartNew();
                        while (sw.ElapsedMilliseconds < SliceMs)
                            if (!work.MoveNext()) return 2;
                        return 1;
                    }, out var st, out var merr))
                {
                    stop = StopOf(merr);
                    detail = merr;
                    break;
                }
                if (st == 2) return null;
                if (st == 0) Thread.Sleep(1);
            }
            // Not waited for: when the game does not tick it runs once it does.
            MainThreadDispatcher.RunBlocking(() =>
            {
                (work as IDisposable)?.Dispose();
                return 0;
            }, 0, out _, out _);
            return stop;
        }

        // ---- plan_status ----

        /// <summary>
        ///     plan_status. <paramref name="verify" /> adds <c>missing</c> to a single plan's status: its done
        ///     records with no piece at the recorded pose now (<see cref="MissingJson" />).
        /// </summary>
        public static string Status(string name, bool verify = false)
        {
            StringBuilder checking = null; // the running plan's status, waiting for its missing list
            Plan checkPlan = null;
            Dictionary<string, DoneRecord> checkDone = null;
            lock (StatusLock)
            {
                if (_active != null && (name == null || name == _active.Plan.Name))
                {
                    var run = _active;
                    var sb = new StringBuilder();
                    sb.Append("{\"ok\":true,\"plan\":").Append(Json.Str(run.Plan.Name)).Append(",\"running\":true")
                        .Append(",\"step\":").Append(Json.Str(run.Step));
                    if (run.ChunkPiece != null)
                        sb.Append(",\"chunk\":{\"piece\":").Append(Json.Str(run.ChunkPiece)).Append(",\"count\":").Append(Containers.N(run.ChunkSize)).Append('}');
                    Counts(sb, run);
                    sb.Append(",\"placedThisCall\":").Append(Containers.N(run.Placed))
                        .Append(",\"foundThisCall\":").Append(Containers.N(run.Found))
                        .Append(",\"failedThisCall\":").Append(Containers.N(run.Failed));
                    FailuresJson(sb, run);
                    sb.Append(",\"elapsedMs\":").Append(run.Clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture));
                    if (!verify) return sb.Append('}').ToString();
                    // Checked after the lock is released: the check waits on the main thread, which takes it.
                    checking = sb;
                    checkPlan = run.Plan;
                    checkDone = new Dictionary<string, DoneRecord>(run.State.Done);
                }
            }
            if (checking != null) return MissingJson(checking, checkPlan, checkDone);
            if (name == null)
            {
                var sb = new StringBuilder();
                sb.Append("{\"ok\":true,\"running\":false,\"plansDir\":").Append(Json.Str(PlansDir)).Append(",\"plans\":[");
                var first = true;
                if (Directory.Exists(PlansDir))
                {
                    var files = Directory.GetFiles(PlansDir, "*.json");
                    Array.Sort(files, StringComparer.Ordinal);
                    foreach (var f in files)
                    {
                        if (f.EndsWith(".state.json", StringComparison.Ordinal)) continue;
                        var n = Path.GetFileNameWithoutExtension(f);
                        if (!NamePattern.IsMatch(n)) continue;
                        if (!first) sb.Append(',');
                        first = false;
                        sb.Append(StatusOf(n, false));
                    }
                }
                sb.Append("]}");
                return sb.ToString();
            }
            if (!NamePattern.IsMatch(name)) return Json.Error("bad plan name '" + name + "' (letters, digits, _ - .)");
            return StatusOf(name, true, verify);
        }

        private static string StatusOf(string name, bool full, bool verify = false)
        {
            var err = LoadPlan(name, null, out var plan);
            if (err != null) return full ? Json.Error(err) : "{\"plan\":" + Json.Str(name) + ",\"error\":" + Json.Str(err) + "}";
            var run = new Run { Plan = plan, State = LoadState(plan) };
            var sb = new StringBuilder();
            sb.Append(full ? "{\"ok\":true,\"plan\":" : "{\"plan\":").Append(Json.Str(name)).Append(",\"running\":false");
            Counts(sb, run);
            sb.Append(",\"stopped\":").Append(Json.Str(run.State.Stopped))
                .Append(",\"updated\":").Append(Json.Str(run.State.Updated));
            if (full)
            {
                FailuresJson(sb, run);
                sb.Append(",\"stateFile\":").Append(Json.Str(StatePath(name)));
            }
            else sb.Append(",\"failed\":").Append(Containers.N(run.State.Failures.Count));
            if (verify) return MissingJson(sb, plan, run.State.Done);
            sb.Append('}');
            return sb.ToString();
        }

        /// <summary>
        ///     Close <paramref name="sb" /> with <c>missing:[{id, piece, pos}]</c>: the done records with no
        ///     piece of their prefab within <see cref="DoneDistance" /> and <see cref="DoneYawDegrees" /> of the
        ///     recorded pose (the placed piece's own transform when it was recorded), and <c>unchecked</c>: the
        ///     records that cannot be checked now: a pose outside the active area or in an area whose objects
        ///     are not all instantiated yet, or a prefab that resolves nowhere. Hoe ops (a TerrainOp leaves no
        ///     piece) are in neither. Waits on the main thread: never call it from it.
        /// </summary>
        private static string MissingJson(StringBuilder sb, Plan plan, Dictionary<string, DoneRecord> done)
        {
            var missing = new List<KeyValuePair<PlanPiece, DoneRecord>>();
            var uncheckedCount = 0;
            if (!MainThreadDispatcher.RunBlocking(() =>
                {
                    var scene = ZNetScene.instance;
                    if (scene == null || Player.m_localPlayer == null) return "not in game";
                    var state = new State();
                    foreach (var kv in done) state.Done[kv.Key] = kv.Value;
                    var index = IndexFor(plan, state);
                    var near = new List<Piece>();
                    var buildPieces = BuildTablePieces();
                    foreach (var pc in plan.Pieces)
                    {
                        if (!done.TryGetValue(pc.Id, out var rec)) continue;
                        // Terrain ops have no ZNetView, so ZNetScene may not index them: look in the build tables too.
                        var prefab = scene.GetPrefab(pc.Prefab);
                        if (prefab == null) buildPieces.TryGetValue(pc.Prefab, out prefab);
                        if (prefab != null && prefab.GetComponent<TerrainOp>() != null) continue;
                        // ZNetScene.CreateDestroyObjects instantiates only the active area's sectors, a few
                        // objects per frame (CreateObjectsSorted); ZNetScene.IsAreaReady: the zone is loaded and
                        // every known object of it and its neighbour zones has an instance.
                        if (prefab == null || scene.OutsideActiveArea(rec.Pos) || !scene.IsAreaReady(rec.Pos))
                        {
                            uncheckedCount++;
                            continue;
                        }
                        near.Clear();
                        index.Near(rec.Pos, DoneDistance, near);
                        var found = false;
                        foreach (var c in near)
                        {
                            if (!string.Equals(Utils.GetPrefabName(c.gameObject), pc.Prefab, StringComparison.OrdinalIgnoreCase)) continue;
                            if (Mathf.Abs(Mathf.DeltaAngle(c.transform.rotation.eulerAngles.y, rec.Yaw)) > DoneYawDegrees) continue;
                            found = true;
                            break;
                        }
                        if (!found) missing.Add(new KeyValuePair<PlanPiece, DoneRecord>(pc, rec));
                    }
                    return null;
                }, MainThreadMs, out var err, out var ex))
                return Json.Error("timed out checking the plan's pieces (game not ticking?)");
            if (ex != null) return Json.Error(ex.Message);
            if (err != null) return Json.Error(err);
            sb.Append(",\"missing\":[");
            for (var i = 0; i < missing.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":").Append(Json.Str(missing[i].Key.Id))
                    .Append(",\"piece\":").Append(Json.Str(missing[i].Key.Prefab))
                    .Append(",\"pos\":").Append(Containers.Vec(missing[i].Value.Pos)).Append('}');
            }
            sb.Append("],\"unchecked\":").Append(Containers.N(uncheckedCount)).Append('}');
            return sb.ToString();
        }

        // Every piece of every tool's build table (ObjectDB items' m_buildPieces), by name.
        private static Dictionary<string, GameObject> BuildTablePieces()
        {
            var pieces = new Dictionary<string, GameObject>(StringComparer.OrdinalIgnoreCase);
            if (ObjectDB.instance == null) return pieces;
            foreach (var item in ObjectDB.instance.m_items)
            {
                var table = item != null ? item.GetComponent<ItemDrop>()?.m_itemData?.m_shared?.m_buildPieces : null;
                if (table == null) continue;
                foreach (var go in table.m_pieces)
                    if (go != null && !pieces.ContainsKey(go.name)) pieces.Add(go.name, go);
            }
            return pieces;
        }

        // ---- JSON pieces ----

        private static int Remaining(Run run)
        {
            var n = 0;
            foreach (var pc in run.Plan.Pieces)
                if (!run.State.Done.ContainsKey(pc.Id)) n++;
            return n;
        }

        private static void Counts(StringBuilder sb, Run run)
        {
            var total = run.Plan.Pieces.Count;
            var remaining = Remaining(run);
            sb.Append(",\"total\":").Append(Containers.N(total))
                .Append(",\"done\":").Append(Containers.N(total - remaining))
                .Append(",\"remaining\":").Append(Containers.N(remaining));
        }

        private static void StuckJson(StringBuilder sb, List<Resolved> stuck, Run run)
        {
            sb.Append(",\"stuck\":[");
            for (var i = 0; i < stuck.Count; i++)
            {
                var r = stuck[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":").Append(Json.Str(r.Piece.Id)).Append(",\"piece\":").Append(Json.Str(r.Piece.Prefab))
                    .Append(",\"reason\":").Append(Json.Str(r.Blocker)).Append(ResultState.RowJson(PieceState(run, r.Piece.Id, r.Blocker)));
                if (r.BlockerDetail != null) sb.Append(",\"detail\":").Append(Json.Str(r.BlockerDetail));
                if (!float.IsNaN(r.Support))
                    sb.Append(",\"support\":").Append(Containers.N(r.Support)).Append(",\"minSupport\":").Append(Containers.N(r.MinSupport));
                if (r.Blocker == "no_support" || r.Blocker == "failed") sb.Append(",\"position\":").Append(Containers.Vec(r.Pos));
                sb.Append('}');
            }
            sb.Append(']');
        }

        private static void FailuresJson(StringBuilder sb, Run run)
        {
            sb.Append(",\"failures\":[");
            var first = true;
            foreach (var pc in run.Plan.Pieces)
            {
                if (!run.State.Failures.TryGetValue(pc.Id, out var f) || run.State.Done.ContainsKey(pc.Id)) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"id\":").Append(Json.Str(pc.Id)).Append(",\"piece\":").Append(Json.Str(pc.Prefab))
                    .Append(",\"reason\":").Append(Json.Str(f.Reason)).Append(ResultState.RowJson(ResultState.BuildPlan, f.Reason))
                    .Append(",\"attempts\":").Append(Containers.N(f.Attempts));
                if (f.Detail != null) sb.Append(",\"detail\":").Append(Json.Str(f.Detail));
                sb.Append('}');
            }
            sb.Append(']');
        }

        // C8 states over the plan's pieces (ResultState.PlanPiece): done records, failures, the current pass's stuck
        // pieces, every other piece pending.
        private static void StatesJson(StringBuilder sb, Run run, List<Resolved> stuck)
        {
            var blockers = new Dictionary<string, string>(StringComparer.Ordinal);
            if (stuck != null)
                foreach (var r in stuck) blockers[r.Piece.Id] = r.Blocker;
            var states = new ResultState.Counts();
            foreach (var pc in run.Plan.Pieces)
                states.Add(PieceState(run, pc.Id, blockers.TryGetValue(pc.Id, out var b) ? b : null).State);
            sb.Append(states.Json());
        }

        private static ResultState.RowState PieceState(Run run, string id, string stuckBlocker)
        {
            return ResultState.PlanPiece(run.State.Done.ContainsKey(id),
                run.State.Failures.TryGetValue(id, out var f) ? f.Reason : null, stuckBlocker);
        }

        private static void SetStep(Run run, string step, string piece, int count)
        {
            lock (StatusLock)
            {
                run.Step = step;
                run.ChunkPiece = piece;
                run.ChunkSize = count;
            }
        }

        private static Dictionary<string, object> Parse(string body)
        {
            try { return MiniJson.Parse(body) as Dictionary<string, object>; }
            catch (Exception) { return null; }
        }

        private static string ErrorOf(Dictionary<string, object> parsed, string body)
        {
            return parsed != null && parsed.TryGetValue("error", out var e) && e is string s ? s : body;
        }

        // ---- plan file ----

        private static string PlanPath(string name) => Path.Combine(PlansDir, name + ".json");
        private static string StatePath(string name) => Path.Combine(PlansDir, name + ".state.json");

        /// <summary>Read plans/&lt;name&gt;.json, or write the inline plan there first. Error or null.</summary>
        internal static string LoadPlan(string name, Dictionary<string, object> inline, out Plan plan)
        {
            plan = null;
            string text;
            if (inline != null)
            {
                var iname = inline.TryGetValue("name", out var no) ? no as string : null;
                if (string.IsNullOrEmpty(iname)) return "an inline plan needs a 'name'";
                if (name != null && name != iname) return "'name' (" + name + ") differs from the inline plan's name (" + iname + ")";
                name = iname;
                if (!NamePattern.IsMatch(name)) return "bad plan name '" + name + "' (letters, digits, _ - ., at most 64)";
                text = Serialize(inline);
                try
                {
                    Directory.CreateDirectory(PlansDir);
                    File.WriteAllText(PlanPath(name), text);
                }
                catch (Exception ex) { return "could not write " + PlanPath(name) + ": " + ex.Message; }
            }
            else
            {
                if (string.IsNullOrEmpty(name)) return "give 'name' (a plan in " + PlansDir + ") or an inline 'plan'";
                if (!NamePattern.IsMatch(name)) return "bad plan name '" + name + "' (letters, digits, _ - ., at most 64)";
                var path = PlanPath(name);
                if (!File.Exists(path)) return "no plan file " + path;
                try { text = File.ReadAllText(path); }
                catch (Exception ex) { return "could not read " + path + ": " + ex.Message; }
            }

            Dictionary<string, object> root;
            try { root = MiniJson.Parse(text) as Dictionary<string, object>; }
            catch (Exception ex) { return "plan " + name + " is not valid JSON: " + ex.Message; }
            if (root == null) return "plan " + name + " must be a JSON object";
            var err = ParsePlan(root, out plan);
            if (err != null) return "plan " + name + ": " + err;
            plan.Name = name;
            plan.Hash = Hash(text);
            return null;
        }

        private static string ParsePlan(Dictionary<string, object> root, out Plan plan)
        {
            plan = new Plan();
            if (root.TryGetValue("origin", out var oo) && oo != null)
            {
                if (!(oo is Dictionary<string, object> od) || !TryNum(od, "x", out var ox) || !TryNum(od, "y", out var oy) || !TryNum(od, "z", out var oz))
                    return "'origin' needs numeric x, y, z";
                plan.Origin = new Vector3((float)ox, (float)oy, (float)oz);
            }
            if (!(root.TryGetValue("pieces", out var po) && po is List<object> pl) || pl.Count == 0) return "'pieces' must be a non-empty array";
            for (var i = 0; i < pl.Count; i++)
            {
                var where = "pieces[" + i + "]";
                if (!(pl[i] is Dictionary<string, object> d)) return where + " must be an object";
                var pc = new PlanPiece { Index = i };
                pc.Id = d.TryGetValue("id", out var io) && io != null ? io as string ?? (io is double idd ? idd.ToString(CultureInfo.InvariantCulture) : null) : "#" + i;
                if (string.IsNullOrEmpty(pc.Id)) return where + ": 'id' must be a string";
                if (plan.ById.ContainsKey(pc.Id)) return where + ": duplicate id '" + pc.Id + "'";
                where = "piece " + pc.Id;
                pc.Prefab = d.TryGetValue("piece", out var pno) ? pno as string : null;
                if (string.IsNullOrEmpty(pc.Prefab)) return where + ": 'piece' (prefab name) is required";
                var hasX = TryNum(d, "x", out var x);
                var hasZ = TryNum(d, "z", out var z);
                pc.HasXZ = hasX && hasZ;
                if (pc.HasXZ)
                {
                    pc.X = (float)x + plan.Origin.x;
                    pc.Z = (float)z + plan.Origin.z;
                }
                if (TryNum(d, "y", out var y)) pc.Y = (float)y + plan.Origin.y;
                if (TryNum(d, "yaw", out var yaw)) pc.Yaw = (float)((yaw % 360 + 360) % 360);
                if (TryNum(d, "rotation", out var rot)) pc.Rotation = (float)rot;
                if (TryNum(d, "face", out var face)) pc.Face = (float)face;
                pc.NoSnap = d.TryGetValue("noSnap", out var nso) && nso is bool nsb && nsb;
                if (TryNum(d, "anchorSnap", out var a))
                {
                    if (a < 0 || a != Math.Floor(a) || a > 1000) return where + ": 'anchorSnap' must be a snap point index (integer >= 0)";
                    pc.AnchorSnap = (int)a;
                }
                var hasTs = d.TryGetValue("targetSnap", out var tso) && tso != null;
                var hasRef = d.TryGetValue("targetSnapRef", out var tro) && tro != null;
                if (hasTs && hasRef) return where + ": give targetSnap or targetSnapRef, not both";
                if (hasTs)
                {
                    if (!(tso is Dictionary<string, object> ts) || !TryNum(ts, "x", out var tx) || !TryNum(ts, "y", out var ty) ||
                        !TryNum(ts, "z", out var tz) || !TryIndex(ts, out pc.TargetIndex))
                        return where + ": 'targetSnap' needs numeric x, y, z and an integer index";
                    pc.TargetSnapPos = new Vector3((float)tx, (float)ty, (float)tz) + plan.Origin;
                }
                if (hasRef)
                {
                    if (!(tro is Dictionary<string, object> tr) || !(tr.TryGetValue("id", out var rid) && rid is string rids && rids.Length > 0) ||
                        !TryIndex(tr, out pc.TargetIndex))
                        return where + ": 'targetSnapRef' needs a string id and an integer index";
                    if (rids == pc.Id) return where + ": targetSnapRef points at itself";
                    pc.TargetRef = rids;
                }
                if ((hasTs || hasRef) && pc.AnchorSnap < 0) return where + ": targetSnap/targetSnapRef needs 'anchorSnap'";
                if (!hasTs && !hasRef && !pc.HasXZ) return where + ": needs numeric 'x' and 'z' (or targetSnap / targetSnapRef)";
                if (!float.IsNaN(pc.Face) && float.IsNaN(pc.Y) && !hasTs && !hasRef) return where + ": 'face' needs 'y'";
                plan.Pieces.Add(pc);
                plan.ById[pc.Id] = pc;
            }
            foreach (var pc in plan.Pieces)
                if (pc.TargetRef != null && !plan.ById.ContainsKey(pc.TargetRef))
                    return "piece " + pc.Id + ": targetSnapRef id '" + pc.TargetRef + "' is not in the plan";
            foreach (var pc in plan.Pieces) PieceHash(pc, plan, new HashSet<string>(StringComparer.Ordinal));
            return null;
        }

        // FNV-1a of what fixes where a piece goes: prefab, resolved x/y/z (origin applied), expected
        // yaw, face, noSnap, anchorSnap, targetSnap, and for a targetSnapRef the snap index and its
        // target's hash (the target moving moves this piece). No ids, so a record survives
        // renumbering. Memoized in pc.Hash.
        private static string PieceHash(PlanPiece pc, Plan plan, HashSet<string> visiting)
        {
            if (pc.Hash != null) return pc.Hash;
            var sb = new StringBuilder();
            sb.Append(pc.Prefab.ToLowerInvariant()).Append('|');
            if (pc.HasXZ) sb.Append(R(pc.X)).Append(',').Append(R(pc.Z));
            sb.Append('|').Append(R(pc.Y)).Append('|').Append(R(pc.ExpectedYaw)).Append('|').Append(R(pc.Face))
                .Append('|').Append(pc.NoSnap ? '1' : '0').Append('|').Append(pc.AnchorSnap).Append('|');
            if (pc.TargetSnapPos.HasValue)
            {
                var t = pc.TargetSnapPos.Value;
                sb.Append(R(t.x)).Append(',').Append(R(t.y)).Append(',').Append(R(t.z)).Append('#').Append(pc.TargetIndex);
            }
            sb.Append('|');
            if (pc.TargetRef != null)
            {
                // The target by its hash, not its id: renumbering the plan does not move this piece.
                sb.Append('#').Append(pc.TargetIndex).Append('@');
                if (visiting.Add(pc.Id)) sb.Append(PieceHash(plan.ById[pc.TargetRef], plan, visiting));
            }
            return pc.Hash = Hash(sb.ToString());
        }

        private static string R(float v)
        {
            return v.ToString("R", CultureInfo.InvariantCulture);
        }

        private static bool TryNum(Dictionary<string, object> d, string key, out double v)
        {
            v = 0;
            if (!(d.TryGetValue(key, out var o) && o is double dv) || double.IsNaN(dv) || double.IsInfinity(dv)) return false;
            v = dv;
            return true;
        }

        private static bool TryIndex(Dictionary<string, object> d, out int index)
        {
            index = -1;
            if (!TryNum(d, "index", out var v) || v < 0 || v != Math.Floor(v) || v > 1000) return false;
            index = (int)v;
            return true;
        }

        // FNV-1a 64 of a text (the plan file, a piece definition).
        private static string Hash(string text)
        {
            var h = 14695981039346656037UL;
            foreach (var c in text)
            {
                h ^= c;
                h *= 1099511628211UL;
            }
            return h.ToString("x16", CultureInfo.InvariantCulture);
        }

        private static string Serialize(object o)
        {
            var sb = new StringBuilder();
            Write(sb, o, 0);
            sb.Append('\n');
            return sb.ToString();
        }

        private static void Write(StringBuilder sb, object o, int depth)
        {
            switch (o)
            {
                case null: sb.Append("null"); break;
                case string s: sb.Append(Json.Str(s)); break;
                case bool b: sb.Append(b ? "true" : "false"); break;
                case double d: sb.Append(d.ToString("R", CultureInfo.InvariantCulture)); break;
                case List<object> l:
                    sb.Append('[');
                    for (var i = 0; i < l.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        if (depth == 1) sb.Append("\n    ");
                        Write(sb, l[i], depth + 1);
                    }
                    if (depth == 1 && l.Count > 0) sb.Append("\n  ");
                    sb.Append(']');
                    break;
                case Dictionary<string, object> m:
                    sb.Append('{');
                    var first = true;
                    foreach (var kv in m)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        if (depth == 0) sb.Append("\n  ");
                        sb.Append(Json.Str(kv.Key)).Append(':');
                        Write(sb, kv.Value, depth + 1);
                    }
                    if (depth == 0) sb.Append('\n');
                    sb.Append('}');
                    break;
                default: sb.Append(Json.Str(o.ToString())); break;
            }
        }

        // ---- state file ----

        internal static State LoadState(Plan plan)
        {
            var state = new State();
            var path = StatePath(plan.Name);
            if (!File.Exists(path)) return state;
            try
            {
                if (!(MiniJson.Parse(File.ReadAllText(path)) is Dictionary<string, object> root)) return state;
                // An edited plan keeps the done records of pieces whose definition is unchanged (same
                // per-piece hash); hoe ops leave nothing to find again, so they must not re-run.
                var samePlan = root.TryGetValue("planHash", out var ho) && ho as string == plan.Hash;
                if (samePlan)
                {
                    state.Stopped = root.TryGetValue("stopped", out var so) ? so as string : null;
                    state.Updated = root.TryGetValue("updated", out var uo) ? uo as string : null;
                }
                // An edited plan may also renumber pieces (default ids are positions), so records
                // are matched to pieces by hash, one to one: first a record to the piece with its own
                // id, then the rest, in file order, to the remaining pieces with that hash, in plan
                // order (identical pieces, e.g. two raises at one spot, keep their count).
                var unbound = new Dictionary<string, Queue<DoneRecord>>(StringComparer.Ordinal);
                if (root.TryGetValue("done", out var dob) && dob is Dictionary<string, object> done)
                    foreach (var kv in done)
                    {
                        if (!(kv.Value is Dictionary<string, object> d)) continue;
                        if (!TryNum(d, "x", out var x) || !TryNum(d, "y", out var y) || !TryNum(d, "z", out var z)) continue;
                        TryNum(d, "yaw", out var yaw);
                        var rec = new DoneRecord
                            { Pos = new Vector3((float)x, (float)y, (float)z), Yaw = (float)yaw, How = d.TryGetValue("how", out var h) ? h as string : null };
                        plan.ById.TryGetValue(kv.Key, out var pc);
                        if (samePlan)
                        {
                            if (pc != null) state.Done[kv.Key] = rec;
                            continue;
                        }
                        if (!(d.TryGetValue("hash", out var pho) && pho is string hash)) continue;
                        if (pc != null && pc.Hash == hash) state.Done[kv.Key] = rec;
                        else
                        {
                            if (!unbound.TryGetValue(hash, out var q)) unbound[hash] = q = new Queue<DoneRecord>();
                            q.Enqueue(rec);
                        }
                    }
                if (unbound.Count > 0)
                    foreach (var pc in plan.Pieces)
                        if (!state.Done.ContainsKey(pc.Id) && unbound.TryGetValue(pc.Hash, out var q) && q.Count > 0)
                            state.Done[pc.Id] = q.Dequeue();
                if (samePlan && root.TryGetValue("failures", out var fob) && fob is Dictionary<string, object> fails)
                    foreach (var kv in fails)
                    {
                        if (!plan.ById.ContainsKey(kv.Key) || !(kv.Value is Dictionary<string, object> d)) continue;
                        TryNum(d, "attempts", out var at);
                        state.Failures[kv.Key] = new Failure
                        {
                            Reason = d.TryGetValue("reason", out var r) ? r as string : null,
                            Detail = d.TryGetValue("detail", out var dt) ? dt as string : null, Attempts = (int)at
                        };
                    }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[ValheimMCP] ignoring unreadable plan state {path}: {ex.Message}");
            }
            return state;
        }

        // Written to a .tmp and moved over the old file, so a quit mid-write keeps the previous state.
        private static void SaveState(Run run, string stopped)
        {
            var state = run.State;
            if (stopped != null) state.Stopped = stopped;
            state.Updated = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            var sb = new StringBuilder();
            sb.Append("{\n  \"name\":").Append(Json.Str(run.Plan.Name))
                .Append(",\n  \"planHash\":").Append(Json.Str(run.Plan.Hash))
                .Append(",\n  \"updated\":").Append(Json.Str(state.Updated))
                .Append(",\n  \"stopped\":").Append(Json.Str(state.Stopped))
                .Append(",\n  \"done\":{");
            var first = true;
            foreach (var pc in run.Plan.Pieces)
            {
                if (!state.Done.TryGetValue(pc.Id, out var d)) continue;
                sb.Append(first ? "\n    " : ",\n    ");
                first = false;
                sb.Append(Json.Str(pc.Id)).Append(":{\"x\":").Append(F(d.Pos.x)).Append(",\"y\":").Append(F(d.Pos.y))
                    .Append(",\"z\":").Append(F(d.Pos.z)).Append(",\"yaw\":").Append(F(d.Yaw))
                    .Append(",\"how\":").Append(Json.Str(d.How)).Append(",\"hash\":").Append(Json.Str(pc.Hash)).Append('}');
            }
            sb.Append(first ? "}" : "\n  }").Append(",\n  \"failures\":{");
            first = true;
            foreach (var pc in run.Plan.Pieces)
            {
                if (!state.Failures.TryGetValue(pc.Id, out var f)) continue;
                sb.Append(first ? "\n    " : ",\n    ");
                first = false;
                sb.Append(Json.Str(pc.Id)).Append(":{\"reason\":").Append(Json.Str(f.Reason))
                    .Append(",\"detail\":").Append(Json.Str(f.Detail))
                    .Append(",\"attempts\":").Append(Containers.N(f.Attempts)).Append('}');
            }
            sb.Append(first ? "}" : "\n  }").Append("\n}\n");
            var path = StatePath(run.Plan.Name);
            try
            {
                Directory.CreateDirectory(PlansDir);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, sb.ToString());
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogError($"[ValheimMCP] could not write plan state {path}: {ex.Message}");
            }
        }

        private static string F(float v)
        {
            return float.IsNaN(v) || float.IsInfinity(v) ? "null" : v.ToString("0.#####", CultureInfo.InvariantCulture);
        }
    }
}

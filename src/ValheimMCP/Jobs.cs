using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using BepInEx;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     <c>run_job</c> / <c>job_status</c>: run a job file (docs/job-schema.md) phase by phase with the
    ///     existing tools' code: <see cref="TerrainLevel.LevelArea" />, <see cref="Blueprint.BuildPlan" />,
    ///     <see cref="Signs.SetOne" /> and <see cref="Actions.PieceAction" />. Loading, order, hashes, resume,
    ///     remove-piece matching and the terrain overlap rule are <see cref="JobPlan" /> (Unity-free). Runs on
    ///     the HTTP thread that called run_job; the state file is rewritten after every step and item, so a
    ///     stop for any reason leaves it consistent and the next call continues from it. It never walks:
    ///     a sign or piece out of reach stops with its pose.
    /// </summary>
    internal static class Jobs
    {
        public const int MaxTimeoutMs = 600000;
        private const int MinStepBudgetMs = 1000; // the tools' own minimum timeout
        private const int MainThreadMs = 5000;
        private const float CandidateRadius = 1f;  // pieces read around a remove pose (matching is 0.1 m)

        private static readonly object Lock = new object();
        private static Active _active; // under Lock
        private static volatile bool _cancel;

        public static string JobsDir => Path.Combine(Paths.ConfigPath, "ValheimMCP", "jobs");

        private sealed class Active
        {
            public string Name;
            public JobPlan.Step Step;
            public int Ran;
            public readonly Stopwatch Clock = Stopwatch.StartNew();
        }

        // One step's outcome.
        private sealed class Outcome
        {
            public bool Done;
            public string Stopped, Detail;
            public string Result;          // the tool's JSON for the item or step that stopped it
            public JobPlan.Pose? Pose;     // set_signs / remove_pieces: where the item is
            public int? Item;
        }

        /// <summary>cancel_actions: stop a running job before its next step or item (the step's tool stops itself).</summary>
        public static void Cancel()
        {
            lock (Lock)
                if (_active != null) _cancel = true;
        }

        // ---- run_job ----

        public static string RunJob(string name, bool confirm, int maxSteps, bool dryRun, int timeoutMs)
        {
            var clock = Stopwatch.StartNew();
            var err = Load(name, out var job, out var state);
            if (err != null) return Json.Error(err);

            var overlaps = JobPlan.TerrainOverlaps(job, state);
            if (overlaps.Count > 0 && !JobPlan.OverlapsAllowed(job))
            {
                var sb = new StringBuilder();
                sb.Append("{\"ok\":false,\"error\":\"terrain_overlap\",\"detail\":")
                    .Append(Json.Str("level_area steps overlap with opposite modes (3 m spill included) and the job has no " +
                                     "terrain simulation ('simulated'); add a 'simulated' block to the job"))
                    .Append(",\"job\":").Append(Json.Str(job.Name)).Append(",\"overlaps\":");
                OverlapsJson(sb, overlaps);
                return sb.Append('}').ToString();
            }

            if (dryRun) return DryRun(job, state, confirm, overlaps, clock);

            lock (Lock)
            {
                if (_active != null) return Json.Error("a job is already running: " + _active.Name);
                _active = new Active { Name = job.Name };
                _cancel = false;
            }
            try
            {
                return Execute(job, state, confirm, maxSteps, timeoutMs, clock);
            }
            finally
            {
                lock (Lock)
                {
                    _active = null;
                    _cancel = false;
                }
            }
        }

        private static string Execute(JobPlan.Job job, JobPlan.State state, bool confirm, int maxSteps, int timeoutMs, Stopwatch clock)
        {
            var ran = new StringBuilder();
            var ranCount = 0;
            var confirmed = false;
            string stopped;
            JobPlan.Step at = null;
            Outcome last = null;

            var first = JobPlan.NextPending(job, state);
            if (confirm && first != null && first.Kind == JobPlan.OwnerKind)
            {
                var ss = JobPlan.For(state, first);
                ss.Done = true;
                ss.Stopped = "confirmed";
                ss.Detail = "confirmed " + Now();
                confirmed = true;
                Save(job, state, null);
            }

            while (true)
            {
                at = JobPlan.NextPending(job, state);
                if (at == null) { stopped = "completed"; break; }
                if (at.Kind == JobPlan.OwnerKind)
                {
                    stopped = "waiting_owner";
                    var ss = JobPlan.For(state, at);
                    ss.Stopped = stopped;
                    ss.Detail = null;
                    break;
                }
                if (maxSteps > 0 && ranCount >= maxSteps) { stopped = "max_steps"; break; }
                if (_cancel) { stopped = "cancelled"; break; }
                var left = timeoutMs - clock.ElapsedMilliseconds;
                if (left < MinStepBudgetMs) { stopped = "timeout"; break; }

                lock (Lock)
                {
                    _active.Step = at;
                    _active.Ran = ranCount;
                }
                last = RunStep(job, state, at, (int)left);
                ranCount++;
                var st = JobPlan.For(state, at);
                st.Done = last.Done;
                st.Stopped = last.Done ? "completed" : last.Stopped;
                st.Detail = last.Detail;
                Save(job, state, null);
                if (ran.Length > 0) ran.Append(',');
                ran.Append("{\"id\":").Append(Json.Str(at.Id)).Append(",\"kind\":").Append(Json.Str(at.Kind))
                    .Append(",\"stopped\":").Append(Json.Str(st.Stopped))
                    .Append(ResultState.RowJson(ResultState.RunJob, StepReason(st))).Append('}');
                if (!last.Done) { stopped = last.Stopped; break; }
                last = null;
            }
            Save(job, state, stopped);

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"job\":").Append(Json.Str(job.Name))
                .Append(",\"dryRun\":false,\"stopped\":").Append(Json.Str(stopped))
                .Append(ResultState.StopJson(ResultState.RunJob, stopped));
            if (last?.Detail != null) sb.Append(",\"detail\":").Append(Json.Str(last.Detail));
            if (confirm) sb.Append(",\"confirmed\":").Append(confirmed ? "true" : "false");
            if (at != null && stopped != "completed")
            {
                sb.Append(",\"step\":");
                StepJson(sb, at, state);
                if (at.Kind == JobPlan.OwnerKind && stopped == "waiting_owner")
                    sb.Append(",\"message\":").Append(Json.Str(at.Message));
            }
            if (last?.Item != null) sb.Append(",\"item\":").Append(Containers.N(last.Item.Value));
            if (last?.Pose != null) sb.Append(",\"pose\":").Append(PoseJson(last.Pose.Value));
            if (last?.Result != null) sb.Append(",\"result\":").Append(last.Result);
            sb.Append(",\"ran\":[").Append(ran).Append(']')
                .Append(StatesJson(job, state))
                .Append(",\"done\":").Append(Containers.N(JobPlan.DoneCount(job, state)))
                .Append(",\"total\":").Append(Containers.N(job.Steps.Count))
                .Append(",\"stateFile\":").Append(Json.Str(StatePath(job.Name)))
                .Append(",\"elapsedMs\":").Append(clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture)).Append('}');
            return sb.ToString();
        }

        private static Outcome RunStep(JobPlan.Job job, JobPlan.State state, JobPlan.Step step, int leftMs)
        {
            switch (step.Kind)
            {
                case "level_area":
                {
                    var perr = McpServer.ParseLevelArea(step.Args, out var req);
                    if (perr != null) return new Outcome { Stopped = "error", Detail = perr };
                    req.TimeoutMs = Math.Min(req.TimeoutMs, leftMs);
                    return FromTool(TerrainLevel.LevelArea(req));
                }
                case "build_plan":
                    return FromTool(Blueprint.BuildPlan(step.Plan, null, false, 0, true, Blueprint.DefaultFetchRadius,
                        Blueprint.DefaultSnapTolerance, Math.Min(leftMs, Blueprint.MaxTimeoutMs)));
                case "set_signs":
                    return RunSigns(job, state, step);
                case "remove_pieces":
                    return RunRemoves(job, state, step, leftMs);
                default:
                    return new Outcome { Stopped = "error", Detail = "unknown step kind " + step.Kind };
            }
        }

        // A level_area / build_plan result: done only on stopped:"completed"; otherwise its own stop reason.
        private static Outcome FromTool(string body)
        {
            var parsed = MiniJson.Parse(body) as Dictionary<string, object>;
            if (parsed == null) return new Outcome { Stopped = "error", Detail = body };
            if (parsed.TryGetValue("ok", out var ok) && ok is bool b && !b)
            {
                var e = parsed.TryGetValue("error", out var eo) ? eo as string : null;
                var busy = e != null && (e.StartsWith("a plan is already running") || e.StartsWith("level_area is already running") || e == "busy");
                return new Outcome { Stopped = busy ? "busy" : "error", Detail = e, Result = body };
            }
            var stopped = parsed.TryGetValue("stopped", out var so) ? so as string : null;
            var detail = parsed.TryGetValue("detail", out var dto) ? dto as string : null;
            return stopped == "completed"
                ? new Outcome { Done = true, Detail = detail }
                : new Outcome { Stopped = stopped ?? "error", Detail = detail, Result = body };
        }

        private static Outcome RunSigns(JobPlan.Job job, JobPlan.State state, JobPlan.Step step)
        {
            var ss = JobPlan.For(state, step);
            for (var i = 0; i < step.Signs.Count; i++)
            {
                if (ss.Items[i]) continue;
                if (_cancel) return new Outcome { Stopped = "cancelled", Item = i };
                var it = step.Signs[i];
                var pose = new JobPlan.Pose { X = it.X, Y = it.Y, Z = it.Z, Source = "job" };
                var edit = new Signs.Edit { Pos = new Vector3((float)it.X, (float)it.Y, (float)it.Z), Text = it.Text };
                if (!MainThreadDispatcher.RunBlocking(() => Signs.SetOne(edit), MainThreadMs, out var body, out var ex))
                    return new Outcome { Stopped = "not_in_game", Detail = "the game did not tick (paused or quit)", Item = i, Pose = pose };
                if (ex != null) return new Outcome { Stopped = "error", Detail = ex.Message, Item = i, Pose = pose };
                var r = ItemError(body, out var detail);
                if (r != null) return new Outcome { Stopped = r, Detail = detail, Result = body, Item = i, Pose = pose };
                ss.Items[i] = true;
                Save(job, state, null);
            }
            return new Outcome { Done = true };
        }

        private static Outcome RunRemoves(JobPlan.Job job, JobPlan.State state, JobPlan.Step step, int leftMs)
        {
            var ss = JobPlan.For(state, step);
            var clock = Stopwatch.StartNew();
            for (var i = 0; i < step.Removes.Count; i++)
            {
                if (ss.Items[i]) continue;
                if (_cancel) return new Outcome { Stopped = "cancelled", Item = i };
                if (clock.ElapsedMilliseconds > leftMs) return new Outcome { Stopped = "timeout", Item = i };
                var it = step.Removes[i];
                var pose = JobPlan.RemovePose(it, ReadOrNull(Path.Combine(Blueprint.PlansDir, it.Plan + ".state.json")));
                var ids = new List<string>();
                if (!MainThreadDispatcher.RunBlocking(() => Candidates(pose, ids), MainThreadMs, out var cands, out var ex))
                    return new Outcome { Stopped = "not_in_game", Detail = "the game did not tick (paused or quit)", Item = i, Pose = pose };
                if (ex != null) return new Outcome { Stopped = "error", Detail = ex.Message, Item = i, Pose = pose };
                if (cands == null) return new Outcome { Stopped = "not_in_game", Item = i, Pose = pose };
                var action = JobPlan.DecideRemove(it, ss.Items[i], pose, cands, out var index);
                if (action == JobPlan.RemoveAction.NotFound)
                    return new Outcome
                    {
                        Stopped = "not_found", Item = i, Pose = pose,
                        Detail = "no loaded " + it.Prefab + " within " + JobPlan.MatchDistance + " m and " + JobPlan.MatchYawDegrees +
                                 " degree of the pose (" + it.Plan + "/" + it.Id + "), and the job state does not mark it removed"
                    };
                var body = Actions.PieceAction(ids[index], null, false);
                var r = ItemError(body, out var detail);
                if (r != null) return new Outcome { Stopped = r, Detail = detail, Result = body, Item = i, Pose = pose };
                ss.Items[i] = true;
                Save(job, state, null);
            }
            return new Outcome { Done = true };
        }

        // Main thread: the loaded pieces around a pose, as JobPlan candidates; ids[i] is candidate i's id.
        private static List<JobPlan.Candidate> Candidates(JobPlan.Pose pose, List<string> ids)
        {
            if (Player.m_localPlayer == null) return null;
            var found = new List<Piece>();
            Piece.GetAllPiecesInRadius(new Vector3((float)pose.X, (float)pose.Y, (float)pose.Z), CandidateRadius, found);
            var list = new List<JobPlan.Candidate>();
            ids.Clear();
            foreach (var pc in found)
            {
                if (pc == null) continue;
                var view = pc.GetComponent<ZNetView>();
                if (view == null || !view.IsValid()) continue;
                var p = pc.transform.position;
                list.Add(new JobPlan.Candidate
                {
                    Prefab = Utils.GetPrefabName(pc.gameObject), X = p.x, Y = p.y, Z = p.z, Yaw = pc.transform.rotation.eulerAngles.y
                });
                ids.Add(Containers.Id(view.GetZDO()));
            }
            return list;
        }

        // A set_sign / remove_piece result: null when ok, else its error code (and detail).
        private static string ItemError(string body, out string detail)
        {
            detail = null;
            var parsed = MiniJson.Parse(body) as Dictionary<string, object>;
            if (parsed == null) return "error";
            if (parsed.TryGetValue("ok", out var ok) && ok is bool b && b) return null;
            detail = parsed.TryGetValue("detail", out var d) ? d as string : null;
            var e = parsed.TryGetValue("error", out var eo) ? eo as string : null;
            return string.IsNullOrEmpty(e) ? "error" : e;
        }

        private static string DryRun(JobPlan.Job job, JobPlan.State state, bool confirm, List<JobPlan.Overlap> overlaps, Stopwatch clock)
        {
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"job\":").Append(Json.Str(job.Name)).Append(",\"dryRun\":true,\"stopped\":\"dry_run\"")
                .Append(ResultState.StopJson(ResultState.RunJob, "dry_run"));
            var first = JobPlan.NextPending(job, state);
            if (first != null && first.Kind == JobPlan.OwnerKind)
                sb.Append(",\"waitingOwner\":").Append(Json.Str(first.Message))
                    .Append(",\"confirmWouldMarkDone\":").Append(Json.Str(first.Id));
            sb.Append(",\"wouldRun\":[");
            var any = false;
            foreach (var s in job.Steps)
            {
                if (JobPlan.IsDone(state, s)) continue;
                if (any) sb.Append(',');
                any = true;
                StepJson(sb, s, state);
                if (s.Kind == "remove_pieces")
                {
                    // Where each pending item would be looked for (plan state done[id], else the job's pose).
                    var ss = state.Steps.TryGetValue(s.Id, out var x) ? x : null;
                    sb.Length--;
                    sb.Append(",\"poses\":[");
                    for (var i = 0; i < s.Removes.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        var it = s.Removes[i];
                        var pose = JobPlan.RemovePose(it, ReadOrNull(Path.Combine(Blueprint.PlansDir, it.Plan + ".state.json")));
                        sb.Append("{\"plan\":").Append(Json.Str(it.Plan)).Append(",\"id\":").Append(Json.Str(it.Id))
                            .Append(",\"prefab\":").Append(Json.Str(it.Prefab))
                            .Append(",\"done\":").Append(ss?.Items != null && ss.Items[i] ? "true" : "false")
                            .Append(",\"pose\":").Append(PoseJson(pose)).Append('}');
                    }
                    sb.Append("]}");
                }
            }
            sb.Append("],\"overlaps\":");
            OverlapsJson(sb, overlaps);
            sb.Append(StatesJson(job, state));
            sb.Append(",\"done\":").Append(Containers.N(JobPlan.DoneCount(job, state)))
                .Append(",\"total\":").Append(Containers.N(job.Steps.Count))
                .Append(",\"stateFile\":").Append(Json.Str(StatePath(job.Name)))
                .Append(",\"elapsedMs\":").Append(clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture)).Append('}');
            return sb.ToString();
        }

        // ---- job_status ----

        public static string Status(string name)
        {
            string live = null;
            lock (Lock)
                if (_active != null && (name == null || name == _active.Name))
                {
                    name = _active.Name;
                    live = "\"running\":true,\"current\":" + (_active.Step != null
                        ? "{\"id\":" + Json.Str(_active.Step.Id) + ",\"kind\":" + Json.Str(_active.Step.Kind) + ",\"phase\":" +
                          Containers.N(_active.Step.Phase) + "}"
                        : "null") + ",\"ranThisCall\":" + Containers.N(_active.Ran) + ",\"elapsedMs\":" +
                           _active.Clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture);
                }

            if (name == null)
            {
                var sb = new StringBuilder();
                sb.Append("{\"ok\":true,\"running\":false,\"jobsDir\":").Append(Json.Str(JobsDir)).Append(",\"jobs\":[");
                var any = false;
                if (Directory.Exists(JobsDir))
                {
                    var files = Directory.GetFiles(JobsDir, "*.json");
                    Array.Sort(files, StringComparer.Ordinal);
                    foreach (var f in files)
                    {
                        var n = Path.GetFileNameWithoutExtension(f);
                        if (n.EndsWith(".state", StringComparison.Ordinal) || !JobPlan.NamePattern.IsMatch(n)) continue;
                        if (any) sb.Append(',');
                        any = true;
                        var err = Load(n, out var job, out var state);
                        sb.Append("{\"name\":").Append(Json.Str(n));
                        if (err != null) sb.Append(",\"error\":").Append(Json.Str(err)).Append('}');
                        else
                            sb.Append(",\"done\":").Append(Containers.N(JobPlan.DoneCount(job, state)))
                                .Append(",\"total\":").Append(Containers.N(job.Steps.Count))
                                .Append(",\"stopped\":").Append(Json.Str(state.Stopped)).Append('}');
                    }
                }
                return sb.Append("]}").ToString();
            }

            var lerr = Load(name, out var j, out var st);
            if (lerr != null) return Json.Error(lerr);
            var o = new StringBuilder();
            o.Append("{\"ok\":true,\"job\":").Append(Json.Str(j.Name)).Append(',').Append(live ?? "\"running\":false")
                .Append(",\"blueprint\":").Append(Json.Str(j.Blueprint))
                .Append(",\"site\":{\"x\":").Append(D(j.SiteX)).Append(",\"y\":").Append(D(j.SiteY)).Append(",\"z\":").Append(D(j.SiteZ))
                .Append(",\"yaw\":").Append(D(j.SiteYaw)).Append('}')
                .Append(",\"jobHash\":").Append(Json.Str(j.Hash))
                .Append(",\"stopped\":").Append(Json.Str(st.Stopped))
                .Append(",\"updated\":").Append(Json.Str(st.Updated));
            if (j.Simulated != null)
                o.Append(",\"simulated\":{\"calls\":").Append(Containers.N(j.Simulated.Calls))
                    .Append(",\"reversals\":").Append(Containers.N(j.Simulated.Reversals))
                    .Append(",\"errors\":").Append(Containers.N(j.Simulated.Errors))
                    .Append(",\"pickaxe\":").Append(j.Simulated.Pickaxe ? "true" : "false")
                    .Append(",\"vertices\":").Append(Containers.N(j.Simulated.Vertices)).Append('}');
            var next = JobPlan.NextPending(j, st);
            o.Append(",\"next\":").Append(next != null ? Json.Str(next.Id) : "null");
            if (next != null && next.Kind == JobPlan.OwnerKind) o.Append(",\"message\":").Append(Json.Str(next.Message));
            o.Append(",\"overlaps\":");
            var overlaps = JobPlan.TerrainOverlaps(j, st);
            OverlapsJson(o, overlaps);
            o.Append(",\"overlapsAllowed\":").Append(overlaps.Count == 0 || JobPlan.OverlapsAllowed(j) ? "true" : "false");
            o.Append(",\"steps\":[");
            for (var i = 0; i < j.Steps.Count; i++)
            {
                if (i > 0) o.Append(',');
                StepJson(o, j.Steps[i], st);
            }
            o.Append("],\"done\":").Append(Containers.N(JobPlan.DoneCount(j, st)))
                .Append(",\"total\":").Append(Containers.N(j.Steps.Count))
                .Append(",\"stateFile\":").Append(Json.Str(StatePath(j.Name))).Append('}');
            return o.ToString();
        }

        // ---- files and JSON ----

        private static string JobPath(string name) => Path.Combine(JobsDir, name + ".json");
        private static string StatePath(string name) => Path.Combine(JobsDir, name + ".state.json");

        private static string Load(string name, out JobPlan.Job job, out JobPlan.State state)
        {
            job = null;
            state = null;
            if (string.IsNullOrEmpty(name)) return "give 'name' (a job in " + JobsDir + ")";
            if (!JobPlan.NamePattern.IsMatch(name)) return "bad job name '" + name + "' (letters, digits, _ - ., at most 64)";
            var path = JobPath(name);
            if (!File.Exists(path)) return "no job file " + path;
            string text;
            try { text = File.ReadAllText(path); }
            catch (Exception ex) { return "could not read " + path + ": " + ex.Message; }
            var err = JobPlan.Load(name, text, p => ReadOrNull(Path.Combine(Blueprint.PlansDir, p + ".json")), out job);
            if (err != null) return err;
            state = JobPlan.LoadState(job, ReadOrNull(StatePath(name)), out var warn);
            if (warn != null) Plugin.Log?.LogWarning("[ValheimMCP] job " + name + ": " + warn);
            return null;
        }

        private static string ReadOrNull(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path) : null; }
            catch (Exception) { return null; }
        }

        // Written to a .tmp and moved over the old file, so a quit mid-write keeps the previous state.
        private static void Save(JobPlan.Job job, JobPlan.State state, string stopped)
        {
            if (stopped != null) state.Stopped = stopped;
            state.Updated = Now();
            var path = StatePath(job.Name);
            try
            {
                Directory.CreateDirectory(JobsDir);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JobPlan.StateText(job, state));
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogError($"[ValheimMCP] could not write job state {path}: {ex.Message}");
            }
        }

        private static string Now() => DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

        private static void StepJson(StringBuilder sb, JobPlan.Step s, JobPlan.State state)
        {
            state.Steps.TryGetValue(s.Id, out var ss);
            sb.Append("{\"id\":").Append(Json.Str(s.Id)).Append(",\"kind\":").Append(Json.Str(s.Kind))
                .Append(",\"phase\":").Append(Containers.N(s.Phase))
                .Append(",\"title\":").Append(Json.Str(s.PhaseTitle))
                .Append(",\"done\":").Append(ss != null && ss.Done ? "true" : "false")
                .Append(",\"stopped\":").Append(Json.Str(ss?.Stopped))
                .Append(ResultState.RowJson(ResultState.RunJob, StepReason(ss)));
            if (ss?.Detail != null) sb.Append(",\"detail\":").Append(Json.Str(ss.Detail));
            switch (s.Kind)
            {
                case "build_plan": sb.Append(",\"plan\":").Append(Json.Str(s.Plan)); break;
                case "level_area":
                    sb.Append(",\"mode\":").Append(Json.Str(s.Mode)).Append(",\"y\":").Append(D(s.Y))
                        .Append(",\"area\":{\"x1\":").Append(D(s.X1)).Append(",\"z1\":").Append(D(s.Z1))
                        .Append(",\"x2\":").Append(D(s.X2)).Append(",\"z2\":").Append(D(s.Z2)).Append('}');
                    break;
            }
            if (s.ItemCount > 0)
            {
                var done = 0;
                if (ss?.Items != null)
                    foreach (var b in ss.Items)
                        if (b) done++;
                sb.Append(",\"items\":").Append(Containers.N(s.ItemCount)).Append(",\"itemsDone\":").Append(Containers.N(done));
            }
            sb.Append('}');
        }

        // A step row's C8 reason: done steps are done, never-run steps not attempted, the rest their stop.
        private static string StepReason(JobPlan.StepState ss)
        {
            return ss != null && ss.Done ? "completed" : ss?.Stopped ?? "not_attempted";
        }

        private static string StatesJson(JobPlan.Job job, JobPlan.State state)
        {
            var states = new ResultState.Counts();
            foreach (var s in job.Steps)
                states.Add(ResultState.Row(ResultState.RunJob, StepReason(state.Steps.TryGetValue(s.Id, out var ss) ? ss : null)).State);
            return states.Json();
        }

        private static void OverlapsJson(StringBuilder sb, List<JobPlan.Overlap> overlaps)
        {
            sb.Append('[');
            for (var i = 0; i < overlaps.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var o = overlaps[i];
                sb.Append("{\"a\":").Append(Json.Str(o.A.Id)).Append(",\"aMode\":").Append(Json.Str(o.A.Mode))
                    .Append(",\"b\":").Append(Json.Str(o.B.Id)).Append(",\"bMode\":").Append(Json.Str(o.B.Mode)).Append('}');
            }
            sb.Append(']');
        }

        private static string PoseJson(JobPlan.Pose p)
        {
            return "{\"x\":" + D(p.X) + ",\"y\":" + D(p.Y) + ",\"z\":" + D(p.Z) + ",\"yaw\":" + D(p.Yaw) +
                   ",\"source\":" + Json.Str(p.Source) + "}";
        }

        private static string D(double v)
        {
            return double.IsNaN(v) || double.IsInfinity(v) ? "null" : v.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }
}

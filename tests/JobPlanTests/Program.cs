using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ValheimMCP.Tests
{
    internal static class Program
    {
        private const string JobName = "sample-pen_0001";
        private static int _failed;
        private static string _dir;

        private static void Check(bool ok, string what)
        {
            Console.WriteLine((ok ? "  ok   " : "  FAIL ") + what);
            if (!ok) _failed++;
        }

        private static string Plan(string name)
        {
            var p = Path.Combine(_dir, "plans", name + ".json");
            return File.Exists(p) ? File.ReadAllText(p) : null;
        }

        private static JobPlan.Job Load(string text, Func<string, string> plans = null)
        {
            var err = JobPlan.Load(JobName, text, plans ?? Plan, out var job);
            if (err != null) throw new Exception(err);
            return job;
        }

        // A run_job pass with every step succeeding, up to (not into) the first owner step or `stopAt`.
        private static void RunUntilOwnerOr(JobPlan.Job job, JobPlan.State state, string stopAt)
        {
            for (var s = JobPlan.NextPending(job, state); s != null && s.Kind != JobPlan.OwnerKind && s.Id != stopAt;
                 s = JobPlan.NextPending(job, state))
            {
                var ss = JobPlan.For(state, s);
                ss.Done = true;
                ss.Stopped = "completed";
            }
        }

        private static JobPlan.State Reload(JobPlan.Job job, JobPlan.State state, JobPlan.Job into = null)
        {
            var text = JobPlan.StateText(job, state);
            return JobPlan.LoadState(into ?? job, text, out _);
        }

        private static void Main()
        {
            // CONFIG_DIR=<game>/BepInEx/config/ValheimMCP runs against the installed job instead of the fixture copy.
            _dir = Environment.GetEnvironmentVariable("CONFIG_DIR") ?? Path.Combine(AppContext.BaseDirectory, "fixtures");
            var path = Path.Combine(_dir, "jobs", JobName + ".json");
            var text = File.ReadAllText(path);
            Console.WriteLine("job: " + path);

            // 1. Loads, with its simulation block.
            var job = Load(text);
            Check(job.Steps.Count == 14, "loads 14 steps (10 tool steps + 4 owner_before), got " + job.Steps.Count);
            Check(job.Simulated != null && job.Simulated.Reversals == 0 && job.Simulated.Vertices == 165,
                "reads simulated {reversals 0, vertices 165}");

            // 2. Order: phases ascending, owner_before first, then the phase's steps in array order.
            var expected = new[]
            {
                "p0-lower-1", "p0-build", "p0-raise-1", "owner:1", "p1-build", "p2-build", "owner:3", "p3-build",
                "p4-build", "owner:5", "p5-build", "p5-signs", "owner:6", "p6-remove"
            };
            Check(job.Steps.Select(s => s.Id).SequenceEqual(expected), "step order: " + string.Join(", ", job.Steps.Select(s => s.Id)));
            {
                // Phases written out of order still run by n.
                var root = (Dictionary<string, object>)MiniJson.Parse(text);
                var phases = (List<object>)root["phases"];
                phases.Reverse();
                var shuffled = Load(JobPlan.Canon(root));
                Check(shuffled.Steps.Select(s => s.Id).SequenceEqual(expected), "phases in reverse file order run in ascending n");
            }
            Check(job.ById["owner:5"].Message.StartsWith("Light the fire"), "owner step carries the phase's owner_before");
            Check(job.ById["p6-remove"].Removes.Count == 8 && job.ById["p5-signs"].Signs.Count == 2, "8 remove items, 2 signs");

            // 3. Terrain overlap: p0-lower-1 (lowerOnly) and p0-raise-1 (raiseOnly) overlap; allowed because the job is simulated.
            var fresh = JobPlan.LoadState(job, null, out _);
            var ov = JobPlan.TerrainOverlaps(job, fresh);
            Check(ov.Count == 1 && ov[0].A.Id == "p0-lower-1" && ov[0].B.Id == "p0-raise-1", "the opposite-mode overlap is found");
            Check(JobPlan.OverlapsAllowed(job), "accepted: the job carries simulated");
            {
                var root = (Dictionary<string, object>)MiniJson.Parse(text);
                root.Remove("simulated");
                Check(!JobPlan.OverlapsAllowed(Load(JobPlan.Canon(root))), "refused without a simulated block");
                root = (Dictionary<string, object>)MiniJson.Parse(text);
                ((Dictionary<string, object>)root["simulated"])["reversals"] = 3.0;
                Check(JobPlan.OverlapsAllowed(Load(JobPlan.Canon(root))), "accepted with simulated.reversals 3 (reversals are info)");
                // Far apart (> 6 m between the rectangles): no overlap.
                root = (Dictionary<string, object>)MiniJson.Parse(text);
                var raise = (Dictionary<string, object>)((Dictionary<string, object>)((List<object>)((Dictionary<string, object>)((List<object>)root["phases"])[0])["steps"])[2])["args"];
                raise["x1"] = 688.0;
                raise["x2"] = 695.0;
                var far = Load(JobPlan.Canon(root));
                Check(JobPlan.TerrainOverlaps(far, JobPlan.LoadState(far, null, out _)).Count == 0, "rectangles 7 m apart do not overlap");
            }

            // 4. Resume after a simulated stop.
            {
                var state = JobPlan.LoadState(job, null, out _);
                RunUntilOwnerOr(job, state, "p0-raise-1");
                var raise = JobPlan.For(state, job.ById["p0-raise-1"]);
                raise.Stopped = "timeout";
                state = Reload(job, state);
                Check(JobPlan.NextPending(job, state)?.Id == "p0-raise-1", "after a timeout in p0-raise-1 the next call starts there");
                Check(JobPlan.IsDone(state, job.ById["p0-build"]) && state.Steps["p0-raise-1"].Stopped == "timeout",
                    "done steps stay done, the stopped step keeps its reason");
                RunUntilOwnerOr(job, state, null);
                state = Reload(job, state);
                var next = JobPlan.NextPending(job, state);
                Check(next?.Id == "owner:1", "then it waits at phase 1's owner_before");
                JobPlan.For(state, next).Done = true; // confirm:true
                state = Reload(job, state);
                Check(JobPlan.NextPending(job, state)?.Id == "p1-build", "after confirm it continues with p1-build");

                // Item flags survive: one sign written, then a stop.
                RunUntilOwnerOr(job, state, null); // to owner:3
                JobPlan.For(state, job.ById["owner:3"]).Done = true;
                RunUntilOwnerOr(job, state, null); // to owner:5
                JobPlan.For(state, job.ById["owner:5"]).Done = true;
                RunUntilOwnerOr(job, state, "p5-signs");
                var signs = JobPlan.For(state, job.ById["p5-signs"]);
                signs.Items[0] = true;
                signs.Stopped = "too_far";
                state = Reload(job, state);
                Check(state.Steps["p5-signs"].Items.SequenceEqual(new[] { true, false }), "per-item done flags survive a reload");
            }

            // 5. Re-export keeps the done steps whose hash matches.
            {
                var state = JobPlan.LoadState(job, null, out _);
                RunUntilOwnerOr(job, state, null); // p0 all done
                JobPlan.For(state, job.ById["owner:1"]).Done = true;
                RunUntilOwnerOr(job, state, null); // p1, p2 done
                var saved = JobPlan.StateText(job, state);

                // Same content written again with other formatting and a new 'created': job hash changes, steps match.
                var root = (Dictionary<string, object>)MiniJson.Parse(text);
                root["created"] = "2026-11-10T08:00:00Z";
                var re = Load(JobPlan.Canon(root));
                Check(re.Hash != job.Hash, "re-exported job text has another jobHash");
                var rs = JobPlan.LoadState(re, saved, out _);
                Check(JobPlan.NextPending(re, rs)?.Id == "owner:3" && JobPlan.DoneCount(re, rs) == 6,
                    "unchanged steps keep their done records (6 done, next owner:3)");
                Check(rs.Stopped == null, "a changed job drops the job-level 'stopped'");

                // One step changed (raise area moved) and one plan file changed: those two reset, the rest stay.
                var raise = (Dictionary<string, object>)((Dictionary<string, object>)((List<object>)((Dictionary<string, object>)((List<object>)root["phases"])[0])["steps"])[2])["args"];
                raise["x2"] = 684.0;
                string Plans2(string n)
                {
                    var t = Plan(n);
                    return n == JobName + "_p2" ? t.Replace("\"noSnap\": true", "\"noSnap\": false") : t;
                }
                var re2 = Load(JobPlan.Canon(root), Plans2);
                var rs2 = JobPlan.LoadState(re2, saved, out _);
                Check(!JobPlan.IsDone(rs2, re2.ById["p0-raise-1"]) && JobPlan.IsDone(rs2, re2.ById["p0-lower-1"]),
                    "a changed level_area step resets, its unchanged neighbour stays done");
                Check(!JobPlan.IsDone(rs2, re2.ById["p2-build"]) && JobPlan.IsDone(rs2, re2.ById["p1-build"]),
                    "a build_plan step whose plan file changed resets; p1-build stays done");
                Check(JobPlan.NextPending(re2, rs2)?.Id == "p0-raise-1", "the next call starts at the first reset step");
            }

            // 6. remove_pieces: pose from the plan state, matching, not_found.
            {
                var rm = job.ById["p6-remove"];
                var item = rm.Removes[0]; // p5 wood_wall_half_1 at 678.5, 81.638, -1367
                var jobPose = JobPlan.RemovePose(item, null);
                Check(jobPose.Source == "job" && jobPose.X == 678.5 && jobPose.Y == 81.638, "no plan state: the item's pivot pose");
                var planState = "{\"name\":\"" + JobName + "_p5\",\"planHash\":\"x\",\"done\":{\"wood_wall_half_1\":" +
                                "{\"x\":678.53,\"y\":81.65,\"z\":-1367.02,\"yaw\":0.4,\"how\":\"placed\",\"hash\":\"h\"}}}";
                var pose = JobPlan.RemovePose(item, planState);
                Check(pose.Source == "plan_state" && pose.X == 678.53 && pose.Y == 81.65 && pose.Yaw == 0.4,
                    "plan state done[id]: where build_plan placed it");
                Check(JobPlan.RemovePose(rm.Removes[2], planState).Source == "job", "another id without a record: pivot pose");

                var none = new List<JobPlan.Candidate>();
                var a = JobPlan.DecideRemove(item, false, pose, none, out _);
                Check(a == JobPlan.RemoveAction.NotFound, "missing piece, no done record: not_found");
                Check(JobPlan.DecideRemove(item, true, pose, none, out _) == JobPlan.RemoveAction.Skip,
                    "missing piece marked removed in the job state: skipped");
                var cands = new List<JobPlan.Candidate>
                {
                    new JobPlan.Candidate { Prefab = "wood_wall_half", X = 678.53, Y = 81.85, Z = -1367.02, Yaw = 0.4 },   // 0.2 m off
                    new JobPlan.Candidate { Prefab = "wood_wall", X = 678.53, Y = 81.65, Z = -1367.02, Yaw = 0.4 },        // other prefab
                    new JobPlan.Candidate { Prefab = "wood_wall_half", X = 678.53, Y = 81.65, Z = -1367.02, Yaw = 2.0 },   // 1.6 deg off
                };
                Check(JobPlan.DecideRemove(item, false, pose, cands, out _) == JobPlan.RemoveAction.NotFound,
                    "near pieces 0.2 m off, of another prefab or 1.6 degrees off are not taken: not_found");
                cands.Add(new JobPlan.Candidate { Prefab = "Wood_Wall_Half", X = 678.57, Y = 81.66, Z = -1367.0, Yaw = 359.8 });
                Check(JobPlan.DecideRemove(item, false, pose, cands, out var idx) == JobPlan.RemoveAction.Remove && idx == 3,
                    "same prefab within 0.1 m and 1 degree (359.8 vs 0.4): removed");
            }

            // 7. Validation.
            {
                var bad = text.Replace("\"<color=#C8E89A>DROP HERE\\n<size=60%>EGG\"", "\"" + new string('x', 51) + "\"");
                Check(JobPlan.Load(JobName, bad, Plan, out _)?.Contains("limit 50") == true, "sign text over 50 characters is refused");
                Check(JobPlan.Load(JobName, text, n => n.EndsWith("_p3") ? null : Plan(n), out _)?.Contains("no plan file") == true,
                    "a missing plan file is refused");
                Check(JobPlan.Load("other", text, Plan, out _)?.Contains("differs from the file name") == true,
                    "a job whose name differs from its file is refused");
            }

            Console.WriteLine(_failed == 0 ? "all passed" : _failed + " failed");
            Environment.Exit(_failed == 0 ? 0 : 1);
        }
    }
}

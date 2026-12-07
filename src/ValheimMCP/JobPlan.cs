using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ValheimMCP
{
    /// <summary>
    ///     The Unity-free half of <c>run_job</c> / <c>job_status</c> (docs/job-schema.md): load and
    ///     validate a job file, order its steps, hash it, resume from its state file, resolve and match
    ///     the pieces a <c>remove_pieces</c> step removes, and the terrain overlap rule. Jobs.cs runs the
    ///     steps in game with the existing tools. Tests: tests/JobPlanTests.
    /// </summary>
    internal static class JobPlan
    {
        public const string Format = "valheimmcp-job/1";
        public const string OwnerKind = "owner";
        public const int SignTextLimit = 50;         // Sign.m_characterLimit of the game's signs
        public const float LevelMaxSide = 32f;       // TerrainLevel.MaxSide
        public const float TerrainSpill = 3f;        // Level ground pulls vertices within 3 m of its aim
        public const float MatchDistance = 0.1f;     // remove_pieces: same prefab within this of the pose
        public const float MatchYawDegrees = 1f;

        public static readonly Regex NamePattern = new Regex("^[A-Za-z0-9_-][A-Za-z0-9_.-]{0,63}$", RegexOptions.Compiled);

        // ---- model ----

        internal sealed class Simulated
        {
            public int Calls, Reversals, Errors, Vertices;
            public bool Pickaxe;
        }

        internal sealed class SignItem
        {
            public double X, Y, Z;
            public string Text;
        }

        internal sealed class RemoveItem
        {
            public string Plan, Id, Prefab;
            public double X, Y, Z, Yaw;
        }

        internal sealed class Step
        {
            public string Id, Kind;          // level_area | build_plan | set_signs | remove_pieces | owner
            public int Phase;
            public string PhaseTitle;
            public string Hash;
            public Dictionary<string, object> Args; // level_area: the tool's arguments
            public double X1, Z1, X2, Z2, Y;        // level_area rectangle (X1 <= X2, Z1 <= Z2)
            public string Mode;
            public string Plan;                     // build_plan
            public string Message;                  // owner (the phase's owner_before)
            public List<SignItem> Signs;
            public List<RemoveItem> Removes;
            public int ItemCount => Signs != null ? Signs.Count : Removes != null ? Removes.Count : 0;
        }

        internal sealed class Job
        {
            public string Name, Blueprint, Hash;
            public double SiteX, SiteY, SiteZ, SiteYaw;
            public Simulated Simulated;              // null when the file has none
            public readonly List<Step> Steps = new List<Step>(); // run order
            public readonly Dictionary<string, Step> ById = new Dictionary<string, Step>(StringComparer.Ordinal);
        }

        internal sealed class StepState
        {
            public string Hash;
            public bool Done;
            public string Stopped, Detail;
            public bool[] Items;                     // set_signs / remove_pieces: one done flag per item
        }

        internal sealed class State
        {
            public string JobHash, Updated, Stopped;
            public readonly Dictionary<string, StepState> Steps = new Dictionary<string, StepState>(StringComparer.Ordinal);
        }

        // ---- loading ----

        /// <summary>
        ///     Parse and validate a job file's text. <paramref name="planText" /> returns a plan file's
        ///     text by name (null when it does not exist); a build_plan step's hash covers it. Error or null.
        /// </summary>
        public static string Load(string name, string text, Func<string, string> planText, out Job job)
        {
            job = null;
            if (!NamePattern.IsMatch(name ?? "")) return "bad job name '" + name + "' (letters, digits, _ - ., at most 64)";
            Dictionary<string, object> root;
            try { root = MiniJson.Parse(text) as Dictionary<string, object>; }
            catch (Exception ex) { return "job " + name + " is not valid JSON: " + ex.Message; }
            if (root == null) return "job " + name + " must be a JSON object";
            if (Str(root, "format") != Format) return "job " + name + ": 'format' must be \"" + Format + "\"";
            if (Str(root, "name") != name) return "job " + name + ": 'name' (" + Str(root, "name") + ") differs from the file name";

            var j = new Job { Name = name, Blueprint = Str(root, "blueprint"), Hash = Hash(text) };
            if (!(root.TryGetValue("site", out var so) && so is Dictionary<string, object> site) ||
                !Num(site, "x", out j.SiteX) || !Num(site, "z", out j.SiteZ) || !Num(site, "y", out j.SiteY))
                return "job " + name + ": 'site' needs numeric x, y, z";
            Num(site, "yaw", out j.SiteYaw);
            if (root.TryGetValue("simulated", out var simo) && simo != null)
            {
                if (!(simo is Dictionary<string, object> sim) || !Int(sim, "reversals", out var rev))
                    return "job " + name + ": 'simulated' needs an integer 'reversals'";
                Int(sim, "calls", out var calls);
                Int(sim, "errors", out var errors);
                Int(sim, "vertices", out var vertices);
                j.Simulated = new Simulated
                {
                    Calls = calls, Reversals = rev, Errors = errors, Vertices = vertices,
                    Pickaxe = sim.TryGetValue("pickaxe", out var pk) && pk is bool pb && pb
                };
            }

            if (!(root.TryGetValue("phases", out var po) && po is List<object> phases) || phases.Count == 0)
                return "job " + name + ": 'phases' must be a non-empty array";
            var ordered = new List<KeyValuePair<int, Dictionary<string, object>>>();
            var seenN = new HashSet<int>();
            for (var i = 0; i < phases.Count; i++)
            {
                if (!(phases[i] is Dictionary<string, object> ph) || !Int(ph, "n", out var n))
                    return "job " + name + ": phases[" + i + "] needs an integer 'n'";
                if (!seenN.Add(n)) return "job " + name + ": phase " + n + " appears twice";
                ordered.Add(new KeyValuePair<int, Dictionary<string, object>>(n, ph));
            }
            ordered.Sort((a, b) => a.Key.CompareTo(b.Key)); // n distinct, so the order is total

            foreach (var kv in ordered)
            {
                var n = kv.Key;
                var ph = kv.Value;
                var title = Str(ph, "title");
                if (ph.TryGetValue("owner_before", out var ob) && ob != null)
                {
                    if (!(ob is string msg) || msg.Trim().Length == 0)
                        return "job " + name + ": phase " + n + " 'owner_before' must be a non-empty string";
                    var owner = new Step
                    {
                        Id = OwnerId(n), Kind = OwnerKind, Phase = n, PhaseTitle = title, Message = msg,
                        Hash = Hash(Canon(new Dictionary<string, object> { { "owner_before", msg } }))
                    };
                    j.Steps.Add(owner);
                    j.ById[owner.Id] = owner;
                }
                if (!(ph.TryGetValue("steps", out var sto) && sto is List<object> steps))
                    return "job " + name + ": phase " + n + " needs a 'steps' array";
                for (var i = 0; i < steps.Count; i++)
                {
                    var where = "job " + name + ": phase " + n + " steps[" + i + "]";
                    if (!(steps[i] is Dictionary<string, object> so2)) return where + " must be an object";
                    var err = ParseStep(so2, n, title, planText, out var step);
                    if (err != null) return where + (step?.Id != null ? " (" + step.Id + ")" : "") + ": " + err;
                    if (j.ById.ContainsKey(step.Id)) return where + ": step id '" + step.Id + "' appears twice";
                    j.Steps.Add(step);
                    j.ById[step.Id] = step;
                }
            }
            job = j;
            return null;
        }

        /// <summary>The owner_before of phase n, run as a step before the phase's steps.</summary>
        public static string OwnerId(int n) => "owner:" + n.ToString(CultureInfo.InvariantCulture);

        private static string ParseStep(Dictionary<string, object> s, int phase, string title, Func<string, string> planText, out Step step)
        {
            step = new Step { Id = Str(s, "id"), Kind = Str(s, "kind"), Phase = phase, PhaseTitle = title };
            if (string.IsNullOrEmpty(step.Id) || step.Id.StartsWith("owner:", StringComparison.Ordinal))
                return "needs an 'id' (not starting with owner:)";
            var canon = Canon(s);
            switch (step.Kind)
            {
                case "level_area":
                {
                    if (!(s.TryGetValue("args", out var ao) && ao is Dictionary<string, object> args)) return "needs 'args'";
                    if (!Num(args, "x1", out var x1) || !Num(args, "z1", out var z1) || !Num(args, "x2", out var x2) ||
                        !Num(args, "z2", out var z2) || !Num(args, "y", out var y))
                        return "args need numeric x1, z1, x2, z2 and y";
                    step.Args = args;
                    step.X1 = Math.Min(x1, x2);
                    step.X2 = Math.Max(x1, x2);
                    step.Z1 = Math.Min(z1, z2);
                    step.Z2 = Math.Max(z1, z2);
                    step.Y = y;
                    if (step.X2 - step.X1 > LevelMaxSide || step.Z2 - step.Z1 > LevelMaxSide)
                        return "the area's sides are limited to " + LevelMaxSide + " m";
                    step.Mode = args.TryGetValue("mode", out var mo) ? mo as string : "level";
                    if (step.Mode != "level" && step.Mode != "raiseOnly" && step.Mode != "lowerOnly")
                        return "'mode' must be level, raiseOnly or lowerOnly";
                    step.Hash = Hash(canon);
                    return null;
                }
                case "build_plan":
                {
                    step.Plan = Str(s, "plan");
                    if (!NamePattern.IsMatch(step.Plan ?? "")) return "'plan' must be a plan name (letters, digits, _ - ., at most 64)";
                    var pt = planText(step.Plan);
                    if (pt == null) return "no plan file " + step.Plan + ".json";
                    // The plan's own hash too: an edited plan under the same name runs again.
                    step.Hash = Hash(canon + "\n" + Hash(pt));
                    return null;
                }
                case "set_signs":
                {
                    if (!(s.TryGetValue("signs", out var lo) && lo is List<object> list) || list.Count == 0)
                        return "'signs' must be a non-empty array";
                    step.Signs = new List<SignItem>();
                    for (var i = 0; i < list.Count; i++)
                    {
                        var it = new SignItem();
                        if (!(list[i] is Dictionary<string, object> d) || !Num(d, "x", out it.X) || !Num(d, "y", out it.Y) ||
                            !Num(d, "z", out it.Z) || !(d.TryGetValue("text", out var to) && to is string text))
                            return "signs[" + i + "] needs numeric x, y, z and a string 'text'";
                        if (text.Length > SignTextLimit)
                            return "signs[" + i + "] text has " + text.Length + " characters (limit " + SignTextLimit + ")";
                        it.Text = text;
                        step.Signs.Add(it);
                    }
                    step.Hash = Hash(canon);
                    return null;
                }
                case "remove_pieces":
                {
                    if (!(s.TryGetValue("pieces", out var lo) && lo is List<object> list) || list.Count == 0)
                        return "'pieces' must be a non-empty array";
                    step.Removes = new List<RemoveItem>();
                    for (var i = 0; i < list.Count; i++)
                    {
                        var it = new RemoveItem();
                        if (!(list[i] is Dictionary<string, object> d) || !Num(d, "x", out it.X) || !Num(d, "y", out it.Y) ||
                            !Num(d, "z", out it.Z) || !Num(d, "yaw", out it.Yaw))
                            return "pieces[" + i + "] needs numeric x, y, z and yaw";
                        it.Plan = Str(d, "plan");
                        it.Id = Str(d, "id");
                        it.Prefab = Str(d, "prefab");
                        if (!NamePattern.IsMatch(it.Plan ?? "") || string.IsNullOrEmpty(it.Id) || string.IsNullOrEmpty(it.Prefab))
                            return "pieces[" + i + "] needs 'plan' (a plan name), 'id' and 'prefab'";
                        step.Removes.Add(it);
                    }
                    step.Hash = Hash(canon);
                    return null;
                }
                default:
                    return "unknown kind '" + step.Kind + "' (level_area, build_plan, set_signs, remove_pieces)";
            }
        }

        // ---- state ----

        /// <summary>
        ///     The job's state from its state file's text (null or unreadable: a fresh state). The same job
        ///     text keeps everything; a changed job keeps the records of steps whose id and hash still match
        ///     (with their item flags), the rest reset.
        /// </summary>
        public static State LoadState(Job job, string text, out string warning)
        {
            warning = null;
            var state = new State { JobHash = job.Hash };
            if (string.IsNullOrEmpty(text)) return state;
            Dictionary<string, object> root;
            try { root = MiniJson.Parse(text) as Dictionary<string, object>; }
            catch (Exception ex)
            {
                warning = "ignoring an unreadable job state: " + ex.Message;
                return state;
            }
            if (root == null) return state;
            var same = Str(root, "jobHash") == job.Hash;
            if (same)
            {
                state.Stopped = Str(root, "stopped");
                state.Updated = Str(root, "updated");
            }
            if (!(root.TryGetValue("steps", out var so) && so is Dictionary<string, object> steps)) return state;
            foreach (var kv in steps)
            {
                if (!job.ById.TryGetValue(kv.Key, out var step) || !(kv.Value is Dictionary<string, object> d)) continue;
                if (Str(d, "hash") != step.Hash) continue;
                var ss = new StepState
                {
                    Hash = step.Hash,
                    Done = d.TryGetValue("done", out var dn) && dn is bool db && db,
                    Stopped = Str(d, "stopped"),
                    Detail = Str(d, "detail")
                };
                if (step.ItemCount > 0)
                {
                    ss.Items = new bool[step.ItemCount];
                    if (d.TryGetValue("items", out var io) && io is List<object> items && items.Count == step.ItemCount)
                        for (var i = 0; i < items.Count; i++) ss.Items[i] = items[i] is bool b && b;
                }
                state.Steps[kv.Key] = ss;
            }
            return state;
        }

        public static StepState For(State state, Step step)
        {
            if (!state.Steps.TryGetValue(step.Id, out var ss))
            {
                ss = new StepState { Hash = step.Hash };
                if (step.ItemCount > 0) ss.Items = new bool[step.ItemCount];
                state.Steps[step.Id] = ss;
            }
            return ss;
        }

        public static bool IsDone(State state, Step step) => state.Steps.TryGetValue(step.Id, out var ss) && ss.Done;

        /// <summary>The first step in run order that is not done, or null when the job is complete.</summary>
        public static Step NextPending(Job job, State state)
        {
            foreach (var s in job.Steps)
                if (!IsDone(state, s)) return s;
            return null;
        }

        public static int DoneCount(Job job, State state)
        {
            var n = 0;
            foreach (var s in job.Steps)
                if (IsDone(state, s)) n++;
            return n;
        }

        /// <summary>The state file's text (the caller writes it atomically).</summary>
        public static string StateText(Job job, State state)
        {
            var sb = new StringBuilder();
            sb.Append("{\n  \"name\":").Append(Q(job.Name))
                .Append(",\n  \"jobHash\":").Append(Q(job.Hash))
                .Append(",\n  \"updated\":").Append(Q(state.Updated))
                .Append(",\n  \"stopped\":").Append(Q(state.Stopped))
                .Append(",\n  \"steps\":{");
            var first = true;
            foreach (var s in job.Steps)
            {
                if (!state.Steps.TryGetValue(s.Id, out var ss)) continue;
                sb.Append(first ? "\n    " : ",\n    ");
                first = false;
                sb.Append(Q(s.Id)).Append(":{\"hash\":").Append(Q(s.Hash))
                    .Append(",\"done\":").Append(ss.Done ? "true" : "false")
                    .Append(",\"stopped\":").Append(Q(ss.Stopped))
                    .Append(",\"detail\":").Append(Q(ss.Detail));
                if (ss.Items != null)
                {
                    sb.Append(",\"items\":[");
                    for (var i = 0; i < ss.Items.Length; i++) sb.Append(i > 0 ? "," : "").Append(ss.Items[i] ? "true" : "false");
                    sb.Append(']');
                }
                sb.Append('}');
            }
            sb.Append(first ? "}" : "\n  }").Append("\n}\n");
            return sb.ToString();
        }

        // ---- terrain overlap rule ----

        internal sealed class Overlap
        {
            public Step A, B;
        }

        /// <summary>
        ///     Pairs of level_area steps that would work the same vertices in opposite directions: their
        ///     rectangles grown by <see cref="TerrainSpill" /> intersect and one can lower where the other can
        ///     raise (lowerOnly vs raiseOnly, level vs either, level vs level at a different y). Only pairs with a
        ///     step not done yet count.
        /// </summary>
        public static List<Overlap> TerrainOverlaps(Job job, State state)
        {
            var terrain = job.Steps.FindAll(s => s.Kind == "level_area");
            var list = new List<Overlap>();
            for (var i = 0; i < terrain.Count; i++)
            for (var k = i + 1; k < terrain.Count; k++)
            {
                var a = terrain[i];
                var b = terrain[k];
                if (IsDone(state, a) && IsDone(state, b)) continue;
                if (!Opposite(a, b)) continue;
                if (a.X1 - TerrainSpill > b.X2 + TerrainSpill || b.X1 - TerrainSpill > a.X2 + TerrainSpill) continue;
                if (a.Z1 - TerrainSpill > b.Z2 + TerrainSpill || b.Z1 - TerrainSpill > a.Z2 + TerrainSpill) continue;
                list.Add(new Overlap { A = a, B = b });
            }
            return list;
        }

        private static bool Opposite(Step a, Step b)
        {
            bool Lowers(Step s) => s.Mode != "raiseOnly";
            bool Raises(Step s) => s.Mode != "lowerOnly";
            if (a.Mode == "level" && b.Mode == "level") return a.Y != b.Y;
            return Lowers(a) && Raises(b) || Raises(a) && Lowers(b);
        }

        /// <summary>Overlapping opposite terrain steps run only when the job carries a simulation of its terrain sequence (any reversal count).</summary>
        public static bool OverlapsAllowed(Job job) => job.Simulated != null;

        // ---- remove_pieces ----

        internal struct Pose
        {
            public double X, Y, Z, Yaw;
            public string Source; // plan_state (plans/<plan>.state.json done[id]) | job (the item's pivot pose)
        }

        /// <summary>
        ///     Where to look for a remove item's piece: its plan state's <c>done[id]</c> (where build_plan
        ///     placed or found it) when present, else the item's own pivot pose.
        /// </summary>
        public static Pose RemovePose(RemoveItem it, string planStateText)
        {
            var pose = new Pose { X = it.X, Y = it.Y, Z = it.Z, Yaw = it.Yaw, Source = "job" };
            if (string.IsNullOrEmpty(planStateText)) return pose;
            try
            {
                if (MiniJson.Parse(planStateText) is Dictionary<string, object> root &&
                    root.TryGetValue("done", out var dob) && dob is Dictionary<string, object> done &&
                    done.TryGetValue(it.Id, out var ro) && ro is Dictionary<string, object> rec &&
                    Num(rec, "x", out var x) && Num(rec, "y", out var y) && Num(rec, "z", out var z))
                {
                    Num(rec, "yaw", out var yaw);
                    return new Pose { X = x, Y = y, Z = z, Yaw = yaw, Source = "plan_state" };
                }
            }
            catch (FormatException) { }
            return pose;
        }

        internal struct Candidate
        {
            public string Prefab;
            public double X, Y, Z, Yaw;
        }

        /// <summary>
        ///     The candidate that is the item's piece: same prefab (case-insensitive), within
        ///     <see cref="MatchDistance" /> of the pose in 3D and <see cref="MatchYawDegrees" /> of its yaw;
        ///     the closest such one. -1 when none: a piece further away or of another prefab is never taken.
        /// </summary>
        public static int MatchPiece(RemoveItem it, Pose pose, IList<Candidate> candidates)
        {
            var best = -1;
            var bestD = double.MaxValue;
            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (!string.Equals(c.Prefab, it.Prefab, StringComparison.OrdinalIgnoreCase)) continue;
                if (Math.Abs(DeltaAngle(c.Yaw, pose.Yaw)) > MatchYawDegrees) continue;
                var d = Math.Sqrt((c.X - pose.X) * (c.X - pose.X) + (c.Y - pose.Y) * (c.Y - pose.Y) + (c.Z - pose.Z) * (c.Z - pose.Z));
                if (d > MatchDistance || d >= bestD) continue;
                best = i;
                bestD = d;
            }
            return best;
        }

        internal enum RemoveAction { Skip, Remove, NotFound }

        /// <summary>
        ///     One remove item: Skip when the job state marks it removed, Remove the matched candidate, or
        ///     NotFound when nothing matches and the state does not mark it removed (never counted done).
        /// </summary>
        public static RemoveAction DecideRemove(RemoveItem it, bool itemDone, Pose pose, IList<Candidate> candidates, out int index)
        {
            index = -1;
            if (itemDone) return RemoveAction.Skip;
            index = MatchPiece(it, pose, candidates);
            return index >= 0 ? RemoveAction.Remove : RemoveAction.NotFound;
        }

        private static double DeltaAngle(double a, double b)
        {
            var d = (b - a) % 360.0;
            if (d > 180) d -= 360;
            if (d < -180) d += 360;
            return d;
        }

        // ---- hashing and JSON ----

        /// <summary>FNV-1a 64 of a text, as 16 hex digits (the plan files' planHash uses the same).</summary>
        public static string Hash(string text)
        {
            var h = 14695981039346656037UL;
            foreach (var c in text)
            {
                h ^= c;
                h *= 1099511628211UL;
            }
            return h.ToString("x16", CultureInfo.InvariantCulture);
        }

        /// <summary>Canonical JSON of a parsed value: compact, keys in file order, numbers round-trip ("R").</summary>
        public static string Canon(object o)
        {
            var sb = new StringBuilder();
            Write(sb, o);
            return sb.ToString();
        }

        private static void Write(StringBuilder sb, object o)
        {
            switch (o)
            {
                case null: sb.Append("null"); break;
                case string s: sb.Append(Q(s)); break;
                case bool b: sb.Append(b ? "true" : "false"); break;
                case double d: sb.Append(d.ToString("R", CultureInfo.InvariantCulture)); break;
                case List<object> l:
                    sb.Append('[');
                    for (var i = 0; i < l.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        Write(sb, l[i]);
                    }
                    sb.Append(']');
                    break;
                case Dictionary<string, object> m:
                    sb.Append('{');
                    var first = true;
                    foreach (var kv in m)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        sb.Append(Q(kv.Key)).Append(':');
                        Write(sb, kv.Value);
                    }
                    sb.Append('}');
                    break;
                default: sb.Append(Q(o.ToString())); break;
            }
        }

        /// <summary>A JSON string literal (null for null).</summary>
        public static string Q(string s)
        {
            if (s == null) return "null";
            var sb = new StringBuilder(s.Length + 2);
            sb.Append('"');
            foreach (var c in s)
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            sb.Append('"');
            return sb.ToString();
        }

        private static string Str(Dictionary<string, object> d, string key) => d.TryGetValue(key, out var v) ? v as string : null;

        private static bool Num(Dictionary<string, object> d, string key, out double v)
        {
            v = 0;
            if (!(d.TryGetValue(key, out var o) && o is double x) || double.IsNaN(x) || double.IsInfinity(x)) return false;
            v = x;
            return true;
        }

        private static bool Int(Dictionary<string, object> d, string key, out int v)
        {
            v = 0;
            if (!Num(d, key, out var x) || x != Math.Floor(x) || Math.Abs(x) > int.MaxValue) return false;
            v = (int)x;
            return true;
        }
    }
}

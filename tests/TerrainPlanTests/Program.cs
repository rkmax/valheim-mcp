using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace ValheimMCP.Tests
{
    /// <summary>
    ///     A heightmap with the game's TerrainComp math (RaiseTerrain, SmoothTerrain, ApplyToHeightmap's ±8 m
    ///     clamp) on a 1 m lattice.
    /// </summary>
    internal sealed class SimTerrain
    {
        public readonly int N;
        public readonly float[] Base, Level, Smooth;

        public SimTerrain(int n, Func<int, int, float> generated)
        {
            N = n;
            Base = new float[n * n];
            Level = new float[n * n];
            Smooth = new float[n * n];
            for (var x = 0; x < n; x++)
            for (var z = 0; z < n; z++) Base[x * n + z] = generated(x, z);
        }

        public float At(int x, int z)
        {
            if (x < 0 || z < 0 || x >= N || z >= N) return float.NaN;
            var k = x * N + z;
            var v = Base[k] + Level[k] + Smooth[k];
            return Math.Min(Math.Max(v, Base[k] - 8f), Base[k] + 8f);
        }

        public float HeightAt(float x, float z)
        {
            var i = (int)Math.Floor(x);
            var j = (int)Math.Floor(z);
            float tx = x - i, tz = z - j;
            float a = At(i, j), b = At(i + 1, j), c = At(i, j + 1), d = At(i + 1, j + 1);
            return (a * (1 - tx) + b * tx) * (1 - tz) + (c * (1 - tx) + d * tx) * tz;
        }

        private static void Nearest(float x, float z, out int i, out int j)
        {
            i = (int)Math.Floor(x + 0.5f);
            j = (int)Math.Floor(z + 0.5f);
        }

        // TerrainComp.RaiseTerrain
        public void Raise(float x, float y, float z, float radius, float delta, float power)
        {
            Nearest(x, z, out var cx, out var cz);
            var n = (int)Math.Ceiling(radius);
            for (var i = cx - n; i <= cx + n; i++)
            for (var j = cz - n; j <= cz + n; j++)
            {
                if (i < 0 || j < 0 || i >= N || j >= N) continue;
                var d = (float)Math.Sqrt((i - cx) * (i - cx) + (j - cz) * (j - cz));
                if (d > radius) continue;
                var f = 1f;
                if (power > 0f)
                {
                    f = 1f - d / radius;
                    if (power != 1f) f = (float)Math.Pow(f, power);
                }
                var h = At(i, j);
                var d6 = delta * f;
                var t = y + d6;
                if (delta < 0f && t > h) continue;
                if (delta > 0f)
                {
                    if (t < h) continue;
                    if (t > h + d6) t = h + d6;
                }
                var k = i * N + j;
                var add = t - h + Smooth[k];
                Smooth[k] = 0f;
                Level[k] = Math.Min(Math.Max(Level[k] + add, -8f), 8f);
            }
        }

        // TerrainComp.SmoothTerrain
        public void SmoothTo(float x, float y, float z, float radius, float power)
        {
            Nearest(x, z, out var cx, out var cz);
            var n = (int)Math.Ceiling(radius);
            for (var i = cx - n; i <= cx + n; i++)
            for (var j = cz - n; j <= cz + n; j++)
            {
                if (i < 0 || j < 0 || i >= N || j >= N) continue;
                var d = (float)Math.Sqrt((i - cx) * (i - cx) + (j - cz) * (j - cz));
                if (d > radius) continue;
                var f = d / radius;
                f = power != 3f ? (float)Math.Pow(f, power) : f * f * f;
                var h = At(i, j);
                var t = 1f - f;
                var k = i * N + j;
                Smooth[k] = Math.Min(Math.Max(Smooth[k] + (h + (y - h) * t - h), -1f), 1f);
            }
        }
    }

    /// <summary>The game as LevelLoop sees it: walks land within 0.2 m, swings turn within 2° of the yaw.</summary>
    internal sealed class SimWorld : ILevelWorld
    {
        public readonly SimTerrain T;
        public float Px, Pz;
        public long Clock;
        public int Walks, Placed;
        private readonly Random _rng = new Random(int.TryParse(Environment.GetEnvironmentVariable("SEED"), out var seed) ? seed : 7);
        private readonly SwingSpec _spec;

        public SimWorld(SimTerrain t, SwingSpec spec, float px, float pz)
        {
            T = t;
            _spec = spec;
            Px = px;
            Pz = pz;
        }

        public bool Cancelled => false;
        public long ElapsedMs => Clock;

        public string Measure(TerrainGrid g)
        {
            for (var i = 0; i < g.Ni; i++)
            for (var j = 0; j < g.Nj; j++)
            {
                var x = g.I0 + i;
                var z = g.J0 + j;
                var k = g.K(i, j);
                g.H[k] = T.At(x, z);
                var tk = x * T.N + z;
                g.Smooth[k] = T.Smooth[tk];
                g.Base[k] = T.Base[tk];
            }
            return null;
        }

        public bool PlayerPos(out float x, out float y, out float z)
        {
            x = Px;
            z = Pz;
            y = T.HeightAt(Px, Pz);
            return true;
        }

        public bool Bisect(float ax, float az, float bx, float bz, float y, float eps, out float qx, out float qz, out float qh)
        {
            LevelLoop.Bisect(T.HeightAt, ax, az, bx, bz, y, eps, out qx, out qz, out qh);
            return true;
        }

        public string Place(bool raise, List<LevelOp> batch, int timeoutMs, out string detail)
        {
            detail = null;
            foreach (var o in batch)
            {
                var gy = T.HeightAt(o.X, o.Z); // AltPlace: the ghost's height is the aimed terrain point's
                if (raise) T.Raise(o.X, gy, o.Z, 2f, 1f, 0.1f);
                else T.SmoothTo(o.X, gy, o.Z, 3f, 1f);
                o.Result = "placed";
                Placed++;
                Px = o.X + 2f;
                Pz = o.Z;
                Clock += 3000;
            }
            return null;
        }

        public string RaiseRefused(out string detail)
        {
            detail = null;
            return "out_of_materials";
        }

        public void Sleep(int ms)
        {
            Clock += ms;
        }

        public SwingPlan PlanSwing(SwingQuery q)
        {
            return PickaxePlanner.Choose(q, new HeightfieldProbe(q.Spec, T.HeightAt));
        }

        public string WalkTo(float x, float z, int timeoutMs)
        {
            Walks++;
            Px = x + (float)(_rng.NextDouble() * 0.4 - 0.2);
            Pz = z + (float)(_rng.NextDouble() * 0.4 - 0.2);
            Clock += 2000;
            return "arrived";
        }

        public string Swing(float yaw, out string detail)
        {
            detail = null;
            Clock += 1500;
            var actual = yaw + (float)(_rng.NextDouble() * 4 - 2);
            var probe = new HeightfieldProbe(_spec, T.HeightAt);
            if (probe.Predict(Px, Pz, T.HeightAt(Px, Pz), actual, out var hx, out var hy, out var hz))
                T.Raise(hx, hy, hz, _spec.DigRadius, _spec.DigDelta, _spec.DigPower);
            return null;
        }
    }

    internal static class Program
    {
        private static int _failed;
        private static float RimLoss;
        private const float NarrowPitFloor = 0.35f; // what a narrow pit floor finished by the pickaxe reaches (README)
        private static TerrainGrid LastGrid;

        // A pit floor's honest result: the rim lost nothing, no ground went below y - 0.3 m, and every goal vertex is within
        // 0.35 m of its target or is listed as pickaxe_no_aim with the call stopped no_progress.
        private static void PitReport(LevelOutcome o, LevelAreaRequest req)
        {
            Check(RimLoss <= 0.005f && o.ProtectedLowered == 0, "rim and walls lost 0 m, nothing below its minY");
            var low = float.MaxValue;
            foreach (var v in LastGrid.Low)
                if (!float.IsNaN(v)) low = Math.Min(low, v);
            Check(low >= req.Y - LevelLoop.FloorTolerance - 0.005f, "no ground below y - 0.3 m (lowest " + (low - req.Y).ToString("0.000") + ")");
            var reported = o.Samples.FindAll(s => !s.NoGoal && !(Math.Abs(s.H - s.Ty) <= NarrowPitFloor));
            Check(reported.TrueForAll(s => s.Blocked == "pickaxe_no_aim") && (reported.Count == 0 || o.Stopped == "no_progress"),
                "every goal within 0.35 m or reported pickaxe_no_aim (" + reported.Count + " reported)");
        }

        // ONLY=3b,5 runs just those cases.
        private static bool Skip(string id)
        {
            var only = Environment.GetEnvironmentVariable("ONLY");
            return !string.IsNullOrEmpty(only) && Array.IndexOf(only.Split(','), id) < 0;
        }

        private static void Check(bool ok, string what)
        {
            Console.WriteLine((ok ? "  ok   " : "  FAIL ") + what);
            if (!ok) _failed++;
        }

        private static TerrainGrid Grid(LevelAreaRequest req)
        {
            // TerrainLevel.BuildGrid on a 1 m lattice with origin 0: the cells covering the rectangle plus 4 m.
            var g = new TerrainGrid { Scale = 1f };
            var ai0 = (int)Math.Floor(req.X1 + 1e-4f);
            var ai1 = (int)Math.Ceiling(req.X2 - 1e-4f);
            var aj0 = (int)Math.Floor(req.Z1 + 1e-4f);
            var aj1 = (int)Math.Ceiling(req.Z2 - 1e-4f);
            const int m = 4;
            g.I0 = ai0 - m;
            g.J0 = aj0 - m;
            g.Ni = ai1 - ai0 + 1 + 2 * m;
            g.Nj = aj1 - aj0 + 1 + 2 * m;
            g.InnerI0 = m;
            g.InnerI1 = m + ai1 - ai0;
            g.InnerJ0 = m;
            g.InnerJ1 = m + aj1 - aj0;
            g.Alloc();
            return g;
        }

        private static LevelOutcome Level(string name, SimTerrain t, LevelAreaRequest req, bool raiseCarried, float px, float pz,
            out SimWorld world)
        {
            var spec = new SwingSpec(); // PickaxeIron's serialized values (prefab PickaxeIron, digg_v3)
            var tools = new LevelTools { LevelCarried = true, RaiseCarried = raiseCarried, Pick = req.Pickaxe ? spec : null };
            world = new SimWorld(t, spec, px, pz);
            LevelLoop loop;
            var g = Grid(req);
            loop = new LevelLoop(req, g, tools, world);
            if (Environment.GetEnvironmentVariable("TRACE") == name.Split(' ')[0] + name.Split(' ')[1]) loop.Log = m =>
            {
                Console.WriteLine(m);
                if (m.StartsWith("  swing")) Console.WriteLine("     h(20,20) " + (t.At(20, 20) - req.Y).ToString("0.00") + " h(21,21) " + (t.At(21, 21) - req.Y).ToString("0.00") + " h(21,22) " + (t.At(21, 22) - req.Y).ToString("0.00"));
            };
            var o = loop.Run();
            LastGrid = g;
            if (!req.DryRun)
            {
                var lowest = float.MaxValue;
                foreach (var v in g.Low)
                    if (!float.IsNaN(v)) lowest = Math.Min(lowest, v);
                var startLow = float.MaxValue;
                foreach (var v in g.H0)
                    if (!float.IsNaN(v)) startLow = Math.Min(startLow, v);
                Check(lowest >= Math.Min(startLow, req.Y - LevelLoop.DigStopAbove) - 0.02f, "no ground went more than 0.5 m below y");
            }
            float maxAbs = 0f, rimLoss = 0f;
            var within = 0;
            foreach (var s in o.Samples)
            {
                maxAbs = Math.Max(maxAbs, Math.Abs(s.H - req.Y));
                if (Math.Abs(s.H - req.Y) <= s.Tol) within++;
            }
            for (var k = 0; k < g.H.Length; k++)
                if (g.MinY != null && !float.IsNaN(g.MinY[k]) && !float.IsNaN(g.H[k]))
                    rimLoss = Math.Max(rimLoss, g.Explicit[k] ? g.MinY[k] - g.H[k] : g.H0[k] - g.H[k]);
            RimLoss = rimLoss;
            var blocked = new Dictionary<string, int>();
            foreach (var s in o.Samples)
                if (s.Blocked != null) blocked[s.Blocked] = blocked.TryGetValue(s.Blocked, out var c) ? c + 1 : 1;
            Console.WriteLine(name + ": stopped " + o.Stopped + (o.Detail != null ? " (" + o.Detail + ")" : "") + ", within " + within + "/" +
                              o.Samples.Count + ", maxAbsDev " + maxAbs.ToString("0.000") + ", ops level " + o.LevelOps + " raise " +
                              o.RaiseOps + " pickaxe " + o.DigOps + " swings " + o.Swings + " misses " + o.Misses + " passes " + o.Passes +
                              ", walks " + world.Walks + ", reversals " + o.Reversals + " (trim " + o.TrimReversals + "), sim time " +
                              (world.Clock / 1000) + " s" + (o.PitFloor ? ", pit floor" : "") + ", protected " + o.ProtectedCount +
                              " (max loss " + rimLoss.ToString("0.000") + " m)" + (blocked.Count > 0 ? ", blocked " + string.Join(",", blocked) : ""));
            var listed = 0;
            foreach (var s in o.Samples)
                if (!(Math.Abs(s.H - s.Ty) <= s.Tol) && listed++ < 8)
                    Console.WriteLine("    off: " + s.X + "," + s.Z + " dev " + (s.H - s.Ty).ToString("0.000") + " started " +
                                      (s.H0 - req.Y).ToString("0.000") + " " + (s.Blocked ?? (s.Target ? "open" : "ignored")));
            return o;
        }

        private static bool AllWithin(LevelOutcome o, LevelAreaRequest req)
        {
            foreach (var s in o.Samples)
                if (!(Math.Abs(s.H - req.Y) <= s.Tol)) return false;
            return true;
        }

        private static void Main()
        {
            const float y = 30f;

            // 1. The hoe alone cannot cut a 2 m mound: before this change it ended as cut_limit.
            if (!Skip("1"))
            {
                var t = new SimTerrain(48, (x, z) => x >= 10 && x <= 14 && z >= 10 && z <= 14 ? y + 2f : y);
                var req = new LevelAreaRequest { X1 = 10, Z1 = 10, X2 = 14, Z2 = 14, Y = y, Mode = "lowerOnly", Pickaxe = false };
                var o = Level("mound 4x4 +2 m, hoe only", t, req, true, 6, 12, out _);
                Check(!AllWithin(o, req) && o.DigOps == 0 && o.Swings == 0, "pickaxe:false never swings and cannot finish the cut");
            }
            // 2. Same mound, with the pickaxe.
            if (!Skip("2"))
            {
                var t = new SimTerrain(48, (x, z) => x >= 10 && x <= 14 && z >= 10 && z <= 14 ? y + 2f : y);
                var req = new LevelAreaRequest { X1 = 10, Z1 = 10, X2 = 14, Z2 = 14, Y = y, Mode = "lowerOnly" };
                var o = Level("mound 4x4 +2 m, pickaxe", t, req, true, 6, 12, out _);
                Check(o.Stopped == "completed" && AllWithin(o, req), "every vertex within tolerance");
                Check(o.DigOps > 0 && o.LevelOps > 0, "pickaxe and hoe ops counted");
                Check(o.Reversals == 0, "no reversals apart from the trim");
            }
            // 3. A pit: the area and 4 m around it are 2 m above y, so there is no ground at y to level toward.
            if (!Skip("3"))
            {
                var t = new SimTerrain(48, (x, z) => y + 2f);
                var req = new LevelAreaRequest { X1 = 20, Z1 = 20, X2 = 24, Z2 = 24, Y = y, Mode = "lowerOnly" };
                var o = Level("pit 4x4 -2 m, no ground at y within 4 m", t, req, false, 22, 18, out _);
                PitReport(o, req);
                Check(o.DigOps > 0, "the pickaxe dug the seed and the cut");
                Check(o.Reversals == 0, "no reversals apart from the trim");
            }
            // 3b. A 3x4 m pit 6 m deep inside flat ground: the walls and rim (outside the area, above y) stay vertical
            // and untouched; the floor is the pickaxe's, to +-0.3 m.
            if (!Skip("3b"))
            {
                var t = new SimTerrain(48, (x, z) => y + 6f);
                var req = new LevelAreaRequest { X1 = 20, Z1 = 20, X2 = 23, Z2 = 24, Y = y, Mode = "lowerOnly", MaxSwings = 1000 };
                var o = Level("pit 3x4 m, 6 m deep, protected rim", t, req, false, 21.5f, 22, out _);
                for (var zz = 24; zz >= 20; zz--)
                {
                    var row = "    z " + zz + ":";
                    for (var xx = 20; xx <= 23; xx++) row += " " + (t.At(xx, zz) - y).ToString("0.00").PadLeft(6);
                    Console.WriteLine(row);
                }
                Check(o.PitFloor, "taken as a pit floor");
                // The tool aims at +-0.3 m (floorTolerance); a pit floor two dig centres wide reaches +-0.35 m (README).
                PitReport(o, req);
                Check(RimLoss == 0f && o.ProtectedLowered == 0, "rim and walls lost 0 m");
                Check(o.LevelOps == 0 && o.RaiseOps == 0, "no hoe op next to the rim");
                Check(o.Reversals == 0, "no reversals apart from the trim");
            }
            // 3c. The same pit with a piece's ground vertex next to the rim (x 20, z 22) at minY = its height - 3: it ends
            // within [minY, minY + 0.3], the rim loses nothing.
            if (!Skip("3c"))
            {
                var t = new SimTerrain(48, (x, z) => y + 6f);
                var req = new LevelAreaRequest { X1 = 20, Z1 = 20, X2 = 23, Z2 = 24, Y = y, Mode = "lowerOnly", MaxSwings = 1000 };
                req.Protect.Add(new[] { 20f, 22f, y + 3f });
                var o = Level("pit 3x4 m, 6 m, piece ground at minY next to the rim", t, req, false, 21.5f, 22, out _);
                var piece = o.Samples.Find(s => s.X == 20 && s.Z == 22);
                Console.WriteLine("    piece vertex ends at minY + " + (piece.H - (y + 3f)).ToString("0.000"));
                Check(piece.H >= y + 3f - 0.005f && piece.H <= y + 3.3f, "piece vertex within [minY, minY + 0.3]");
                // (20,21), (20,23) and the corners (20,20), (20,24) are reached only from (21,21..23), and any dig there
                // takes the piece vertex to at most hit - 0.12: they cannot reach the floor and end reported (README).
                PitReport(o, req);
                Check(o.Reversals == 0, "no reversals apart from the trim");
            }
            // 3d. A goal mask: only the 3x3 centre of the 2 m mound has the target; the other vertices have none.
            if (!Skip("3d"))
            {
                var t = new SimTerrain(48, (x, z) => x >= 10 && x <= 14 && z >= 10 && z <= 14 ? y + 2f : y);
                var req = new LevelAreaRequest { X1 = 10, Z1 = 10, X2 = 14, Z2 = 14, Y = y, Mode = "lowerOnly" };
                for (var gx = 11; gx <= 13; gx++)
                for (var gz = 11; gz <= 13; gz++) req.Goals.Add(new[] { (float)gx, (float)gz });
                var o = Level("mound with a goal mask (centre 3x3)", t, req, true, 6, 12, out _);
                Check(o.Samples.FindAll(s => !s.NoGoal).Count == 9, "9 goal vertices, the rest have no target");
                Check(o.Stopped == "completed" && o.Samples.TrueForAll(s => s.NoGoal || Math.Abs(s.H - s.Ty) <= s.Tol), "goal vertices within tolerance");
            }
            // 4. High and low ground in level mode: a slope from y + 1.5 to y - 1.2 across the area.
            if (!Skip("4"))
            {
                var t = new SimTerrain(48, (x, z) => x <= 12 ? y + 1.5f : x >= 16 ? y - 1.2f : y + 1.5f - (x - 12) * 2.7f / 4f);
                var req = new LevelAreaRequest { X1 = 10, Z1 = 10, X2 = 18, Z2 = 14, Y = y, Mode = "level" };
                var o = Level("high and low ground, level", t, req, true, 6, 12, out _);
                Check(o.Stopped == "completed" && AllWithin(o, req), "every vertex within tolerance");
                Check(o.RaiseOps > 0 && (o.DigOps > 0 || o.LevelOps > 0), "cut and fill both ran");
                Check(o.Reversals == 0, "no reversals apart from the trim");
            }
            // 5. The boar pen's deep pit (generated ground), about 7 m down.
            if (!Skip("5"))
            {
                var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "sample-terrain.json");
                var doc = JsonDocument.Parse(File.ReadAllText(path));
                var gen = new Dictionary<(int, int), float>();
                // Vertices sit at x_rel = k - 0.25, z_rel = k + 0.5: shift them onto the lattice.
                const float ox = 20.25f, oz = 25.5f, oy = 40f;
                foreach (var row in doc.RootElement.GetProperty("vertices").EnumerateArray())
                {
                    var x = (int)Math.Round(row[0].GetSingle() + ox);
                    var z = (int)Math.Round(row[1].GetSingle() + oz);
                    gen[(x, z)] = row[3].GetSingle() + oy;
                }
                float Gen(int x, int z)
                {
                    var cx = Math.Min(Math.Max(x, 13), 28); // fixture x: 13..28, z: 10..41 on the lattice
                    var cz = Math.Min(Math.Max(z, 10), 41);
                    return gen.TryGetValue((cx, cz), out var h) ? h : oy;
                }
                var t = new SimTerrain(64, Gen);
                // x_rel -1.25..2.75, z_rel -10.5..-8.5, bottom 5.5 m below the origin (final heights reach -7.3).
                var req = new LevelAreaRequest { X1 = 19, Z1 = 15, X2 = 23, Z2 = 17, Y = oy - 5.5f, Mode = "lowerOnly", MaxSwings = 1000 };
                var o = Level("boar pen deep pit, 5x3 vertices, ~7 m", t, req, false, 21, 20, out _);
                PitReport(o, req);
                Check(o.Reversals == 0, "no reversals apart from the trim");

                // The same pit 8.0 m below generated ground at x_rel -1.25, z_rel -7.5: past TerrainComp's clamp.
                var t2 = new SimTerrain(64, Gen);
                var req2 = new LevelAreaRequest { X1 = 19, Z1 = 18, X2 = 19, Z2 = 18, Y = gen[(19, 18)] - 8.2f, Mode = "lowerOnly", DryRun = true };
                var o2 = Level("vertex 8.2 m below generated ground (dryRun)", t2, req2, false, 21, 20, out _);
                Check(o2.Samples.TrueForAll(s => s.Blocked == "clamp_8m"), "ground past the 8 m clamp stays out (clamp_8m)");
            }
            // 6. Aiming model: on flat ground the iron pickaxe's first terrain hit lands ahead along the yaw.
            if (!Skip("6"))
            {
                var probe = new HeightfieldProbe(new SwingSpec(), (x, z) => 0f);
                probe.Predict(0, 0, 0, 90, out var hx, out var hy, out var hz);
                Console.WriteLine("flat ground, yaw 90: hit at (" + hx.ToString("0.00") + ", " + hy.ToString("0.00") + ", " + hz.ToString("0.00") + ")");
                Check(hx > 1.1f && hx < 1.5f && Math.Abs(hz) < 0.05f && Math.Abs(hy) < 0.01f, "hit 1.1-1.5 m ahead on +x, on the ground");
            }

            Console.WriteLine(_failed == 0 ? "all checks passed" : _failed + " check(s) failed");
            Environment.Exit(_failed == 0 ? 0 : 1);
        }
    }
}

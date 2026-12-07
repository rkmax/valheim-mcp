using System;
using System.Collections.Generic;

// Unity-free: the decisions of level_area (which hoe ops, which pickaxe swings, from where, when to
// stop). Terrain.cs executes them in game through ILevelWorld; tests/TerrainPlanTests runs the
// same code against a simulated heightmap.
namespace ValheimMCP
{
    /// <summary>What a <c>level_area</c> call asks for, parsed on the HTTP thread.</summary>
    internal sealed class LevelAreaRequest
    {
        public float X1, Z1, X2, Z2; // the rectangle, X1 <= X2, Z1 <= Z2
        public float Y;              // target terrain height
        public string Mode = "level"; // level | raiseOnly | lowerOnly
        public float Tolerance = 0.05f;
        public bool DryRun;
        public int MaxOps = LevelLoop.DefaultMaxOps;
        public int TimeoutMs = LevelLoop.MaxTimeoutMs;
        public bool Pickaxe = true;  // dig with a carried pickaxe where the hoe cannot cut (level, lowerOnly)
        public int MaxSwings = LevelLoop.DefaultMaxSwings;
        public bool PickaxeOnly;     // a pit floor: finish with the pickaxe, no hoe near protected ground
        public readonly List<float[]> Protect = new List<float[]>(); // {x, z, minY}: the vertex nearest x, z never goes below minY
        public readonly List<float[]> Goals = new List<float[]>();   // {x, z}: only these vertices have the target (default: the whole area)
    }

    internal struct P2
    {
        public float X, Z;
        public P2(float x, float z) { X = x; Z = z; }
    }

    /// <summary>The terrain vertices around the area, read from the game (or a simulation).</summary>
    internal sealed class TerrainGrid
    {
        public float Ox, Oz, Scale;
        public int I0, J0, Ni, Nj;                      // grid vertices i in [I0, I0+Ni), world x = Ox + i * Scale
        public int InnerI0, InnerI1, InnerJ0, InnerJ1;  // the area's vertices (inclusive)
        public float[] H;      // current height, NaN = no ground
        public float[] Smooth; // TerrainComp smoothing delta (the hoe's ±1 m budget is spent from it); NaN unknown
        public float[] Base;   // generated height (heights are clamped to Base ± 8); NaN unknown
        public float[] Level;  // TerrainComp level delta (0 where the vertex has no terrain op)
        public float[] H0;     // height at the call's first read
        public float[] Down, Up; // total lowering / raising seen per vertex during the call
        public float[] Low;    // lowest height seen during the call
        public float[] MinY;     // lowest a vertex may go (NaN: free): the request's protect list, and ground outside the area that started above y at its height
        public bool[] Explicit;  // MinY from the request (ground under pieces)
        public bool[] Ring;      // within Chebyshev 1 (vertices) of a protected vertex already at its minimum: never a dig centre
        public float X(int i) => Ox + (I0 + i) * Scale;
        public float Z(int j) => Oz + (J0 + j) * Scale;
        public int K(int i, int j) => i * Nj + j;
        public bool Inner(int i, int j) => i >= InnerI0 && i <= InnerI1 && j >= InnerJ0 && j <= InnerJ1;

        public void Alloc()
        {
            var n = Ni * Nj;
            H = new float[n];
            Smooth = new float[n];
            Base = new float[n];
            Level = new float[n];
        }

        // Heightmap.WorldToVertex: the vertex nearest a world point.
        public void Nearest(float x, float z, out int i, out int j)
        {
            i = (int)Math.Floor((x - Ox) / Scale + 0.5f) - I0;
            j = (int)Math.Floor((z - Oz) / Scale + 0.5f) - J0;
        }

        // Height between vertices, bilinear (NaN outside the grid or next to no ground).
        public float HeightAt(float x, float z)
        {
            var fx = (x - Ox) / Scale - I0;
            var fz = (z - Oz) / Scale - J0;
            var i = (int)Math.Floor(fx);
            var j = (int)Math.Floor(fz);
            if (i < 0 || j < 0 || i + 1 >= Ni || j + 1 >= Nj) return float.NaN;
            var tx = fx - i;
            var tz = fz - j;
            var a = H[K(i, j)];
            var b = H[K(i + 1, j)];
            var c = H[K(i, j + 1)];
            var d = H[K(i + 1, j + 1)];
            return (a * (1 - tx) + b * tx) * (1 - tz) + (c * (1 - tx) + d * tx) * tz;
        }
    }

    internal sealed class LevelSample
    {
        public int I, J;
        public float X, Z;
        public float H0 = float.NaN, H = float.NaN;
        public string Blocked;
        public int Fails, Stalls, PickFails;
        public float DevAtOp = float.NaN; // |h - y| when the last op aimed near it
        public bool Target;
        public float Ty;    // its target: y, or the minimum of protected ground in the area that sits above y
        public float Tol;   // accepted |h - Ty|: the request's, or FloorTolerance on a pit floor near protected ground
        public bool NoHoe;  // a pit floor vertex within the hoe's radius of protected ground: the pickaxe's alone
        public bool NoGoal; // outside the request's goals: no target, but a dig may lower it
    }

    internal sealed class LevelOp
    {
        public bool Raise;
        public float X, Z;
        public float SeedY = float.NaN;
        public LevelSample For;
        public string Result;
    }

    /// <summary>A pickaxe's primary attack and the terrain op its hit spawns, read from the item.</summary>
    internal sealed class SwingSpec
    {
        public string Item = "", Name = "";
        public bool Vertical = true;           // Attack.AttackType.Vertical (else Horizontal)
        public float Range = 1.8f, Height = 1f, Offset = 0f, Angle = 120f, RayWidth = 0.2f, MaxYAngle = 0f;
        public float StepDeg = 4f;             // Attack.DoMeleeAttack ray step
        public int HitPoint = 2;               // Attack.HitPointType: 0 Closest, 1 Average, 2 First
        public bool PickaxeSpecial = true;
        public float Stamina = 10f;
        public string DigPiece = "digg_v3";
        public float DigRadius = 1.5f, DigDelta = -0.5f, DigPower = 0.5f;
    }

    internal sealed class SwingPlan
    {
        public float StandX, StandZ, FeetY, Yaw;
        public float HitX, HitY, HitZ;
        public float Score;
        public float Cost;      // score less the walk
        public bool FromHere;   // the stand is where the player already is
        public int TargetK = -1; // the goal vertex it was planned for
    }

    /// <summary>Where a swing from a pose hits terrain (Attack.DoMeleeAttack), on a heightmap or in the game's physics.</summary>
    internal interface ISwingProbe
    {
        float Ground(float x, float z); // feet height when standing there, NaN = cannot stand
        bool Predict(float sx, float sz, float feetY, float yawDeg, out float hx, out float hy, out float hz);
    }

    internal sealed class SwingQuery
    {
        public TerrainGrid Grid;
        public float[] Goals;    // per vertex: dig until h <= goal; NaN = no goal
        public bool SeedNeeded;  // some goal is a seed: a vertex to bring to y for the hoe to level toward
        public float Y, Tol, Eps;
        public float MinHitY;    // a hit below this would dig ground past the allowed overshoot below y
        public SwingSpec Spec;
        public float FromX, FromZ, FromFeet = float.NaN; // the player now
        public bool HereOnly;   // only aim from where the player stands
        public List<float[]> Bad = new List<float[]>(); // {x, z, yaw} poses that missed or could not be reached
        public List<SwingPlan> Collect;        // when set, every allowed swing found (PitOrder chooses among them)
        public int MaxAims = 0;                // aim points to search (0: the default)
        public int AimFrom, AimCount;          // search only these of the aim points (AimCount 0: all); the game slices by frame
        public int AimsFound;                  // how many aim points Choose found
        public Action<string> Log; // optional trace: why no swing was found
        public int[] Rejects = new int[6]; // no hit, hit too low, protected, low score, wall, bad pose
    }

    /// <summary>What Terrain.cs does in game (and the simulation in tests).</summary>
    internal interface ILevelWorld
    {
        bool Cancelled { get; }
        long ElapsedMs { get; }
        string Measure(TerrainGrid g); // fills H, Smooth, Base; null or an error
        bool PlayerPos(out float x, out float y, out float z);
        bool Bisect(float ax, float az, float bx, float bz, float y, float eps, out float qx, out float qz, out float qh);
        string Place(bool raise, List<LevelOp> batch, int timeoutMs, out string detail); // stop or null; sets o.Result
        string RaiseRefused(out string detail); // after a raise batch ran out of materials
        void Sleep(int ms);
        SwingPlan PlanSwing(SwingQuery q);      // PickaxePlanner.Choose with the world's probe
        string WalkTo(float x, float z, int timeoutMs); // move_to's stop
        string Swing(float yaw, out string detail); // null once a swing ran, else a stop
    }

    internal sealed class LevelTools
    {
        public string Error;
        public float LevelRadius = 3f, RaiseRadius = 2f, RaiseDelta = 1f, RaisePower = 0.1f;
        public string RaiseCost = "";
        public bool LevelCarried, RaiseCarried;
        public int Stone;
        public SwingSpec Pick; // null = no carried pickaxe
        public string PickError; // why the carried pickaxe cannot be modelled
    }

    internal sealed class LevelOutcome
    {
        public string Error;
        public List<LevelSample> Samples = new List<LevelSample>();
        public int LevelOps, RaiseOps, Passes, DigOps, Swings, Misses;
        public string Stopped, Detail;
        public List<LevelOp> Planned;
        public SwingPlan NextSwing;
        public int DigTargets;
        public int Reversals, TrimReversals;
        public bool PitFloor;
        public int ProtectedCount, ProtectedLowered;
    }

    /// <summary>
    ///     The level_area loop. Rules it keeps ("no up-and-down terrain work"): a vertex
    ///     that started above y is never raised by Raise ground and one that started below is never cut;
    ///     the pickaxe may overshoot y by at most 0.5 m once, then only the hoe trims it back; a pass that does
    ///     not reduce the open samples' max |h - y| ends the call as no_progress.
    /// </summary>
    internal sealed class LevelLoop
    {
        public const int MaxTimeoutMs = 600000;
        public const int DefaultMaxOps = 100;
        public const int MaxOpsCap = 1000;
        public const int DefaultMaxSwings = 300;
        public const int MaxSwingsCap = 1000;
        public const float DigStopAbove = 0.5f;  // the pickaxe digs a vertex to y + this, the hoe takes the rest
        public const float HoeReach = 1f;        // Heightmap.c_SmoothMaxDelta
        public const float ClampDepth = 8f;      // TerrainComp.ApplyToHeightmap clamp from the generated height
        public const int MaxMisses = 5;          // consecutive swings that changed nothing near the hit
        public const float ReversalMin = 0.1f;
        public const float FloorTolerance = 0.3f; // pit floors finished by the pickaxe alone
        public const float PitFloorShare = 0.5f;  // a pit floor: over this share of the area starts more than 1 m above y
        public const float SeedReach = 2f;       // a Level ground seed this close moves a vertex at least a third of the way
        private const float StandReach = 0.35f;  // walk when the planned stand is farther
        private const int WalkTimeoutMs = 20000;
        private const int SettleMaxMs = 3000;
        private const int SettlePollMs = 200;
        private const float MinProgressTotal = 0.001f;

        private readonly LevelAreaRequest _req;
        private readonly TerrainGrid _g;
        private readonly LevelTools _tools;
        private readonly ILevelWorld _w;
        private readonly LevelOutcome _o = new LevelOutcome();
        private readonly List<P2> _badSeeds = new List<P2>();
        private readonly List<float[]> _badStands = new List<float[]>();
        private float[] _prevH;
        private float _eps;
        private float _lastLeft = float.PositiveInfinity;
        private float _seedEps; // a vertex this close to y is a Level ground seed: the op lands within tolerance
        public Action<string> Log; // optional trace of the loop's decisions

        public LevelLoop(LevelAreaRequest req, TerrainGrid grid, LevelTools tools, ILevelWorld world)
        {
            _req = req;
            _g = grid;
            _tools = tools;
            _w = world;
        }

        private bool DigEnabled => _req.Pickaxe && _tools.Pick != null && _req.Mode != "raiseOnly";

        public LevelOutcome Run()
        {
            var err = _w.Measure(_g);
            if (err != null) { _o.Error = err; return _o; }
            var n = _g.H.Length;
            _g.H0 = (float[])_g.H.Clone();
            _g.Low = (float[])_g.H.Clone();
            _g.Down = new float[n];
            _g.Up = new float[n];
            _prevH = (float[])_g.H.Clone();
            var samples = _o.Samples;
            for (var i = _g.InnerI0; i <= _g.InnerI1; i++)
            for (var j = _g.InnerJ0; j <= _g.InnerJ1; j++)
            {
                var k = _g.K(i, j);
                var s = new LevelSample { I = i, J = j, X = _g.X(i), Z = _g.Z(j), H0 = _g.H[k], H = _g.H[k], Tol = _req.Tolerance, Ty = _req.Y };
                if (float.IsNaN(s.H)) s.Blocked = "no_ground";
                else if (!float.IsNaN(_g.Base[k]) &&
                         (_req.Y < _g.Base[k] - ClampDepth - _req.Tolerance || _req.Y > _g.Base[k] + ClampDepth + _req.Tolerance))
                    s.Blocked = "clamp_8m"; // TerrainComp.ApplyToHeightmap: never more than 8 m from the generated height
                samples.Add(s);
            }

            _eps = Math.Min(0.005f, _req.Tolerance / 4f);
            _seedEps = Math.Max(_eps, _req.Tolerance * 0.4f);
            if (_req.Goals.Count > 0)
            {
                var keep = new HashSet<int>();
                foreach (var p in _req.Goals)
                {
                    _g.Nearest(p[0], p[1], out var gi, out var gj);
                    if (gi >= 0 && gj >= 0 && gi < _g.Ni && gj < _g.Nj) keep.Add(_g.K(gi, gj));
                }
                foreach (var s in samples)
                    if (!keep.Contains(_g.K(s.I, s.J))) s.NoGoal = true;
            }
            Protect(samples);
            string stopped = null, detail = null;

            while (true)
            {
                if (_w.Cancelled) { stopped = "cancelled"; break; }
                if (_w.ElapsedMs > _req.TimeoutMs - 5000) { stopped = "timeout"; break; }
                MarkTargets(samples, _req);
                var open = 0;
                foreach (var s in samples)
                    if (s.Target) open++;
                if (open == 0)
                {
                    stopped = samples.Exists(s => s.Blocked != null && !(Math.Abs(s.H - s.Ty) <= s.Tol)) ? "no_progress" : "completed";
                    if (stopped == "no_progress") detail = "every sample left outside the tolerance is blocked (see notReached)";
                    break;
                }
                // A pass that does not bring the area closer to y ends the call (no retry loop): the open samples'
                // total deviation beyond the tolerance has to drop. The max
                // alone would stop on the first pass: an op on a uniform patch or at a fill's front leaves it as is.
                // Every vertex moves one way only (FindRaise, PickaxePlanner.Score), so a pass that counts is real
                // progress, never an oscillation, and maxOps bounds the passes.
                var total = 0f;
                foreach (var s in samples)
                    if (s.Target) total += Math.Abs(s.H - s.Ty) - s.Tol;
                if (total >= _lastLeft - MinProgressTotal)
                {
                    stopped = "no_progress";
                    detail = "the last pass did not reduce the area's total deviation (" + _lastLeft.ToString("0.###") +
                             " -> " + total.ToString("0.###") + " m summed over the open vertices)";
                    break;
                }
                _lastLeft = total;

                var budget = _req.MaxOps - _o.LevelOps - _o.RaiseOps;
                if (budget <= 0) { stopped = "max_ops"; break; }

                if (DigEnabled)
                {
                    if (_req.DryRun)
                    {
                        var q = DigQuery(samples, out var count);
                        _o.DigTargets = count;
                        if (count > 0 && _w.PlayerPos(out var px, out var py, out var pz))
                        {
                            q.FromX = px;
                            q.FromZ = pz;
                            q.FromFeet = py;
                            _o.NextSwing = _w.PlanSwing(q);
                        }
                    }
                    else
                    {
                        var digsBefore = _o.DigOps;
                        var dstop = Dig(samples, out var ddetail);
                        if (dstop != null) { stopped = dstop; detail = ddetail; break; }
                        if (_o.DigOps > digsBefore)
                        {
                            _o.Passes++;
                            continue; // re-mark and judge the dig pass before the hoe
                        }
                    }
                }

                var ops = ChooseOps(samples, budget);
                if (Log != null)
                    foreach (var o in ops)
                        Log("pass " + _o.Passes + (o.Raise ? " raise " : " level ") + o.X.ToString("0.00") + "," + o.Z.ToString("0.00") +
                            " to " + o.SeedY.ToString("0.000") + " for " + o.For.X + "," + o.For.Z + " dev " + (o.For.H - _req.Y).ToString("0.000"));
                if (_req.DryRun)
                {
                    _o.Planned = ops;
                    stopped = "dry_run";
                    break;
                }
                if (ops.Count == 0) continue; // ChooseOps blocked samples it could not serve; re-check
                _o.Passes++;

                var levels = ops.FindAll(o => !o.Raise);
                var raises = ops.FindAll(o => o.Raise);
                foreach (var batch in new[] { levels, raises })
                {
                    if (batch.Count == 0) continue;
                    var raise = batch[0].Raise;
                    var left = _req.TimeoutMs - _w.ElapsedMs;
                    var bodyStop = _w.Place(raise, batch, (int)Math.Max(1000, left), out var bdetail);
                    foreach (var o in batch)
                    {
                        if (o.Result == "placed")
                        {
                            if (raise) _o.RaiseOps++;
                            else _o.LevelOps++;
                            o.For.Fails = 0;
                            continue;
                        }
                        if (o.Result == null) continue;
                        if (!raise) _badSeeds.Add(new P2(o.X, o.Z));
                        if (o.Result == "private_zone" || o.Result == "no_build_zone") o.For.Blocked = o.Result;
                        else if (++o.For.Fails >= 2) o.For.Blocked = (raise ? "raise_" : "level_") + o.Result;
                    }
                    if (bodyStop == null) continue;
                    stopped = bodyStop;
                    detail = bdetail;
                    if (raise && stopped == "out_of_materials") stopped = _w.RaiseRefused(out detail);
                    break;
                }
                if (stopped != null) break;

                var serr = Settle(ops.Exists(o => o.Result == "placed"));
                if (serr != null) { stopped = "not_in_game"; detail = serr; break; }
                foreach (var o in ops)
                {
                    if (o.Result != "placed" || float.IsNaN(o.For.DevAtOp)) continue;
                    if (o.Raise)
                    {
                        // A raise renews the vertex's ±1 m smoothing range: a fresh start, not a stall.
                        o.For.Stalls = 0;
                        o.For.DevAtOp = float.NaN;
                        continue;
                    }
                    var now = Math.Abs(o.For.H - _req.Y);
                    if (o.For.DevAtOp - now < Math.Max(0.005f, o.For.DevAtOp * 0.1f)) o.For.Stalls++;
                    else o.For.Stalls = 0;
                    o.For.DevAtOp = float.NaN;
                }
            }

            if (!_req.DryRun) Remeasure();
            MarkTargets(samples, _req);
            CountReversals();
            _o.Stopped = stopped;
            _o.Detail = detail;
            return _o;
        }

        // ---- protected ground ----

        // Protected ground has a minimum height: the request's protect list ({x, z, minY} at the vertex nearest x, z,
        // ground under a piece), and every vertex outside the area that started above y at its own height (a pit's
        // rim and walls). TerrainComp.RaiseTerrain digs around the vertex nearest the hit (Heightmap.WorldToVertex) and
        // reaches its 8 neighbours (d = 1 and 1.41), so a swing is allowed only when none of the dig centres its aim
        // error can reach takes any vertex below its minimum (PickaxePlanner.Allowed); a pit's wall stays vertical when
        // the floor vertex next to it is dug from one vertex further in.
        private void Protect(List<LevelSample> samples)
        {
            var g = _g;
            var n = g.H.Length;
            g.MinY = new float[n];
            g.Explicit = new bool[n];
            for (var k = 0; k < n; k++) g.MinY[k] = float.NaN;
            for (var i = 0; i < g.Ni; i++)
            for (var j = 0; j < g.Nj; j++)
            {
                var k = g.K(i, j);
                if (!g.Inner(i, j) && !float.IsNaN(g.H0[k]) && g.H0[k] > _req.Y + _req.Tolerance) g.MinY[k] = g.H0[k];
            }
            foreach (var r in _req.Protect)
            {
                g.Nearest(r[0], r[1], out var pi, out var pj);
                if (pi < 0 || pj < 0 || pi >= g.Ni || pj >= g.Nj) continue;
                var k = g.K(pi, pj);
                g.MinY[k] = r[2];
                g.Explicit[k] = true;
            }
            for (var k = 0; k < n; k++)
                if (!float.IsNaN(g.MinY[k])) _o.ProtectedCount++;

            // A pit floor: most of the area starts more than 1 m above y (or the request says so). Level ground
            // within 3 m of the rim would smooth it down (up to 1 m), so near protected ground the floor is the
            // pickaxe's alone, to FloorTolerance.
            var deep = 0;
            var valid = 0;
            foreach (var s in samples)
            {
                if (float.IsNaN(s.H0) || s.NoGoal) continue;
                valid++;
                if (s.H0 - _req.Y > HoeReach) deep++;
            }
            _o.PitFloor = DigEnabled && (_req.PickaxeOnly || (valid > 0 && deep > valid * PitFloorShare));
            foreach (var s in samples)
            {
                var k = g.K(s.I, s.J);
                // A protected vertex in the area whose minimum is above y ends at its minimum (to FloorTolerance), by
                // the pickaxe: the hoe would level it toward y.
                if (!float.IsNaN(g.MinY[k]) && g.MinY[k] > _req.Y)
                {
                    s.Ty = g.MinY[k];
                    s.NoHoe = true;
                    s.Tol = Math.Max(_req.Tolerance, FloorTolerance);
                    continue;
                }
                if (!_o.PitFloor || !NearProtected(s.X, s.Z, _tools.LevelRadius)) continue;
                s.NoHoe = true;
                s.Tol = Math.Max(_req.Tolerance, FloorTolerance);
            }
        }

        private bool NearProtected(float x, float z, float r)
        {
            var g = _g;
            for (var k = 0; k < g.H.Length; k++)
                if (!float.IsNaN(g.MinY[k]) && Dist(g.X(k / g.Nj), g.Z(k % g.Nj), x, z) < r) return true;
            return false;
        }

        // A hoe op never smooths protected ground below its minimum: SmoothTerrain moves every vertex within the
        // Level ground radius of the op's vertex the fraction 1 - d/r toward the op's height. On a pit floor this holds
        // for every protected vertex, elsewhere for the request's own (the hoe's spill outside the area is the
        // documented rule there). Raise ground never lowers.
        private bool HoeBanned(LevelOp op)
        {
            if (op.Raise) return false;
            var g = _g;
            var qy = float.IsNaN(op.SeedY) ? _req.Y : op.SeedY;
            var r = _tools.LevelRadius;
            g.Nearest(op.X, op.Z, out var ci, out var cj);
            var n = (int)Math.Ceiling(r / g.Scale);
            for (var i = Math.Max(0, ci - n); i <= Math.Min(g.Ni - 1, ci + n); i++)
            for (var j = Math.Max(0, cj - n); j <= Math.Min(g.Nj - 1, cj + n); j++)
            {
                var k = g.K(i, j);
                if (float.IsNaN(g.MinY[k]) || (!_o.PitFloor && !g.Explicit[k])) continue;
                var d = (float)Math.Sqrt((i - ci) * (i - ci) + (j - cj) * (j - cj)) * g.Scale;
                if (d > r) continue;
                var h = g.H[k];
                if (h + (qy - h) * (1f - d / r) < g.MinY[k] - 1e-3f) return true;
            }
            return false;
        }

        // ---- reading the terrain ----

        // Re-measure the grid, track every vertex's movement and copy heights into the samples.
        private string Remeasure()
        {
            var err = _w.Measure(_g);
            if (err != null) return err;
            Track();
            return null;
        }

        private void Track()
        {
            for (var k = 0; k < _g.H.Length; k++)
            {
                var h = _g.H[k];
                var p = _prevH[k];
                if (float.IsNaN(h) || float.IsNaN(p)) continue;
                if (h > p) _g.Up[k] += h - p;
                else _g.Down[k] += p - h;
                if (h < _g.Low[k]) _g.Low[k] = h;
                _prevH[k] = h;
            }
            foreach (var s in _o.Samples) s.H = _g.H[_g.K(s.I, s.J)];
        }

        // Vertices moved both ways by more than ReversalMin. The pickaxe's overshoot (a vertex that started
        // above y, dug to no lower than y - 0.5 and lifted back by the hoe by no more than that) is the
        // allowed trim and counted apart.
        private void CountReversals()
        {
            for (var k = 0; k < _g.H.Length; k++)
            {
                if (_g.MinY != null && !float.IsNaN(_g.MinY[k]) && _g.H[k] < _g.MinY[k] - 0.005f) _o.ProtectedLowered++;
                if (_g.Down[k] <= ReversalMin || _g.Up[k] <= ReversalMin) continue;
                var trim = _g.H0[k] > _req.Y - _req.Tolerance && _g.Low[k] >= _req.Y - DigStopAbove - 0.02f &&
                           _g.Up[k] <= DigStopAbove + 0.02f;
                if (trim) _o.TrimReversals++;
                else _o.Reversals++;
            }
        }

        // Wait for the ops to show in the terrain: the owner of the zone applies them (this client when it
        // owns the zone, else after the network round trip). Re-measures until two reads agree, at most SettleMaxMs.
        private string Settle(bool anyPlaced)
        {
            var last = (float[])_g.H.Clone();
            var waited = 0;
            var changed = false;
            while (waited < SettleMaxMs)
            {
                _w.Sleep(SettlePollMs);
                waited += SettlePollMs;
                var err = _w.Measure(_g);
                if (err != null) return err;
                var same = Same(last, _g.H);
                if (!same) changed = true;
                if (same && (changed || !anyPlaced) && waited >= 2 * SettlePollMs) break;
                last = (float[])_g.H.Clone();
            }
            Track();
            return null;
        }

        private static bool Same(float[] a, float[] b)
        {
            for (var k = 0; k < a.Length; k++)
                if (!(Math.Abs(a[k] - b[k]) < 1e-5f || (float.IsNaN(a[k]) && float.IsNaN(b[k])))) return false;
            return true;
        }

        // ---- targets ----

        // The samples this mode still has to move: outside the tolerance, not blocked. raiseOnly never works on
        // ground that started above y; lowerOnly never on ground that started below y (ground it dug below y it
        // trims back).
        public static void MarkTargets(List<LevelSample> samples, LevelAreaRequest req)
        {
            foreach (var s in samples)
            {
                s.Target = false;
                if (s.Blocked != null || s.NoGoal || float.IsNaN(s.H)) continue;
                var dev = s.H - s.Ty;
                if (Math.Abs(dev) <= s.Tol) continue;
                if (req.Mode == "lowerOnly" && dev < 0f && s.H0 - req.Y < -req.Tolerance) continue;
                if (req.Mode == "raiseOnly" && dev > 0f && s.H0 - req.Y > req.Tolerance) continue;
                s.Target = true;
            }
        }

        // ---- the hoe ----

        // One pass: ops whose influence disks do not overlap (so a seed's height is still y when its turn comes),
        // worst samples first, ordered for walking nearest-next from the player.
        private List<LevelOp> ChooseOps(List<LevelSample> samples, int budget)
        {
            var req = _req;
            var grid = _g;
            var tools = _tools;
            var spacing = 2f * Math.Max(tools.LevelRadius, tools.RaiseRadius) + 0.5f;
            var order = samples.FindAll(s => s.Target);
            order.Sort((a, b) => Math.Abs(b.H - req.Y).CompareTo(Math.Abs(a.H - req.Y)));
            var ops = new List<LevelOp>();
            var anyAtOrAbove = false;
            for (var k = 0; k < grid.H.Length; k++)
                if (!float.IsNaN(grid.H[k]) && grid.H[k] >= req.Y - _eps) anyAtOrAbove = true;

            foreach (var s in order)
            {
                if (ops.Count >= budget) break;
                if (s.NoHoe) continue; // the pickaxe's (pit floor next to protected ground)
                if (ops.Exists(o => Dist(o.X, o.Z, s.X, s.Z) < spacing)) continue;
                var below = s.H < req.Y;
                LevelOp op = null;
                if (below && (req.Y - s.H > 0.9f || s.Stalls >= 2 || !anyAtOrAbove))
                {
                    if (req.Mode == "lowerOnly") continue;
                    if (!tools.RaiseCarried)
                    {
                        s.Blocked = "fill_needs_raise: no carried hoe offers raise_v2";
                        continue;
                    }
                    if (!FindRaise(s, out var rp, out var reason))
                    {
                        s.Blocked = reason;
                        continue;
                    }
                    if (ops.Exists(o => Dist(o.X, o.Z, rp.X, rp.Z) < spacing)) continue;
                    op = new LevelOp { Raise = true, X = rp.X, Z = rp.Z, For = s };
                }
                else if (!below && s.Stalls >= 2)
                {
                    s.Blocked = "cut_limit";
                    continue;
                }
                else
                {
                    if (!FindSeed(s, out var q, out var qy))
                    {
                        s.Blocked = below ? "no_seed" : "no_lower_ground";
                        continue;
                    }
                    if (ops.Exists(o => Dist(o.X, o.Z, q.X, q.Z) < spacing)) continue;
                    op = new LevelOp { X = q.X, Z = q.Z, SeedY = qy, For = s };
                }
                if (HoeBanned(op))
                {
                    if (_o.PitFloor && DigEnabled)
                    {
                        // No hoe op can serve it without smoothing the rim: the pit floor's pickaxe takes it.
                        s.NoHoe = true;
                        s.Tol = Math.Max(_req.Tolerance, FloorTolerance);
                    }
                    else s.Blocked = "protected_nearby";
                    continue;
                }
                var d = Dist(op.X, op.Z, s.X, s.Z);
                s.DevAtOp = d < (op.Raise ? tools.RaiseRadius : tools.LevelRadius) * 0.67f ? Math.Abs(s.H - req.Y) : float.NaN;
                ops.Add(op);
            }
            if (ops.Count > 1 && _w.PlayerPos(out var fx, out _, out var fz))
            {
                var sorted = new List<LevelOp>();
                var at = new P2(fx, fz);
                while (ops.Count > 0)
                {
                    var bi = 0;
                    for (var i = 1; i < ops.Count; i++)
                        if (Dist(ops[i].X, ops[i].Z, at.X, at.Z) < Dist(ops[bi].X, ops[bi].Z, at.X, at.Z)) bi = i;
                    at = new P2(ops[bi].X, ops[bi].Z);
                    sorted.Add(ops[bi]);
                    ops.RemoveAt(bi);
                }
                ops = sorted;
            }
            return ops;
        }

        // A Raise ground point that lifts the sample without lifting anything past y (RaiseTerrain lifts a vertex at
        // d to min(P.y + f, h + f), f = (1 - d/r)^power <= 1, so P.y <= y - 1: no raise is ever trimmed back down)
        // and without lifting any vertex that started above y: the nearest such vertex within 0.75 r.
        private bool FindRaise(LevelSample s, out P2 p, out string reason)
        {
            p = default;
            var y = _req.Y;
            var maxPy = y - _tools.RaiseDelta;
            var r = _tools.RaiseRadius;
            var cands = new List<int>();
            var n = (int)Math.Ceiling(r / _g.Scale);
            for (var i = Math.Max(0, s.I - n); i <= Math.Min(_g.Ni - 1, s.I + n); i++)
            for (var j = Math.Max(0, s.J - n); j <= Math.Min(_g.Nj - 1, s.J + n); j++)
                if (!float.IsNaN(_g.H[_g.K(i, j)]) && _g.H[_g.K(i, j)] <= maxPy &&
                    Dist(_g.X(i), _g.Z(j), s.X, s.Z) < r * 0.75f) cands.Add(_g.K(i, j));
            cands.Sort((a, b) => Dist(_g.X(a / _g.Nj), _g.Z(a % _g.Nj), s.X, s.Z)
                .CompareTo(Dist(_g.X(b / _g.Nj), _g.Z(b % _g.Nj), s.X, s.Z)));
            reason = "fill_overshoot: no ground " + _tools.RaiseDelta.ToString("0.##") +
                     " m or more below y within " + (r * 0.75f).ToString("0.##") + " m to raise from without lifting past y";
            foreach (var c in cands)
            {
                var ci = c / _g.Nj;
                var cj = c % _g.Nj;
                var py = _g.H[c];
                var liftsSample = false;
                var reverses = false;
                for (var i = Math.Max(0, ci - n); i <= Math.Min(_g.Ni - 1, ci + n); i++)
                for (var j = Math.Max(0, cj - n); j <= Math.Min(_g.Nj - 1, cj + n); j++)
                {
                    var d = (float)Math.Sqrt((i - ci) * (i - ci) + (j - cj) * (j - cj)) * _g.Scale;
                    if (d > r) continue;
                    var k = _g.K(i, j);
                    var h = _g.H[k];
                    if (float.IsNaN(h)) continue;
                    var f = (float)Math.Pow(1 - d / r, _tools.RaisePower);
                    var t = py + _tools.RaiseDelta * f;
                    if (t < h) continue;
                    var nh = Math.Min(t, h + _tools.RaiseDelta * f);
                    if (nh - h < 0.01f) continue;
                    if (k == _g.K(s.I, s.J)) liftsSample = true;
                    if (_g.H0[k] > y + _req.Tolerance) reverses = true;
                }
                if (reverses)
                {
                    reason = "raise_reversal: every raise point near it would lift ground that started above y";
                    continue;
                }
                if (!liftsSample) continue;
                p = new P2(_g.X(ci), _g.Z(cj));
                return true;
            }
            return false;
        }

        // The point nearest the sample whose terrain height is y: a grid vertex within eps of y, or the crossing
        // between the sample and the nearest vertex on the other side of y (bisection over the terrain).
        private bool FindSeed(LevelSample s, out P2 q, out float qy)
        {
            var grid = _g;
            var y = _req.Y;
            q = default;
            qy = float.NaN;
            var sign = Math.Sign(s.H - y);
            int bi = -1, bj = -1;
            var bd = float.MaxValue;
            var exact = false;
            for (var i = 0; i < grid.Ni; i++)
            for (var j = 0; j < grid.Nj; j++)
            {
                var h = grid.H[i * grid.Nj + j];
                if (float.IsNaN(h)) continue;
                var on = Math.Abs(h - y) <= _seedEps;
                if (!on && Math.Sign(h - y) == sign) continue;
                var x = grid.X(i);
                var z = grid.Z(j);
                if (_badSeeds.Exists(b => Dist(b.X, b.Z, x, z) < 0.75f)) continue;
                var d = Dist(x, z, s.X, s.Z);
                if (d >= bd) continue;
                bd = d;
                bi = i;
                bj = j;
                exact = on;
            }
            if (bi < 0) return false;
            var nx = grid.X(bi);
            var nz = grid.Z(bj);
            if (exact)
            {
                q = new P2(nx, nz);
                qy = grid.H[bi * grid.Nj + bj];
                return true;
            }
            if (!_w.Bisect(s.X, s.Z, nx, nz, y, _eps, out var rx, out var rz, out var rh) || float.IsNaN(rh)) return false;
            q = new P2(rx, rz);
            qy = rh;
            return Math.Abs(qy - y) <= _eps;
        }

        /// <summary>(x, z, height) of the point on the segment where the terrain height is y, or height NaN.</summary>
        public static void Bisect(Func<float, float, float> ground, float ax, float az, float bx, float bz, float y, float eps,
            out float qx, out float qz, out float qh)
        {
            qx = qz = 0f;
            qh = float.NaN;
            float lo = 0f, hi = 1f;
            var ha = ground(ax, az);
            if (float.IsNaN(ha)) return;
            var sa = Math.Sign(ha - y);
            var bestErr = float.MaxValue;
            for (var it = 0; it < 30; it++)
            {
                var t = (lo + hi) * 0.5f;
                var x = ax + (bx - ax) * t;
                var z = az + (bz - az) * t;
                var h = ground(x, z);
                if (float.IsNaN(h)) break;
                var err = Math.Abs(h - y);
                if (err < bestErr)
                {
                    bestErr = err;
                    qx = x;
                    qz = z;
                    qh = h;
                }
                if (err <= eps * 0.25f) break;
                if (Math.Sign(h - y) == sa) lo = t;
                else hi = t;
            }
        }

        // ---- the pickaxe ----

        // Goals: every open sample above y that the hoe cannot cut to y (y below h - smoothDelta - 1, the
        // Heightmap.c_SmoothMaxDelta budget left, or a hoe stall) is dug to y + DigStopAbove; with no ground at or
        // below y in the grid (the hoe's seed), the lowest such sample is dug to y.
        private SwingQuery DigQuery(List<LevelSample> samples, out int count)
        {
            var q = new SwingQuery
            {
                Grid = _g, Goals = new float[_g.H.Length], Y = _req.Y, Eps = _eps, Spec = _tools.Pick, Bad = _badStands,
                Tol = _o.PitFloor ? Math.Max(_req.Tolerance, FloorTolerance) : _req.Tolerance,
                // The deepest a dig takes ground is hit.y - 0.5: never past the overshoot allowed below y.
                MinHitY = _req.Y - (_o.PitFloor ? Math.Max(_req.Tolerance, FloorTolerance) : DigStopAbove - PickaxePlanner.MinHitAbove) -
                          _tools.Pick.DigDelta
            };
            for (var k = 0; k < q.Goals.Length; k++) q.Goals[k] = float.NaN;
            // Dig centres next to protected ground with no height left above its minimum are out (StrandsRing, aims).
            _g.Ring = new bool[_g.H.Length];
            for (var i = 0; i < _g.Ni; i++)
            for (var j = 0; j < _g.Nj; j++)
            {
                var k = _g.K(i, j);
                if (float.IsNaN(_g.MinY[k]) || _g.H[k] - _g.MinY[k] > 0.01f) continue;
                for (var a = Math.Max(0, i - 1); a <= Math.Min(_g.Ni - 1, i + 1); a++)
                for (var b = Math.Max(0, j - 1); b <= Math.Min(_g.Nj - 1, j + 1); b++)
                    _g.Ring[_g.K(a, b)] = true;
            }
            count = 0;
            var seeds = new List<int>();
            for (var k = 0; k < _g.H.Length; k++)
                if (!float.IsNaN(_g.H[k]) && _g.H[k] <= _req.Y + _seedEps) seeds.Add(k);
            var above = new List<LevelSample>();
            foreach (var s in samples)
            {
                if (!s.Target || s.H - s.Ty <= s.Tol) continue;
                var k = _g.K(s.I, s.J);
                if (s.NoHoe)
                {
                    q.Goals[k] = s.Ty + s.Tol; // no hoe follows: the pickaxe brings it within the floor tolerance
                    count++;
                    continue;
                }
                above.Add(s);
                var smooth = float.IsNaN(_g.Smooth[k]) ? 0f : _g.Smooth[k];
                var hoeFloor = s.H - smooth - HoeReach;
                if (_req.Y < hoeFloor - 0.05f || s.Stalls >= 2)
                {
                    // Any dig folds the vertex's smoothing into its level delta, renewing the hoe's 1 m; a vertex
                    // already within DigStopAbove gets one swing that may overshoot y (at most 0.5 m), then the trim.
                    q.Goals[k] = s.H > _req.Y + DigStopAbove ? _req.Y + DigStopAbove : _req.Y;
                    if (q.Goals[k] <= _req.Y) q.SeedNeeded = true;
                    count++;
                }
            }
            // Level ground moves a vertex 1 - d/3 of the way to its seed, so a vertex whose nearest ground at or
            // below y is SeedReach or farther gets little or nothing from a pass. Dig a seed (to y) at the lowest
            // such vertex, then at the next one not within SeedReach of a seed, and so on.
            above.Sort((a, b) => a.H.CompareTo(b.H));
            foreach (var s in above)
            {
                if (seeds.Exists(k => Dist(_g.X(k / _g.Nj), _g.Z(k % _g.Nj), s.X, s.Z) <= SeedReach + 1e-3f)) continue;
                var k2 = _g.K(s.I, s.J);
                if (float.IsNaN(q.Goals[k2])) count++;
                q.Goals[k2] = _req.Y;
                q.SeedNeeded = true;
                seeds.Add(k2);
            }
            return q;
        }

        private string Dig(List<LevelSample> samples, out string detail)
        {
            detail = null;
            var misses = 0;
            while (true)
            {
                if (_w.Cancelled) return "cancelled";
                if (_w.ElapsedMs > _req.TimeoutMs - 5000) return "timeout";
                MarkTargets(samples, _req);
                var q = DigQuery(samples, out var count);
                _o.DigTargets = Math.Max(_o.DigTargets, count);
                if (count == 0) return null;
                if (_o.Swings >= _req.MaxSwings) return "max_swings";
                if (!_w.PlayerPos(out var px, out var py, out var pz)) return "not_in_game";
                q.FromX = px;
                q.FromZ = pz;
                q.FromFeet = py;
                SwingPlan plan = null;
                q.Log = Log;
                if (_o.PitFloor)
                {
                    // A pit floor's order matters (an edge or corner is finished only from a centre in a narrow height
                    // band): the stand search lists every allowed swing, PitOrder picks the one whose outcome leads
                    // furthest in a simulated dig sequence.
                    q.Collect = new List<SwingPlan>();
                    q.MaxAims = PitOrder.MaxAims;
                    var greedy = _w.PlanSwing(q);
                    plan = PitOrder.Pick(q, q.Collect, PitOrder.NodeBudget) ?? greedy;
                    q.Collect = null;
                    Log?.Invoke("  pit order: " + (plan == null ? "none" : plan == greedy ? "greedy" : "searched"));
                }
                if (plan == null && !_o.PitFloor) plan = _w.PlanSwing(q);
                if (plan == null)
                {
                    Log?.Invoke("  no swing: rejects noHit/low/protected/score/wall/bad = " + string.Join("/", q.Rejects));
                    // Nothing in reach of any stand digs these; the hoe gets what it can and the rest is reported.
                    foreach (var s in samples)
                        if (!float.IsNaN(q.Goals[_g.K(s.I, s.J)]) && s.Blocked == null) s.Blocked = "pickaxe_no_aim";
                    return null;
                }
                if (!plan.FromHere)
                {
                    var ms = _w.WalkTo(plan.StandX, plan.StandZ, WalkTimeoutMs);
                    if (ms == "human_input" || ms == "dead" || ms == "cancelled" || ms == "not_in_game" || ms == "busy" || ms == "error")
                    {
                        detail = "walking to a pickaxe stand at " + plan.StandX.ToString("0.##") + ", " + plan.StandZ.ToString("0.##");
                        return ms;
                    }
                    if (!_w.PlayerPos(out px, out py, out pz)) return "not_in_game";
                    if (ms != "arrived" && Dist(px, pz, plan.StandX, plan.StandZ) > 1f)
                    {
                        AimFailed(samples, plan);
                        continue;
                    }
                    // Aim again from where the walk stopped.
                    q.FromX = px;
                    q.FromZ = pz;
                    q.FromFeet = py;
                    q.HereOnly = true;
                    SwingPlan again;
                    if (_o.PitFloor)
                    {
                        q.Collect = new List<SwingPlan>();
                        var g2 = _w.PlanSwing(q);
                        again = PitOrder.Pick(q, q.Collect, PitOrder.NodeBudget) ?? g2;
                        q.Collect = null;
                    }
                    else again = _w.PlanSwing(q);
                    if (again == null)
                    {
                        AimFailed(samples, plan);
                        continue;
                    }
                    again.TargetK = plan.TargetK;
                    plan = again;
                }
                var before = (float[])_g.H.Clone();
                if (Log != null)
                {
                    _g.Nearest(plan.HitX, plan.HitZ, out var li, out var lj);
                    Log("  swing hit " + plan.HitX.ToString("0.00") + "," + plan.HitY.ToString("0.00") + "," + plan.HitZ.ToString("0.00") +
                        " centre " + _g.X(li) + "," + _g.Z(lj) + " score " + plan.Score.ToString("0.00"));
                }
                var sstop = _w.Swing(plan.Yaw, out var sdetail);
                if (sstop != null) { detail = sdetail; return sstop; }
                _o.Swings++;
                var serr = SettleSwing(before, plan);
                if (serr != null) { detail = serr; return "not_in_game"; }
                if (!Lowered(before, plan))
                {
                    _o.Misses++;
                    misses++;
                    _badStands.Add(new[] { px, pz, plan.Yaw });
                    if (misses >= MaxMisses)
                    {
                        detail = MaxMisses + " swings in a row changed no terrain near the planned hit (last: stand " +
                                 px.ToString("0.##") + ", " + pz.ToString("0.##") + " yaw " + plan.Yaw.ToString("0") +
                                 ", planned hit " + plan.HitX.ToString("0.##") + ", " + plan.HitY.ToString("0.##") + ", " +
                                 plan.HitZ.ToString("0.##") + "); a piece, rock, ward or no-build zone may be in the way";
                        return "pickaxe_miss";
                    }
                    continue;
                }
                misses = 0;
                _o.DigOps++;
                foreach (var s in samples)
                {
                    var k = _g.K(s.I, s.J);
                    if (before[k] - _g.H[k] <= 0.005f) continue;
                    s.Stalls = 0;
                    s.DevAtOp = float.NaN;
                    s.PickFails = 0;
                }
            }
        }

        private void AimFailed(List<LevelSample> samples, SwingPlan plan)
        {
            _badStands.Add(new[] { plan.StandX, plan.StandZ, plan.Yaw });
            if (plan.TargetK < 0) return;
            foreach (var s in samples)
                if (_g.K(s.I, s.J) == plan.TargetK && ++s.PickFails >= 3 && s.Blocked == null)
                    s.Blocked = "pickaxe_no_aim";
        }

        // The terrain near the planned hit went down (the dig radius around it, plus aim slack).
        private bool Lowered(float[] before, SwingPlan plan)
        {
            var r = _tools.Pick.DigRadius + 0.75f;
            for (var i = 0; i < _g.Ni; i++)
            for (var j = 0; j < _g.Nj; j++)
            {
                var k = _g.K(i, j);
                if (float.IsNaN(before[k]) || float.IsNaN(_g.H[k])) continue;
                if (Dist(_g.X(i), _g.Z(j), plan.HitX, plan.HitZ) > r) continue;
                if (before[k] - _g.H[k] > 0.005f) return true;
            }
            return false;
        }

        // The dig shows when the attack's trigger frame spawned digg_v3 and the zone owner applied it.
        private string SettleSwing(float[] before, SwingPlan plan)
        {
            var waited = 0;
            float[] last = null;
            while (waited < SettleMaxMs)
            {
                _w.Sleep(SettlePollMs);
                waited += SettlePollMs;
                var err = _w.Measure(_g);
                if (err != null) return err;
                if (Lowered(before, plan) && last != null && Same(last, _g.H)) break;
                last = (float[])_g.H.Clone();
            }
            Track();
            return null;
        }

        private static float Dist(float ax, float az, float bx, float bz)
        {
            var dx = ax - bx;
            var dz = az - bz;
            return (float)Math.Sqrt(dx * dx + dz * dz);
        }
    }

    /// <summary>
    ///     Where to stand and which way to face so a pickaxe swing digs where the goals need it. The swing's hit
    ///     is the game's (Attack.DoMeleeAttack through <see cref="ISwingProbe" />); the dig is digg_v3's
    ///     RaiseTerrain (TerrainComp.RaiseTerrain: at the vertex nearest the hit, every vertex within the radius
    ///     goes to min(h, hit.y + delta * (1 - d/r)^power)).
    /// </summary>
    internal static class PickaxePlanner
    {
        public const float MinHitAbove = 0.03f;
        public const float HitSlack = 0.05f;      // on a pit floor the nominal hit keeps this above the floor's limit, the turn-error ones not   // a hit at or above y + this never takes ground below y - 0.5
        private const float WalkWeight = 0.02f;   // score lost per metre walked
        private const float OutsideWeight = 0.05f; // ground lowered outside the area (a tie-break: pit walls go with the pit)
        private const float SeedBonus = 0.5f;
        private const float OverburdenWeight = 0.3f;
        private const float RingWeight = 3f;
        private const float OverburdenReach = 2f;
        private const float MinScore = 0.05f;
        private static readonly float[] Distances = { 0.6f, 0.85f, 1.1f, 1.35f, 1.6f, 1.8f };
        public const float AimError = 0.05f;      // a possible dig centre: its cell comes this close to the predicted hit (the turn is checked apart)
        public const float TurnError = 2f;        // the swing job turns the body to within this of the yaw (Actions.TickSwing)       // a possible dig centre: its cell comes this close to the predicted hit
        private const float CapsuleReach = 0.45f; // a stand this close to ground WallRise above the feet is inside a wall
        private const float WallRise = 1f;
        private const int Yaws = 16;
        private const int FineYaws = 48;
        private static readonly float[] FineDistances = { 0.5f, 0.6f, 0.7f, 0.8f, 0.9f, 1f, 1.1f, 1.2f, 1.3f, 1.4f, 1.5f, 1.6f, 1.7f, 1.8f };
        private const int MaxTargets = 4;

        public static SwingPlan Choose(SwingQuery q, ISwingProbe probe)
        {
            SwingPlan best = null;
            var bestCost = float.MinValue;
            var g = q.Grid;
            var feet = float.IsNaN(q.FromFeet) ? probe.Ground(q.FromX, q.FromZ) : q.FromFeet;
            if (!float.IsNaN(feet) && q.AimFrom == 0)
            {
                var step = q.HereOnly ? 3f : 5f;
                for (var yaw = 0f; yaw < 360f; yaw += step)
                    Consider(q, probe, q.FromX, q.FromZ, feet, yaw, 0f, true, -1, ref best, ref bestCost);
            }
            if (q.HereOnly) return best;

            var targets = new List<int>();
            for (var k = 0; k < q.Goals.Length; k++)
                if (!float.IsNaN(q.Goals[k]) && g.H[k] > q.Goals[k]) targets.Add(k);
            targets.Sort((a, b) => (g.H[b] - q.Goals[b]).CompareTo(g.H[a] - q.Goals[a]));
            if (q.SeedNeeded)
            {
                var sk = targets.FindIndex(k => q.Goals[k] <= q.Y + 1e-4f);
                if (sk > 0)
                {
                    var t = targets[sk];
                    targets.RemoveAt(sk);
                    targets.Insert(0, t);
                }
            }
            // Aim points: the goal vertex itself, or, on the no-dig ring next to protected ground, the allowed dig
            // centres that reach it (its neighbours further in).
            var aims = new List<int>();
            foreach (var k in targets)
            {
                var ti = k / g.Nj;
                var tj = k % g.Nj;
                if (g.Ring == null || !g.Ring[k])
                {
                    if (!aims.Contains(k)) aims.Add(k);
                    continue;
                }
                for (var a = Math.Max(0, ti - 1); a <= Math.Min(g.Ni - 1, ti + 1); a++)
                for (var b = Math.Max(0, tj - 1); b <= Math.Min(g.Nj - 1, tj + 1); b++)
                {
                    var c = g.K(a, b);
                    if (!g.Ring[c] && !float.IsNaN(g.H[c]) && !aims.Contains(c)) aims.Add(c);
                }
            }
            var picked = new List<int>();
            foreach (var k in aims)
            {
                if (picked.Count >= (q.MaxAims > 0 ? q.MaxAims : MaxTargets)) break;
                var x = g.X(k / g.Nj);
                var z = g.Z(k % g.Nj);
                if (picked.Exists(p => Dist(g.X(p / g.Nj), g.Z(p % g.Nj), x, z) < 1f)) continue;
                picked.Add(k);
            }
            q.AimsFound = picked.Count;
            if (q.AimCount > 0)
                picked = picked.GetRange(Math.Min(q.AimFrom, picked.Count), Math.Max(0, Math.Min(q.AimCount, picked.Count - q.AimFrom)));
            // A pit floor's order search wants every swing there is: the fine grid. Elsewhere the coarse one, and the
            // fine one only when it finds nothing (a narrow pit, a hit window next to protected ground).
            if (q.Collect != null) Search(q, probe, picked, FineYaws, FineDistances, ref best, ref bestCost);
            else
            {
                Search(q, probe, picked, Yaws, Distances, ref best, ref bestCost);
                if (best == null) Search(q, probe, picked, FineYaws, FineDistances, ref best, ref bestCost);
            }
            return best;
        }

        private static void Search(SwingQuery q, ISwingProbe probe, List<int> picked, int yaws, float[] distances,
            ref SwingPlan best, ref float bestCost)
        {
            var g = q.Grid;
            foreach (var k in picked)
            {
                var tx = g.X(k / g.Nj);
                var tz = g.Z(k % g.Nj);
                for (var a = 0; a < yaws; a++)
                {
                    var yaw = a * 360f / yaws;
                    var rad = yaw * (float)Math.PI / 180f;
                    foreach (var d in distances)
                    {
                        var sx = tx - (float)Math.Sin(rad) * d;
                        var sz = tz - (float)Math.Cos(rad) * d;
                        var sf = probe.Ground(sx, sz);
                        if (float.IsNaN(sf)) continue;
                        if (AgainstWall(probe, sx, sz, sf)) { q.Rejects[4]++; continue; }
                        var walk = Dist(sx, sz, q.FromX, q.FromZ);
                        Consider(q, probe, sx, sz, sf, yaw, walk, false, k, ref best, ref bestCost);
                    }
                }
            }
        }

        private static void Consider(SwingQuery q, ISwingProbe probe, float sx, float sz, float feet, float yaw, float walk,
            bool here, int target, ref SwingPlan best, ref float bestCost)
        {
            foreach (var b in q.Bad)
                if (Dist(b[0], b[1], sx, sz) < 0.3f && Math.Abs(DeltaAngle(b[2], yaw)) < 15f) { q.Rejects[5]++; return; }
            if (!probe.Predict(sx, sz, feet, yaw, out var hx, out var hy, out var hz)) { q.Rejects[0]++; return; }
            if (hy < q.MinHitY) { q.Rejects[1]++; return; } // the dig would take ground past the allowed overshoot below y

            if (!Allowed(q, hx, hy, hz)) { q.Rejects[2]++; return; }
            // The turn lands within TurnError of the yaw: the swing must stay allowed at both ends (a 2 degree turn on an
            // uneven floor can change which ray hits first, so where and how high the dig is).
            if (q.Grid.MinY != null)
                foreach (var e in new[] { -TurnError, TurnError })
                    if (probe.Predict(sx, sz, feet, yaw + e, out var ex, out var ey, out var ez) && (ey < q.MinHitY || !Allowed(q, ex, ey, ez)))
                    {
                        q.Rejects[2]++;
                        return;
                    }
            var score = Score(q, hx, hy, hz);
            // The order search judges a swing by its own model (PitOrder.Legal), not by the greedy score's rules.
            if (q.Collect != null && PitOrder.Legal(q, hx, hy, hz))
                q.Collect.Add(new SwingPlan
                {
                    StandX = sx, StandZ = sz, FeetY = feet, Yaw = yaw, HitX = hx, HitY = hy, HitZ = hz, Score = score - WalkWeight * walk,
                    FromHere = here, TargetK = target
                });
            if (score < MinScore) { q.Rejects[3]++; return; }
            var cost = score - WalkWeight * walk;
            if (cost <= bestCost) return;
            bestCost = cost;
            best = new SwingPlan
            {
                StandX = sx, StandZ = sz, FeetY = feet, Yaw = yaw, HitX = hx, HitY = hy, HitZ = hz, Score = score, Cost = cost,
                FromHere = here, TargetK = target
            };
        }

        /// <summary>
        ///     What a dig at the hit is worth: goal excess removed, minus ground taken below y - tolerance in the area,
        ///     minus a share of ground lowered outside it. A dig that would lower ground that started below y (or
        ///     reach the 8 m clamp's floor) is refused outright.
        /// </summary>
        public static float Score(SwingQuery q, float hx, float hy, float hz)
        {
            var g = q.Grid;
            var spec = q.Spec;
            g.Nearest(hx, hz, out var ci, out var cj);
            var r = spec.DigRadius / g.Scale;
            var n = (int)Math.Ceiling(r);
            float useful = 0f, collateral = 0f;
            var seedMade = false;
            var after = new Dictionary<int, float>();
            for (var i = ci - n; i <= ci + n; i++)
            for (var j = cj - n; j <= cj + n; j++)
            {
                if (i < 0 || j < 0 || i >= g.Ni || j >= g.Nj) continue;
                var d = (float)Math.Sqrt((i - ci) * (i - ci) + (j - cj) * (j - cj));
                if (d > r) continue;
                var k = g.K(i, j);
                var h = g.H[k];
                if (float.IsNaN(h)) continue;
                var f = spec.DigPower > 0f ? (float)Math.Pow(1f - d / r, spec.DigPower) : 1f;
                var t = hy + spec.DigDelta * f;
                if (t >= h) continue;
                if (!float.IsNaN(g.Base[k])) t = Math.Max(t, g.Base[k] - LevelLoop.ClampDepth);
                if (h - t < 0.005f) continue;
                if (g.H0 != null && g.H0[k] < q.Y - q.Tol) return float.MinValue; // never cut ground that started below y
                if (g.MinY != null && !float.IsNaN(g.MinY[k]) && t < g.MinY[k] - 1e-3f) return float.MinValue; // protected ground
                after[k] = t;
                var goal = q.Goals[k];
                // A ring vertex is reached only from the few centres next to it, at a fraction of the dig: progress there
                // counts RingWeight times, so the edges and corners go down in step with the floor.
                if (!float.IsNaN(goal))
                    useful += (Math.Max(0f, h - goal) - Math.Max(0f, t - goal)) * (g.Ring != null && g.Ring[k] ? RingWeight : 1f);
                else if (Overburden(g, q, i, j, h)) useful += (h - Math.Max(t, q.Y)) * OverburdenWeight;
                else if (!g.Inner(i, j)) collateral += (h - t) * OutsideWeight;
                if (g.Inner(i, j)) collateral += Math.Max(0f, q.Y - q.Tol - t) - Math.Max(0f, q.Y - q.Tol - h);
                if (q.SeedNeeded && t <= q.Y + q.Eps) seedMade = true;
            }
            if (g.Ring != null && StrandsRing(q, after)) return float.MinValue;
            return useful - collateral + (seedMade ? SeedBonus : 0f);
        }

        // A vertex on the no-dig ring is lowered only by digs centred on its neighbours further in (its servers), by
        // a fraction f of the dig (0.58 at d = 1, 0.24 diagonally: a pit's corner), and a dig needs its hit at MinHitY
        // or higher. A server at height c finishes the ring goal with a dig at its own surface when c + delta f <= goal;
        // that dig takes the server to c + delta, so it must still be at MinHitY or higher, or another server must
        // remain. A server is viable while it is at or above MinHitY and not in the band between the two (where its own
        // dig would end it below MinHitY without finishing the goal). A dig that leaves a ring goal that had a viable
        // server with none is refused.
        private static bool StrandsRing(SwingQuery q, Dictionary<int, float> after)
        {
            var g = q.Grid;
            var spec = q.Spec;
            float H(int k) => after.TryGetValue(k, out var t) ? t : g.H[k];
            var checkedRing = new HashSet<int>();
            foreach (var kv in after)
            {
                var ci = kv.Key / g.Nj;
                var cj = kv.Key % g.Nj;
                for (var a = Math.Max(0, ci - 1); a <= Math.Min(g.Ni - 1, ci + 1); a++)
                for (var b = Math.Max(0, cj - 1); b <= Math.Min(g.Nj - 1, cj + 1); b++)
                {
                    var r = g.K(a, b);
                    if (!g.Ring[r] || float.IsNaN(q.Goals[r]) || !checkedRing.Add(r)) continue;
                    if (!(H(r) > q.Goals[r])) continue; // finished by this dig, or already
                    int before = 0, now = 0;
                    for (var u = Math.Max(0, a - 1); u <= Math.Min(g.Ni - 1, a + 1); u++)
                    for (var v = Math.Max(0, b - 1); v <= Math.Min(g.Nj - 1, b + 1); v++)
                    {
                        var c2 = g.K(u, v);
                        if (g.Ring[c2] || float.IsNaN(g.H[c2])) continue;
                        var d = (float)Math.Sqrt((u - a) * (u - a) + (v - b) * (v - b));
                        var f = (float)Math.Pow(1f - d * g.Scale / spec.DigRadius, spec.DigPower);
                        if (Viable(q, g.H[c2], q.Goals[r], f)) before++;
                        if (Viable(q, H(c2), q.Goals[r], f)) now++;
                    }
                    if (before > 0 && now == 0) return true;
                }
            }
            return false;
        }

        private static bool Viable(SwingQuery q, float c, float goal, float f)
        {
            if (c < q.MinHitY) return false;
            var finishes = c + q.Spec.DigDelta * f <= goal;
            return finishes || c + q.Spec.DigDelta >= q.MinHitY;
        }

        // The player's capsule cannot stand there: ground within CapsuleReach rises WallRise over the feet (a pit wall).
        private static bool AgainstWall(ISwingProbe probe, float x, float z, float feet)
        {
            for (var a = 0; a < 8; a++)
            {
                var r = a * Math.PI / 4;
                var h = probe.Ground(x + (float)Math.Sin(r) * CapsuleReach, z + (float)Math.Cos(r) * CapsuleReach);
                if (!float.IsNaN(h) && h > feet + WallRise) return true;
            }
            return false;
        }

        // Every vertex whose cell comes within AimError of the hit is a possible dig centre (the nearest one, and its
        // neighbours when the hit is near a cell's edge); the swing is allowed when a dig at any of them, with the
        // predicted hit height, keeps every vertex at or above its minimum. The aim is planned again from where the
        // walk stopped; Consider also checks the hits at the turn error's ends.
        public static bool Allowed(SwingQuery q, float hx, float hy, float hz)
        {
            var g = q.Grid;
            if (g.MinY == null) return true;
            var spec = q.Spec;
            g.Nearest(hx, hz, out var ni, out var nj);
            var half = 0.5f * g.Scale + AimError;
            var r = spec.DigRadius / g.Scale;
            var n = (int)Math.Ceiling(r);
            for (var ci = ni - 1; ci <= ni + 1; ci++)
            for (var cj = nj - 1; cj <= nj + 1; cj++)
            {
                if (Math.Abs(hx - g.X(ci)) > half || Math.Abs(hz - g.Z(cj)) > half) continue;
                if (ci < 0 || cj < 0 || ci >= g.Ni || cj >= g.Nj) return false;
                for (var i = ci - n; i <= ci + n; i++)
                for (var j = cj - n; j <= cj + n; j++)
                {
                    if (i < 0 || j < 0 || i >= g.Ni || j >= g.Nj) continue;
                    var k = g.K(i, j);
                    if (float.IsNaN(g.MinY[k]) || float.IsNaN(g.H[k])) continue;
                    var d = (float)Math.Sqrt((i - ci) * (i - ci) + (j - cj) * (j - cj));
                    if (d > r) continue;
                    var f = spec.DigPower > 0f ? (float)Math.Pow(1f - d / r, spec.DigPower) : 1f;
                    var t = hy + spec.DigDelta * f;
                    if (t < g.H[k] && t < g.MinY[k] - 1e-3f) return false;
                }
            }
            return true;
        }

        // Ground standing above a goal vertex within OverburdenReach: a sweep's first hit lands on it before the goal
        // (a pit's wall over its corner), so cutting it back is what lets the next swings reach the goal.
        private static bool Overburden(TerrainGrid g, SwingQuery q, int i, int j, float h)
        {
            var n = (int)Math.Ceiling(OverburdenReach / g.Scale);
            for (var a = Math.Max(0, i - n); a <= Math.Min(g.Ni - 1, i + n); a++)
            for (var b = Math.Max(0, j - n); b <= Math.Min(g.Nj - 1, j + n); b++)
            {
                var k = g.K(a, b);
                if (float.IsNaN(q.Goals[k]) || !(g.H[k] > q.Goals[k])) continue;
                if ((float)Math.Sqrt((a - i) * (a - i) + (b - j) * (b - j)) * g.Scale > OverburdenReach) continue;
                if (h > g.H[k] + 0.3f) return true;
            }
            return false;
        }

        /// <summary>The dig the game applies for a hit (TerrainComp.RaiseTerrain with digg_v3's settings).</summary>
        public static void ApplyDig(TerrainGrid g, SwingSpec spec, float hx, float hy, float hz, Action<int, float> set)
        {
            g.Nearest(hx, hz, out var ci, out var cj);
            var r = spec.DigRadius / g.Scale;
            var n = (int)Math.Ceiling(r);
            for (var i = ci - n; i <= ci + n; i++)
            for (var j = cj - n; j <= cj + n; j++)
            {
                if (i < 0 || j < 0 || i >= g.Ni || j >= g.Nj) continue;
                var d = (float)Math.Sqrt((i - ci) * (i - ci) + (j - cj) * (j - cj));
                if (d > r) continue;
                var f = spec.DigPower > 0f ? (float)Math.Pow(1f - d / r, spec.DigPower) : 1f;
                set(g.K(i, j), hy + spec.DigDelta * f);
            }
        }

        public static float DeltaAngle(float a, float b)
        {
            var d = (b - a) % 360f;
            if (d > 180f) d -= 360f;
            if (d < -180f) d += 360f;
            return d;
        }

        private static float Dist(float ax, float az, float bx, float bz)
        {
            var dx = ax - bx;
            var dz = az - bz;
            return (float)Math.Sqrt(dx * dx + dz * dz);
        }
    }

    /// <summary>
    ///     The dig order on a pit floor: a beam search over dig centres with digg_v3's RaiseTerrain on the measured grid
    ///     (a dig at centre c, hit at c's height, takes every vertex within 1.5 m to min(h, hit.y - 0.5 (1 - d/1.5)^0.5)).
    ///     A dig is legal when its hit is at MinHitY or higher, it keeps every protected vertex at or above its minimum,
    ///     and it cuts no ground that started below y. A state is dead when an unfinished goal has no centre left within
    ///     reach that can still be hit (all at or below MinHitY): nothing ever raises them again. The search returns the
    ///     first dig of the shortest sequence it finds that finishes every goal, or of the best state it reached when that
    ///     is better than now; the loop digs it, re-measures and searches again.
    /// </summary>
    internal static class PitOrder
    {
        // Simulated digs per decision, on the HTTP thread (no main-thread time). A count, not a clock, so a decision does
        // not depend on how busy the machine is.
        public const int NodeBudget = 750000;  // about 1.5 s
        public const int MaxAims = 12;          // aim points the stand search covers on a pit floor
        public const float PlanMargin = 0.05f;  // the model keeps hits and servers this far above MinHitY: a 2 degree turn moves the real hit by a few cm
        private const int Beam = 200;
        private const int Branch = 30;
        private const int MaxDepth = 120;
        private const float DeadCost = 1000f;

        private sealed class Node
        {
            public float[] H;
            public float Value;
        }

        // Where a hit may land around its centre (within the cell, SnapMargin from its edge): its height is the
        // surface there, so offsets toward higher or lower neighbours give the finer steps a narrow pit needs.
        private static readonly float[][] Offsets =
        {
            new[] { 0f, 0f }, new[] { 0.3f, 0f }, new[] { -0.3f, 0f }, new[] { 0f, 0.3f }, new[] { 0f, -0.3f },
            new[] { 0.25f, 0.25f }, new[] { 0.25f, -0.25f }, new[] { -0.25f, 0.25f }, new[] { -0.25f, -0.25f }
        };

        // The swing to make now among the allowed ones the stand search found: the one whose dig (as the game applies
        // it at its predicted hit) leaves a state from which the simulated sequence gets closest to done (done first,
        // then the least excess, then the stand with the best score). Null when none beats the state as it is.
        public static SwingPlan Pick(SwingQuery q, List<SwingPlan> candidates, int nodeBudget)
        {
            var g = q.Grid;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var rootValue = Value(q, g.H);
            if (rootValue <= 1e-4f || candidates.Count == 0) return null;
            // One candidate per dig centre and hit height: the best-scoring stand for it.
            var unique = new List<SwingPlan>();
            var keys = new List<int>();
            var heights = new List<float>();
            candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
            foreach (var c in candidates)
            {
                g.Nearest(c.HitX, c.HitZ, out var ci, out var cj);
                var k = g.K(ci, cj);
                var dup = false;
                for (var u = 0; u < unique.Count; u++)
                    if (keys[u] == k && Math.Abs(heights[u] - c.HitY) < 0.03f) { dup = true; break; }
                if (dup) continue;
                unique.Add(c);
                keys.Add(k);
                heights.Add(c.HitY);
            }
            SwingPlan best = null;
            var bestValue = float.MaxValue;
            var used = 0;
            for (var u = 0; u < unique.Count; u++)
            {
                var c = unique[u];
                var after = Dig(q, g.H, keys[u], c.HitY);
                if (after == null) continue;
                var left = nodeBudget - used;
                if (left <= 0) break;
                var v = SearchFrom(q, after, Math.Max(1, left / (unique.Count - u)), out var spent);
                used += spent;
                if (v < bestValue - 1e-4f) { bestValue = v; best = c; }
            }
            q.Log?.Invoke("  pit search: " + unique.Count + " swings, now " + rootValue.ToString("0.00") + ", best leads to " +
                          (best == null ? "none" : bestValue.ToString("0.00")) + " in " + clock.ElapsedMilliseconds + " ms, " + used + " digs");
            // Goals already out of reach now (no centre can ever serve them) stay out; a swing must not add to them.
            var deadNow = Math.Floor(rootValue / DeadCost);
            return best != null && bestValue < rootValue - 0.01f && Math.Floor(bestValue / DeadCost) <= deadNow ? best : null;
        }

        // The lowest value a beam search over modelled digs reaches from h within the budget (0: every goal done).
        private static float SearchFrom(SwingQuery q, float[] h0, int maxNodes, out int spent)
        {
            var g = q.Grid;
            spent = 0;
            var root = new Node { H = h0, Value = Value(q, h0) };
            if (root.Value <= 1e-4f) return 0f;
            var centres = new List<int>();
            for (var i = g.InnerI0; i <= g.InnerI1; i++)
            for (var j = g.InnerJ0; j <= g.InnerJ1; j++)
                if (!float.IsNaN(h0[g.K(i, j)])) centres.Add(g.K(i, j));
            var beam = new List<Node> { root };
            var best = root.Value;
            for (var depth = 0; depth < MaxDepth && beam.Count > 0; depth++)
            {
                if (spent > maxNodes) break;
                var next = new List<Node>();
                var seen = new HashSet<long>();
                foreach (var node in beam)
                {
                    var kids = new List<Node>();
                    foreach (var c in centres)
                    {
                        var seenHit = new List<float>();
                        foreach (var off in Offsets)
                        {
                            var hy = Surface(g, node.H, c, off[0], off[1]);
                            if (float.IsNaN(hy) || seenHit.Exists(v => Math.Abs(v - hy) < 0.03f)) continue;
                            seenHit.Add(hy);
                            var h = Dig(q, node.H, c, hy);
                            spent++;
                            if (h == null) continue;
                            kids.Add(new Node { H = h, Value = Value(q, h) });
                        }
                    }
                    kids.Sort((a, b) => a.Value.CompareTo(b.Value));
                    for (var k = 0; k < kids.Count && k < Branch; k++)
                    {
                        if (!seen.Add(Hash(kids[k].H))) continue;
                        if (kids[k].Value <= 1e-4f) return 0f;
                        next.Add(kids[k]);
                    }
                }
                next.Sort((a, b) => a.Value.CompareTo(b.Value));
                if (next.Count > Beam) next.RemoveRange(Beam, next.Count - Beam);
                if (next.Count > 0) best = Math.Min(best, next[0].Value);
                beam = next;
            }
            return best;
        }

        // A swing the order search may use: its dig, at the vertex nearest the hit, is legal in the model.
        public static bool Legal(SwingQuery q, float hx, float hy, float hz)
        {
            var g = q.Grid;
            g.Nearest(hx, hz, out var ci, out var cj);
            if (ci < 0 || cj < 0 || ci >= g.Ni || cj >= g.Nj) return false;
            return Dig(q, g.H, g.K(ci, cj), hy) != null;
        }

        // The surface height at offset (dx, dz) metres from vertex c: bilinear over the state's heights.
        private static float Surface(TerrainGrid g, float[] h, int c, float dx, float dz)
        {
            var fx = c / g.Nj + dx / g.Scale;
            var fz = c % g.Nj + dz / g.Scale;
            var i = (int)Math.Floor(fx);
            var j = (int)Math.Floor(fz);
            if (i < 0 || j < 0 || i + 1 >= g.Ni || j + 1 >= g.Nj) return float.NaN;
            float tx = fx - i, tz = fz - j;
            float a = h[g.K(i, j)], b = h[g.K(i + 1, j)], cc = h[g.K(i, j + 1)], d = h[g.K(i + 1, j + 1)];
            return (a * (1 - tx) + b * tx) * (1 - tz) + (cc * (1 - tx) + d * tx) * tz;
        }

        private static float[] Dig(SwingQuery q, float[] h, int c, float hy)
        {
            var g = q.Grid;
            var spec = q.Spec;
            if (float.IsNaN(hy) || hy < q.MinHitY + PlanMargin) return null;
            var ci = c / g.Nj;
            var cj = c % g.Nj;
            var r = spec.DigRadius / g.Scale;
            var n = (int)Math.Ceiling(r);
            float[] o = null;
            for (var i = Math.Max(0, ci - n); i <= Math.Min(g.Ni - 1, ci + n); i++)
            for (var j = Math.Max(0, cj - n); j <= Math.Min(g.Nj - 1, cj + n); j++)
            {
                var d = (float)Math.Sqrt((i - ci) * (i - ci) + (j - cj) * (j - cj));
                if (d > r) continue;
                var k = g.K(i, j);
                if (float.IsNaN(h[k])) continue;
                var f = spec.DigPower > 0f ? (float)Math.Pow(1f - d / r, spec.DigPower) : 1f;
                var t = hy + spec.DigDelta * f;
                if (!float.IsNaN(g.Base[k])) t = Math.Max(t, g.Base[k] - LevelLoop.ClampDepth);
                if (h[k] - t < 0.005f) continue;
                if (g.MinY != null && !float.IsNaN(g.MinY[k]) && t < g.MinY[k] - 1e-3f) return null;
                if (g.H0 != null && g.H0[k] < q.Y - q.Tol) return null;
                if (o == null) o = (float[])h.Clone();
                o[k] = t;
            }
            return o;
        }

        // Excess over the goals, plus DeadCost for every unfinished goal no centre can still serve.
        private static float Value(SwingQuery q, float[] h)
        {
            var g = q.Grid;
            var v = 0f;
            for (var k = 0; k < h.Length; k++)
            {
                var goal = q.Goals[k];
                if (float.IsNaN(goal) || !(h[k] > goal + 1e-4f)) continue;
                v += h[k] - goal;
                var gi = k / g.Nj;
                var gj = k % g.Nj;
                var served = false;
                for (var i = Math.Max(g.InnerI0, gi - 1); i <= Math.Min(g.InnerI1, gi + 1) && !served; i++)
                for (var j = Math.Max(g.InnerJ0, gj - 1); j <= Math.Min(g.InnerJ1, gj + 1); j++)
                {
                    var c = g.K(i, j);
                    // A server: a centre that can still be dug (its hit at MinHitY or higher, its dig legal).
                    if (float.IsNaN(h[c]) || h[c] < q.MinHitY + PlanMargin || Dig(q, h, c, h[c]) == null) continue;
                    served = true;
                    break;
                }
                if (!served) v += DeadCost;
            }
            return v;
        }

        private static long Hash(float[] h)
        {
            unchecked
            {
                long x = 1469598103934665603;
                foreach (var v in h)
                {
                    x ^= float.IsNaN(v) ? -1 : (long)Math.Round(v * 100f);
                    x *= 1099511628211;
                }
                return x;
            }
        }
    }

    /// <summary>
    ///     Attack.DoMeleeAttack against a heightfield (no pieces, no rocks): the origin is the feet plus
    ///     m_attackHeight up and m_attackOffset right (m_attackOriginJoint empty: the character transform); with
    ///     m_maxYAngle 0 the attack direction is the body's forward; a vertical sweep casts a sphere of
    ///     m_attackRayWidth every 4° from -angle/2 (up) to +angle/2 (down), distance range - width; the terrain
    ///     point is the first ray's hit (HitPointType First), the hits' average, or the closest.
    /// </summary>
    internal sealed class HeightfieldProbe : ISwingProbe
    {
        private readonly SwingSpec _s;
        private readonly Func<float, float, float> _ground;
        private static readonly float[][] Dirs = SphereDirs();

        public HeightfieldProbe(SwingSpec spec, Func<float, float, float> ground)
        {
            _s = spec;
            _ground = ground;
        }

        public float Ground(float x, float z) => _ground(x, z);

        public bool Predict(float sx, float sz, float feetY, float yawDeg, out float hx, out float hy, out float hz)
        {
            hx = hy = hz = float.NaN;
            var rad = yawDeg * Math.PI / 180.0;
            float fx = (float)Math.Sin(rad), fz = (float)Math.Cos(rad);
            float rx = fz, rz = -fx; // transform.right
            var ox = sx + rx * _s.Offset;
            var oy = feetY + _s.Height;
            var oz = sz + rz * _s.Offset;
            var half = _s.Angle / 2f;
            var r = _s.RayWidth;
            var len = r > 0f ? Math.Max(0f, _s.Range - r) : _s.Range;
            float sumX = 0, sumY = 0, sumZ = 0, bestT = float.MaxValue, cx = 0, cy = 0, cz = 0;
            var count = 0;
            for (var a = -half; a <= half; a += _s.StepDeg)
            {
                var ar = a * Math.PI / 180.0;
                float dx, dy, dz;
                if (_s.Vertical)
                {
                    // Quaternion.Euler(a, 0, 0) * forward = (0, -sin a, cos a), then the body's yaw.
                    var c = (float)Math.Cos(ar);
                    dx = fx * c;
                    dz = fz * c;
                    dy = -(float)Math.Sin(ar);
                }
                else
                {
                    var c = (float)Math.Cos(-ar);
                    var sn = (float)Math.Sin(-ar);
                    dx = fx * c + rx * sn;
                    dz = fz * c + rz * sn;
                    dy = 0f;
                }
                if (!Cast(ox, oy, oz, dx, dy, dz, r, len, out var px, out var py, out var pz, out var t)) continue;
                if (_s.Angle < 180f && (px - ox) * fx + (pz - oz) * fz <= 0f) continue;
                if (count == 0 && _s.HitPoint == 2)
                {
                    hx = px; hy = py; hz = pz;
                    return true;
                }
                count++;
                sumX += px; sumY += py; sumZ += pz;
                if (t < bestT) { bestT = t; cx = px; cy = py; cz = pz; }
            }
            if (count == 0) return false;
            if (_s.HitPoint == 0) { hx = cx; hy = cy; hz = cz; }
            else { hx = sumX / count; hy = sumY / count; hz = sumZ / count; }
            return true;
        }

        // First contact of a sphere (or a point when r == 0) moving from o along d with the ground.
        private bool Cast(float ox, float oy, float oz, float dx, float dy, float dz, float r, float len,
            out float px, out float py, out float pz, out float tHit)
        {
            px = py = pz = tHit = float.NaN;
            const float step = 0.02f;
            for (var t = 0f; t <= len + 1e-4f; t += step)
            {
                var cx = ox + dx * t;
                var cy = oy + dy * t;
                var cz = oz + dz * t;
                var deepest = 0f;
                var found = false;
                foreach (var u in r > 0f ? Dirs : new[] { new[] { 0f, 0f, 0f } })
                {
                    var sx = cx + u[0] * r;
                    var sy = cy + u[1] * r;
                    var sz = cz + u[2] * r;
                    var gh = _ground(sx, sz);
                    if (float.IsNaN(gh)) continue;
                    var pen = gh - sy;
                    if (pen < 0f || (found && pen <= deepest)) continue;
                    found = true;
                    deepest = pen;
                    px = sx;
                    py = gh;
                    pz = sz;
                }
                if (!found) continue;
                if (t == 0f)
                {
                    // Started inside the ground: Unity reports point zero; DoMeleeAttack uses origin + dir * range.
                    px = ox + dx * _s.Range;
                    pz = oz + dz * _s.Range;
                    py = oy + dy * _s.Range;
                }
                tHit = t;
                return true;
            }
            return false;
        }

        private static float[][] SphereDirs()
        {
            var list = new List<float[]>();
            // The lower hemisphere and the equator: a heightfield touches a moving sphere there.
            for (var el = -90; el <= 0; el += 30)
            {
                var e = el * Math.PI / 180.0;
                var ring = el == -90 ? 1 : 8;
                for (var a = 0; a < ring; a++)
                {
                    var az = a * 2 * Math.PI / ring;
                    list.Add(new[]
                    {
                        (float)(Math.Cos(e) * Math.Sin(az)), (float)Math.Sin(e), (float)(Math.Cos(e) * Math.Cos(az))
                    });
                }
            }
            return list.ToArray();
        }
    }
}

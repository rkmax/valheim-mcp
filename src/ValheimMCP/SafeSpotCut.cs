using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;
using TMPro;
using UnityEngine;
using UnityEngine.AI;

namespace ValheimMCP
{
    /// <summary>
    ///     The cut overlay: where walls would close every path for the agent types of the last check
    ///     The model is a 1 m grid over the 40 m disk around the
    ///     check's spot, one node per walkable layer of each column (the union of every agent's
    ///     navmesh), joined to its four neighbours when some agent's navmesh connects them, each
    ///     connection worth 1 m of wall. Sources are the outermost band of the disk and the check's
    ///     ring points; the sink is the level area the player stands on (navmesh nodes joined to the
    ///     spot within 1 m of the feet height). The minimum cut (<see cref="MinCut" />) is the shortest
    ///     set of walls on cell borders that leaves no route in that graph.
    ///
    ///     Navmesh queries run on the main thread, a few milliseconds per frame; the max flow runs on
    ///     a pool thread. Main thread only, except the solver job.
    /// </summary>
    internal static class SafeSpotCut
    {
        // ---- Definitions (normative); radius and band are SafeSpot.RingMax and SpotMaxVertical ----
        private const float MaxWall = 60f;

        // ---- Model choices ----
        private const float Cell = 1f;              // grid step; one connection across a cell border = Cell m of wall
        private const int MaxLayers = 8;            // walkable layers per column; more and the plan is unknown (graph_incomplete)
        private const int MaxColliderLayers = 16;   // surfaces followed down inside one collider
        private const float BelowHit = 0.05f;       // a re-cast starts this far under the previous hit
        private const int MaxNodes = 20000;         // ~5000 columns in the disk; past this the plan is unknown
        private const float RayTop = 3000f;         // below dungeon interiors (y ~5000)
        private const float RayBottom = -300f;
        private const float HitMerge = 0.5f;        // collider hits closer than this in a column are one surface
        private const float NodeMerge = 0.75f;      // samples of different agents closer than this are one node
        private const float SampleRadius = 1f;
        private const float SampleReach = 0.75f;    // a sample may lie this far sideways from the column centre
        private const float FastRise = 1.5f;        // steeper neighbours are checked with a path, not a raycast
        private const float RingSnap = 1.5f;
        private const double FrameBudgetMs = 4.0;
        private const float BuildTimeout = 30f;
        private const float PokeInterval = 0.5f;
        private const float WallHeight = 2f;        // drawn height of a wall over its higher end
        private const float WallLift = 0.1f;
        private const float WallWidth = 0.08f;
        private const double HeightMerge = 1.0;
        private const float LabelBelow = 135f;      // canvas units under the screen centre, below the check line

        private static readonly Color WallColor = new Color32(0x32, 0xAD, 0xE6, 0xFF);
        private static readonly Color MutedColor = new Color32(0xA0, 0xA0, 0xA0, 0xFF);

        private enum Phase
        {
            Tiles,
            Sample,
            Edges,
            Solve
        }

        private sealed class Node
        {
            public int Column;
            public float Y;
            public Vector3[] At;  // per agent of the build: its navmesh sample in this node
            public bool[] Has;
        }

        private sealed class Build
        {
            public int Gen;
            public Phase Phase;
            public SafeSpot.CheckContext Ctx;
            public List<SafeSpot.AgentCheck> Agents;
            public Vector3 Feet;
            public int R;
            public int[,] ColumnAt;
            public readonly List<Vector2Int> Columns = new List<Vector2Int>();
            public readonly List<List<int>> ColumnNodes = new List<List<int>>();
            public readonly List<Node> Nodes = new List<Node>();
            public readonly List<WallPiece> Pieces = new List<WallPiece>(); // per graph edge
            public CutGraph Graph;
            public int Cursor;
            public float StartedAt;
            public float NextPoll;
            public int Mask;
            public int WaterMask;
            public volatile bool Cancelled;
            public volatile bool Solved;
            public CutResult Result;
            public string Failure;
            public int PathCursor;  // next ring point to path from (agents in order, then their ring)
            public int PathAgent;
            public readonly List<IList<CutPoint>> RealPaths = new List<IList<CutPoint>>();
        }

        private static Build _build;
        private static int _gen;
        private static string _planJson;
        private static readonly List<SafeSpot.WorldLine> Lines = new List<SafeSpot.WorldLine>();
        private static readonly RaycastHit[] Hits = new RaycastHit[64];
        private static readonly Vector3[] Corners = new Vector3[64];
        private static readonly CutPoint[] CornerPoints = new CutPoint[64];
        private static NavMeshPath _path;

        private static TMP_Text _label;
        private static Func<string> _labelLine;
        private static float _labelUntil;

        /// <summary>The CutPlan JSON for safety_state, or null when the cut is off.</summary>
        public static string PlanJson => _planJson;

        /// <summary>Drop any plan in progress and start one for this check (null: no check yet).</summary>
        public static void Begin(SafeSpot.CheckContext ctx)
        {
            Cancel();
            HideWalls();
            if (ctx == null)
            {
                Publish("unknown", "no_check", null, null, null);
                return;
            }
            // Every agent of the check's set is cut, or the plan is unknown (CutRules.Precheck).
            var agents = ctx.Agents;
            var states = agents.ConvertAll(a => new CutAgentState { Evaluated = a.Evaluated && a.Ready, Reachable = a.Reachable });
            var early = CutRules.Precheck(ctx.Verdict, states, out var why);
            if (early != null)
            {
                Publish(early, why, early == "already_safe" ? 0f : (float?)null, null, agents);
                return;
            }
            var nav = Pathfinding.instance;
            if (nav == null)
            {
                Publish("unknown", "navmesh_not_ready", null, null, agents);
                return;
            }

            var b = new Build
            {
                Gen = ++_gen, Phase = Phase.Tiles, Ctx = ctx, Agents = agents, Feet = ctx.Feet,
                R = Mathf.CeilToInt(SafeSpot.RingMax / Cell), StartedAt = Time.unscaledTime,
                Mask = nav.m_layers.value, WaterMask = nav.m_waterLayers.value
            };
            if (agents.Exists(a => a.CanSwim)) b.Mask |= b.WaterMask;
            var size = 2 * b.R + 1;
            b.ColumnAt = new int[size, size];
            for (var i = -b.R; i <= b.R; i++)
            for (var j = -b.R; j <= b.R; j++)
            {
                b.ColumnAt[i + b.R, j + b.R] = -1;
                if ((i * i + j * j) * Cell * Cell > SafeSpot.RingMax * SafeSpot.RingMax) continue;
                b.ColumnAt[i + b.R, j + b.R] = b.Columns.Count;
                b.Columns.Add(new Vector2Int(i, j));
                b.ColumnNodes.Add(new List<int>(1));
            }
            _build = b;
            Publish("unknown", "computing", null, null, agents);
        }

        /// <summary>Cut switched off: stop, drop the plan and the overlay.</summary>
        public static void Clear()
        {
            Cancel();
            HideWalls();
            _planJson = null;
            _labelLine = null;
            if (_label != null && _label.gameObject.activeSelf) _label.gameObject.SetActive(false);
        }

        /// <summary>Advance a plan in progress and the label. Every frame while cut is on.</summary>
        public static void Tick()
        {
            var b = _build;
            if (b != null)
            {
                if (Player.m_localPlayer == null || Pathfinding.instance == null)
                {
                    Cancel();
                    HideWalls();
                    Publish("unknown", "not_in_game", null, null, b.Agents);
                }
                else
                {
                    try
                    {
                        Advance(b, Pathfinding.instance);
                    }
                    catch (Exception e)
                    {
                        Cancel();
                        Plugin.Log?.LogWarning("Safe-spot cut failed: " + e);
                        Publish("unknown", "error", null, null, b.Agents);
                    }
                }
            }
            UpdateLabel();
        }

        private static void Cancel()
        {
            if (_build != null) _build.Cancelled = true;
            _build = null;
        }

        // ---------------------------------------------------------------- build

        private static void Advance(Build b, Pathfinding nav)
        {
            var now = Time.unscaledTime;
            if (b.Phase == Phase.Solve)
            {
                // While the solver runs, find the real path from every ring point (the guard in Finish).
                var pathsDone = CollectPaths(b, nav);
                if (!pathsDone && now - b.StartedAt > BuildTimeout)
                {
                    Cancel();
                    Publish("unknown", "timeout", null, null, b.Agents);
                    return;
                }
                if (b.Solved && pathsDone) Finish(b);
                return;
            }
            if (now - b.StartedAt > BuildTimeout)
            {
                Cancel();
                Publish("unknown", "timeout", null, null, b.Agents);
                return;
            }
            // Keep the tiles alive (they time out 30 s after the last poke) and wait until all are built.
            if (now >= b.NextPoll)
            {
                b.NextPoll = now + PokeInterval;
                var ready = true;
                foreach (var a in b.Agents) ready &= SafeSpot.PokeTiles(nav, a);
                if (b.Phase == Phase.Tiles)
                {
                    if (ready) b.Phase = Phase.Sample;
                    else if (now - b.StartedAt >= SafeSpot.BudgetSeconds)
                    {
                        Cancel();
                        Publish("unknown", "navmesh_not_ready", null, null, b.Agents);
                    }
                    return;
                }
            }
            if (b.Phase == Phase.Tiles) return;

            if (_path == null) _path = new NavMeshPath();
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed.TotalMilliseconds < FrameBudgetMs)
            {
                if (b.Phase == Phase.Sample)
                {
                    if (b.Cursor < b.Columns.Count)
                    {
                        if (!SampleColumn(b, b.Cursor++))
                        {
                            Cancel();
                            Publish("unknown", "graph_incomplete", null, null, b.Agents);
                            return;
                        }
                        if (b.Nodes.Count > MaxNodes)
                        {
                            Cancel();
                            Publish("unknown", "graph_too_large", null, null, b.Agents);
                            return;
                        }
                        continue;
                    }
                    b.Phase = Phase.Edges;
                    b.Cursor = 0;
                    b.Graph = new CutGraph(b.Nodes.Count);
                }
                if (b.Cursor < b.Columns.Count)
                {
                    ConnectColumn(b, b.Cursor++);
                    continue;
                }
                StartSolve(b);
                return;
            }
        }

        // The real path (same query as the check) from each ring point of each agent to its spot,
        // within the frame budget. True when every ring point has been tried.
        private static bool CollectPaths(Build b, Pathfinding nav)
        {
            var clock = Stopwatch.StartNew();
            var route = new List<Vector3>();
            while (b.PathAgent < b.Agents.Count)
            {
                var a = b.Agents[b.PathAgent];
                if (!a.SpotOnMesh || b.PathCursor >= a.Ring.Count)
                {
                    b.PathAgent++;
                    b.PathCursor = 0;
                    continue;
                }
                if (clock.Elapsed.TotalMilliseconds >= FrameBudgetMs) return false;
                route.Clear();
                if (nav.GetPath(a.Ring[b.PathCursor++], a.Spot, route, a.Type, requireFullPath: true, cleanup: true, havePath: true)
                    && route.Count > 0)
                {
                    var path = new List<CutPoint>(route.Count);
                    foreach (var v in route) path.Add(Point(v));
                    b.RealPaths.Add(path);
                }
            }
            return true;
        }

        // The walkable layers of one column: every collider surface the navmesh builder sees (the
        // same layers as Pathfinding.BuildTile), sampled on each agent's navmesh. False when the column
        // has layers the graph cannot hold, so the plan must not claim to close every route.
        private static bool SampleColumn(Build b, int column)
        {
            var c = b.Columns[column];
            var x = b.Feet.x + c.x * Cell;
            var z = b.Feet.z + c.y * Cell;
            var count = Physics.RaycastNonAlloc(new Vector3(x, RayTop, z), Vector3.down, Hits, RayTop - RayBottom, b.Mask);
            if (count >= Hits.Length) return false; // the buffer may have dropped colliders
            var surfaces = new List<KeyValuePair<float, bool>>(); // height, water
            for (var i = 0; i < count; i++)
            {
                var collider = Hits[i].collider;
                var water = collider != null && ((1 << collider.gameObject.layer) & b.WaterMask) != 0;
                var y = Hits[i].point.y;
                AddSurface(surfaces, y, water);
                if (collider == null) continue;
                // PhysX returns one hit per collider: follow the same collider down from just under each
                // hit, for a ledge or ground under an overhang of the same mesh.
                for (var k = 0;; k++)
                {
                    var from = y - BelowHit;
                    if (from <= RayBottom || !collider.Raycast(new Ray(new Vector3(x, from, z), Vector3.down), out var under, from - RayBottom))
                        break;
                    if (k == MaxColliderLayers) return false;
                    y = under.point.y;
                    AddSurface(surfaces, y, water);
                }
            }
            var feetY = b.Feet.y;
            surfaces.Sort((p, q) => Mathf.Abs(p.Key - feetY).CompareTo(Mathf.Abs(q.Key - feetY)));

            var nodes = b.ColumnNodes[column];
            for (var ai = 0; ai < b.Agents.Count; ai++)
            {
                var a = b.Agents[ai];
                var filter = a.Filter;
                foreach (var s in surfaces)
                {
                    if (s.Value && !a.CanSwim) continue;
                    var qy = s.Value ? s.Key - a.SwimDepth : s.Key;
                    if (!NavMesh.SamplePosition(new Vector3(x, qy, z), out var hit, SampleRadius, filter)) continue;
                    var p = hit.position;
                    if (Mathf.Abs(p.x - x) > SampleReach || Mathf.Abs(p.z - z) > SampleReach) continue;
                    // The layer of another agent at this height, unless this agent already has this
                    // navmesh region here (two hits snapped onto it). A second region of the same agent
                    // at about the same height is a layer of its own.
                    Node into = null;
                    var bestDy = float.PositiveInfinity;
                    var taken = false;
                    foreach (var ni in nodes)
                    {
                        var n = b.Nodes[ni];
                        var dy = Mathf.Abs(n.Y - p.y);
                        if (dy > NodeMerge) continue;
                        if (n.Has[ai])
                        {
                            if (Connected(a, n.At[ai], p))
                            {
                                taken = true;
                                break;
                            }
                            continue;
                        }
                        if (dy >= bestDy) continue;
                        bestDy = dy;
                        into = n;
                    }
                    if (taken) continue;
                    if (into == null)
                    {
                        if (nodes.Count >= MaxLayers) return false;
                        into = new Node { Column = column, Y = p.y, At = new Vector3[b.Agents.Count], Has = new bool[b.Agents.Count] };
                        nodes.Add(b.Nodes.Count);
                        b.Nodes.Add(into);
                    }
                    into.At[ai] = p;
                    into.Has[ai] = true;
                }
            }
            return true;
        }

        private static void AddSurface(List<KeyValuePair<float, bool>> surfaces, float y, bool water)
        {
            foreach (var s in surfaces)
                if (s.Value == water && Mathf.Abs(s.Key - y) < HitMerge) return;
            surfaces.Add(new KeyValuePair<float, bool>(y, water));
        }

        // Edges to the +x and +z neighbour columns: two nodes connect when some agent's navmesh joins
        // its samples in both within a short local path.
        private static void ConnectColumn(Build b, int column)
        {
            var c = b.Columns[column];
            for (var axis = 0; axis < 2; axis++)
            {
                var ni = c.x + (axis == 0 ? 1 : 0);
                var nj = c.y + (axis == 1 ? 1 : 0);
                if (ni > b.R || nj > b.R) continue;
                var other = b.ColumnAt[ni + b.R, nj + b.R];
                if (other < 0) continue;
                foreach (var u in b.ColumnNodes[column])
                foreach (var v in b.ColumnNodes[other])
                {
                    var nu = b.Nodes[u];
                    var nv = b.Nodes[v];
                    var joined = false;
                    for (var ai = 0; ai < b.Agents.Count && !joined; ai++)
                        if (nu.Has[ai] && nv.Has[ai] && Connected(b.Agents[ai], nu.At[ai], nv.At[ai]))
                            joined = true;
                    if (!joined) continue;
                    b.Graph.AddEdge(u, v, Cell);
                    // The wall stands on the border between the two columns.
                    b.Pieces.Add(new WallPiece
                    {
                        Axis = axis, Line = axis == 0 ? c.x + 1 : c.y + 1, Start = axis == 0 ? c.y : c.x,
                        Low = Mathf.Min(nu.Y, nv.Y), High = Mathf.Max(nu.Y, nv.Y)
                    });
                }
            }
        }

        // A straight navmesh raycast that meets no edge (same polygon chain), or else a complete path
        // that stays local (CutRules.IsLocalPath). NavMesh.Raycast stops at tile borders, where
        // Valheim stitches tiles with links, so the path covers those; the path also tells a ledge
        // above from the ground below it.
        private static bool Connected(SafeSpot.AgentCheck a, Vector3 p, Vector3 q)
        {
            var filter = a.Filter;
            if (Mathf.Abs(p.y - q.y) <= FastRise && !NavMesh.Raycast(p, q, out _, filter)) return true;
            if (!NavMesh.CalculatePath(p, q, filter, _path) || _path.status != NavMeshPathStatus.PathComplete) return false;
            var n = _path.GetCornersNonAlloc(Corners);
            if (n == 0 || n >= Corners.Length) return false; // a full buffer may have dropped corners
            for (var i = 0; i < n; i++) CornerPoints[i] = Point(Corners[i]);
            return CutRules.IsLocalPath(CornerPoints, n, Point(p), Point(q));
        }

        private static CutPoint Point(Vector3 v)
        {
            return new CutPoint(v.x, v.y, v.z);
        }

        private static void StartSolve(Build b)
        {
            var g = b.Graph;
            var feet = b.Feet;

            // Sources: the outermost band of the disk (navmesh at the 40 m boundary) and the ring points.
            var sources = new List<int>();
            var band = SafeSpot.RingMax - Cell;
            for (var ci = 0; ci < b.Columns.Count; ci++)
            {
                var c = b.Columns[ci];
                if ((c.x * c.x + c.y * c.y) * Cell * Cell > band * band) sources.AddRange(b.ColumnNodes[ci]);
            }
            foreach (var a in b.Agents)
            foreach (var p in a.Ring)
            {
                var n = NodeNear(b, p, RingSnap);
                if (n >= 0) sources.Add(n);
            }

            // Sink: the spot's node and the level area joined to it (within SpotMaxVertical of the feet).
            var spot = NodeNear(b, feet, SafeSpot.SpotMaxVertical);
            if (spot < 0)
            {
                Cancel();
                Publish("unknown", "spot_not_on_navmesh", null, null, b.Agents);
                return;
            }
            var nodes = b.Nodes;
            var sinks = MinCut.Flood(g, new[] { spot }, i => Mathf.Abs(nodes[i].Y - feet.y) <= SafeSpot.SpotMaxVertical);

            b.Phase = Phase.Solve;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    b.Result = MinCut.Solve(g, sources, sinks, MaxWall, () => b.Cancelled);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception e)
                {
                    b.Failure = e.Message;
                }
                b.Solved = true;
            });
        }

        // The node of the column under p whose height is nearest p.y, within maxDy.
        private static int NodeNear(Build b, Vector3 p, float maxDy)
        {
            var i = Mathf.RoundToInt((p.x - b.Feet.x) / Cell);
            var j = Mathf.RoundToInt((p.z - b.Feet.z) / Cell);
            if (i < -b.R || i > b.R || j < -b.R || j > b.R) return -1;
            var column = b.ColumnAt[i + b.R, j + b.R];
            if (column < 0) return -1;
            var best = -1;
            var bestDy = maxDy;
            foreach (var n in b.ColumnNodes[column])
            {
                var dy = Mathf.Abs(b.Nodes[n].Y - p.y);
                if (dy > bestDy) continue;
                bestDy = dy;
                best = n;
            }
            return best;
        }

        private static void Finish(Build b)
        {
            if (_build != b || b.Cancelled) return;
            _build = null;
            var r = b.Result;
            if (b.Failure != null || r == null)
            {
                Plugin.Log?.LogWarning("Safe-spot cut solver failed: " + b.Failure);
                Publish("unknown", "error", null, null, b.Agents);
                return;
            }
            if (!r.Separable)
            {
                Publish("no_cut", "level_ground", null, null, b.Agents); // the level area runs past 40 m
                return;
            }
            if (r.Exceeded)
            {
                Publish("no_cut", "too_long", null, null, b.Agents);
                return;
            }
            if (r.Edges.Count == 0)
            {
                // The check found a path the 1 m model does not have: say so instead of "safe".
                Publish("unknown", "model_missed_path", null, null, b.Agents);
                return;
            }
            var pieces = new List<WallPiece>();
            foreach (var e in r.Edges) pieces.Add(b.Pieces[e]);
            var walls = MinCut.MergeWalls(pieces, HeightMerge);
            // The graph is exact for itself only: a route it missed leaves the plan too small.
            // Every real path from a ring point to the spot must cross a wall of the plan.
            if (!CutGuard.AllPathsBlocked(b.RealPaths, WallSegments(b, walls), CutGuard.VerticalTolerance))
            {
                Publish("unknown", "model_missed_path", null, null, b.Agents);
                return;
            }
            ShowWalls(b, walls);
            Publish("ok", null, (float)r.Total, ToSegments(b, walls), b.Agents);
        }

        // ---------------------------------------------------------------- plan + overlay

        // Corner k of the grid lies half a cell before column k.
        private static float CornerX(Build b, int k) => b.Feet.x + (k - 0.5f) * Cell;
        private static float CornerZ(Build b, int k) => b.Feet.z + (k - 0.5f) * Cell;

        private static void WallEnds(Build b, Wall w, out Vector3 from, out Vector3 to)
        {
            if (w.Axis == 0)
            {
                var x = CornerX(b, w.Line);
                from = new Vector3(x, (float)w.LowFrom, CornerZ(b, w.From));
                to = new Vector3(x, (float)w.LowTo, CornerZ(b, w.To));
            }
            else
            {
                var z = CornerZ(b, w.Line);
                from = new Vector3(CornerX(b, w.From), (float)w.LowFrom, z);
                to = new Vector3(CornerX(b, w.To), (float)w.LowTo, z);
            }
        }

        private static List<CutSegment> WallSegments(Build b, List<Wall> walls)
        {
            var list = new List<CutSegment>();
            foreach (var w in walls)
            {
                WallEnds(b, w, out var from, out var to);
                list.Add(new CutSegment
                {
                    X1 = from.x, Z1 = from.z, X2 = to.x, Z2 = to.z,
                    YLow = Math.Min(w.LowFrom, w.LowTo), YHigh = Math.Max(w.HighFrom, w.HighTo)
                });
            }
            return list;
        }

        private static List<KeyValuePair<Vector3, Vector3>> ToSegments(Build b, List<Wall> walls)
        {
            var list = new List<KeyValuePair<Vector3, Vector3>>();
            foreach (var w in walls)
            {
                WallEnds(b, w, out var from, out var to);
                list.Add(new KeyValuePair<Vector3, Vector3>(from, to));
            }
            return list;
        }

        // Each wall as an open frame: up at one end, along the top, down at the other.
        private static void ShowWalls(Build b, List<Wall> walls)
        {
            HideWalls();
            for (var i = 0; i < walls.Count; i++)
            {
                var w = walls[i];
                WallEnds(b, w, out var from, out var to);
                var topFrom = from;
                topFrom.y = (float)w.HighFrom + WallHeight;
                var topTo = to;
                topTo.y = (float)w.HighTo + WallHeight;
                from.y += WallLift;
                to.y += WallLift;
                var line = new SafeSpot.WorldLine("valheimmcp_safe_cut_" + i, WallColor, WallWidth);
                line.Show(new List<Vector3> { from, topFrom, topTo, to });
                Lines.Add(line);
            }
        }

        private static void HideWalls()
        {
            foreach (var line in Lines) line.Hide();
            Lines.Clear();
        }

        private static void Publish(string status, string reason, float? total,
            List<KeyValuePair<Vector3, Vector3>> segments, List<SafeSpot.AgentCheck> agents)
        {
            var sb = new StringBuilder();
            sb.Append("{\"status\":").Append(Json.Str(status));
            if (reason != null) sb.Append(",\"reason\":").Append(Json.Str(reason));
            sb.Append(",\"totalLength\":").Append(total.HasValue ? N(total.Value) : "null").Append(",\"segments\":[");
            if (segments != null)
                for (var i = 0; i < segments.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"a\":").Append(P(segments[i].Key)).Append(",\"b\":").Append(P(segments[i].Value)).Append('}');
                }
            sb.Append("],\"agents\":[");
            if (agents != null)
                for (var i = 0; i < agents.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(Json.Str(agents[i].Type.ToString()));
                }
            sb.Append("]}");
            _planJson = sb.ToString();

            // The label: the wall total stays while the walls are shown; anything else for a few seconds.
            switch (status)
            {
                case "ok":
                    var walls = N0(total ?? 0f);
                    _labelLine = () => Colored(WallColor, Lang.T("WALLS ", "MUROS ") + walls + " m");
                    _labelUntil = float.PositiveInfinity;
                    break;
                case "already_safe":
                    _labelLine = () => Colored(MutedColor, Lang.T("CUT - ALREADY SAFE", "CORTE - YA ES SEGURO"));
                    _labelUntil = Time.unscaledTime + SafeSpot.ShowSeconds;
                    break;
                case "no_cut":
                    _labelLine = () => Colored(MutedColor, reason == "level_ground"
                        ? Lang.T("CUT - LEVEL GROUND, NO CUT", "CORTE - TERRENO PLANO, SIN CORTE")
                        : Lang.T("CUT - OVER ", "CORTE - MÁS DE ") + N0(MaxWall) + " m");
                    _labelUntil = Time.unscaledTime + SafeSpot.ShowSeconds;
                    break;
                default:
                    _labelLine = () => Colored(MutedColor, reason == "computing"
                        ? Lang.T("CUT - COMPUTING", "CORTE - CALCULANDO")
                        : Lang.T("CUT - UNKNOWN - ", "CORTE - DESCONOCIDO - ") + Lang.Reason(reason));
                    _labelUntil = reason == "computing" ? float.PositiveInfinity : Time.unscaledTime + SafeSpot.ShowSeconds;
                    break;
            }
        }

        private static void UpdateLabel()
        {
            var show = _labelLine != null && Time.unscaledTime < _labelUntil && Player.m_localPlayer != null &&
                       Hud.instance != null && Hud.instance.IsVisible();
            if (!show)
            {
                if (_label != null && _label.gameObject.activeSelf) _label.gameObject.SetActive(false);
                return;
            }
            if (_label == null && (_label = SafeSpot.CloneCenterText("valheimmcp_safe_cut", -LabelBelow)) == null) return;
            if (!_label.gameObject.activeSelf) _label.gameObject.SetActive(true);
            var line = _labelLine();
            if (_label.text != line) _label.text = line;
        }

        private static string Colored(Color color, string text)
        {
            return "<color=#" + ColorUtility.ToHtmlStringRGB(color) + ">" + text + "</color>";
        }

        private static string P(Vector3 v)
        {
            return "{\"x\":" + N(v.x) + ",\"y\":" + N(v.y) + ",\"z\":" + N(v.z) + "}";
        }

        private static string N(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return "null";
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static string N0(float v)
        {
            return v.ToString("0", CultureInfo.InvariantCulture);
        }
    }
}

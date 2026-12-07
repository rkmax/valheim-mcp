using System;
using System.Collections.Generic;

namespace ValheimMCP
{
    /// <summary>
    ///     Undirected graph whose edges carry a capacity (metres of wall across that connection).
    ///     Free of Unity types: tests/SafeSpotCutTests compiles this file on its own.
    /// </summary>
    internal sealed class CutGraph
    {
        private readonly List<int> _u = new List<int>();
        private readonly List<int> _v = new List<int>();
        private readonly List<double> _capacity = new List<double>();

        public CutGraph(int nodes = 0)
        {
            NodeCount = nodes;
        }

        public int NodeCount { get; private set; }
        public int EdgeCount => _u.Count;

        public int AddNode()
        {
            return NodeCount++;
        }

        public int AddEdge(int u, int v, double capacity)
        {
            if (u < 0 || u >= NodeCount || v < 0 || v >= NodeCount) throw new ArgumentOutOfRangeException(nameof(u));
            if (!(capacity >= 0)) throw new ArgumentOutOfRangeException(nameof(capacity));
            _u.Add(u);
            _v.Add(v);
            _capacity.Add(capacity);
            return _u.Count - 1;
        }

        public int U(int edge) => _u[edge];
        public int V(int edge) => _v[edge];
        public double Capacity(int edge) => _capacity[edge];
    }

    internal sealed class CutResult
    {
        /// <summary>False when a node is both a source and a sink: no finite cut exists.</summary>
        public bool Separable = true;

        /// <summary>The flow passed <c>limit</c> before it was maximal; Total is then a lower bound and Edges is empty.</summary>
        public bool Exceeded;

        /// <summary>Sum of the cut edges' capacities, equal to the maximum flow.</summary>
        public double Total;

        /// <summary>Edges (indices into the graph) with one end on the source side and the other on the sink side.</summary>
        public readonly List<int> Edges = new List<int>();

        /// <summary>Nodes reachable from the sources in the residual graph.</summary>
        public bool[] SourceSide;
    }

    /// <summary>A unit piece of wall on a grid line: between corner Start and Start + 1 along that line.</summary>
    internal struct WallPiece
    {
        public int Axis;   // 0: the line runs along z at corner x = Line; 1: along x at corner z = Line
        public int Line;
        public int Start;
        public double Low;
        public double High;
    }

    /// <summary>Collinear adjacent pieces merged into one straight wall from corner From to corner To.</summary>
    internal sealed class Wall
    {
        public int Axis;
        public int Line;
        public int From;
        public int To;
        public double LowFrom, HighFrom, LowTo, HighTo;
    }

    /// <summary>What the check left for one agent type of its set, as the cut needs it.</summary>
    internal struct CutAgentState
    {
        public bool Evaluated; // its tiles were ready and the check ran its queries
        public bool Reachable;
    }

    internal struct CutPoint
    {
        public double X, Y, Z;

        public CutPoint(double x, double y, double z)
        {
            X = x;
            Y = y;
            Z = z;
        }
    }

    /// <summary>The cut's decisions that need no navmesh: when to build a graph, and which paths are local.</summary>
    internal static class CutRules
    {
        // A navmesh path between the samples of two neighbouring columns counts as their connection
        // only while it stays local. Samples sit within 0.75 m of their column centres, so the two
        // are 0.5-2.5 m apart horizontally; a corridor of 1.5 m around the segment between them lets
        // a path step round an obstacle on the cell border (half a cell plus an agent radius) but not
        // walk to a ramp a few metres away. Such a detour needs no edge of its own: it crosses other
        // columns, whose nodes and edges already carry it, so a direct edge would only join a ledge
        // to the ground below it and put walls on the cliff edge. The length bound says the same along
        // the path: for the shortest gap (1 m) it allows a corner about 0.85 m off the line.
        public const double LocalFactor = 1.5;
        public const double LocalSlack = 0.5;
        public const double LocalCorridor = 1.5;
        public const double EndTolerance = 0.5;

        /// <summary>
        ///     Status of a cut before any graph is built, or null to build one. Every agent of the
        ///     check's set must have been evaluated: a plan without one of them would show walls with
        ///     that agent's routes left open, so it is unknown (navmesh_not_ready), never ok.
        /// </summary>
        public static string Precheck(string verdict, IList<CutAgentState> agents, out string reason)
        {
            reason = null;
            if (verdict == "unknown" || agents.Count == 0)
            {
                reason = "check_unknown";
                return "unknown";
            }
            var reachable = false;
            foreach (var a in agents)
            {
                if (!a.Evaluated)
                {
                    reason = "navmesh_not_ready";
                    return "unknown";
                }
                reachable |= a.Reachable;
            }
            return reachable ? null : "already_safe";
        }

        /// <summary>
        ///     Whether the path corners [0, count) from p end at q and stay local to the segment p-q
        ///     (see <see cref="LocalFactor" />).
        /// </summary>
        public static bool IsLocalPath(IList<CutPoint> corners, int count, CutPoint p, CutPoint q)
        {
            if (count <= 0 || count > corners.Count || Distance(corners[count - 1], q) >= EndTolerance) return false;
            var length = Distance(p, corners[0]);
            for (var i = 1; i < count; i++) length += Distance(corners[i - 1], corners[i]);
            if (length > LocalFactor * Distance(p, q) + LocalSlack) return false;
            for (var i = 0; i < count; i++)
                if (DistanceToSegment(corners[i], p, q) > LocalCorridor) return false;
            return true;
        }

        private static double Distance(CutPoint a, CutPoint b)
        {
            double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        private static double DistanceToSegment(CutPoint c, CutPoint p, CutPoint q)
        {
            double ux = q.X - p.X, uy = q.Y - p.Y, uz = q.Z - p.Z;
            var len2 = ux * ux + uy * uy + uz * uz;
            var t = len2 > 0 ? ((c.X - p.X) * ux + (c.Y - p.Y) * uy + (c.Z - p.Z) * uz) / len2 : 0;
            t = Math.Max(0, Math.Min(1, t));
            return Distance(c, new CutPoint(p.X + t * ux, p.Y + t * uy, p.Z + t * uz));
        }
    }

    /// <summary>A planned wall in world coordinates: a horizontal segment and the heights it stands between.</summary>
    internal struct CutSegment
    {
        public double X1, Z1, X2, Z2;
        public double YLow, YHigh;
    }

    /// <summary>Checks a plan against the real navmesh paths the check found.</summary>
    internal static class CutGuard
    {
        /// <summary>A path whose crossing is this far above or below the wall's heights passes another level.</summary>
        public const double VerticalTolerance = 2.0;

        /// <summary>
        ///     Whether a leg a-b crosses the wall in the horizontal plane at a height within the wall's
        ///     band (plus <paramref name="tolerance" />), the height taken on the leg at the crossing.
        /// </summary>
        public static bool LegCrossesWall(CutPoint a, CutPoint b, CutSegment w, double tolerance)
        {
            double rx = b.X - a.X, rz = b.Z - a.Z, sx = w.X2 - w.X1, sz = w.Z2 - w.Z1;
            var den = rx * sz - rz * sx;
            if (Math.Abs(den) < 1e-12) return false; // parallel legs do not cross a wall
            double qx = w.X1 - a.X, qz = w.Z1 - a.Z;
            var t = (qx * sz - qz * sx) / den; // along the leg
            var u = (qx * rz - qz * rx) / den; // along the wall
            const double eps = 1e-9;
            if (t < -eps || t > 1 + eps || u < -eps || u > 1 + eps) return false;
            var y = a.Y + t * (b.Y - a.Y);
            return y >= w.YLow - tolerance && y <= w.YHigh + tolerance;
        }

        /// <summary>Whether some leg of the path corners [0, count) crosses some wall.</summary>
        public static bool PathBlocked(IList<CutPoint> corners, int count, IList<CutSegment> walls, double tolerance)
        {
            for (var i = 1; i < count; i++)
            foreach (var w in walls)
                if (LegCrossesWall(corners[i - 1], corners[i], w, tolerance)) return true;
            return false;
        }

        /// <summary>
        ///     True when every path is blocked by the plan. A path of fewer than two corners cannot be
        ///     checked and counts as open, so the plan is not published as ok.
        /// </summary>
        public static bool AllPathsBlocked(IEnumerable<IList<CutPoint>> paths, IList<CutSegment> walls, double tolerance)
        {
            foreach (var path in paths)
                if (!PathBlocked(path, path.Count, walls, tolerance)) return false;
            return true;
        }
    }

    /// <summary>Minimum s-t cut by max flow (Dinic), plus the wall merge for drawing it.</summary>
    internal static class MinCut
    {
        private const double Eps = 1e-9;
        private const double Inf = 1e18;

        /// <summary>
        ///     Minimum cut separating every source from every sink. Each undirected edge is a pair of
        ///     arcs of its capacity in both directions; a super source feeds the sources and the sinks
        ///     drain into a super sink with unbounded arcs. The cut is read from the residual graph
        ///     after the maximum flow: edges from the nodes still reachable from the sources to the
        ///     rest. Stops early once the flow passes <paramref name="limit" />.
        /// </summary>
        public static CutResult Solve(CutGraph g, IEnumerable<int> sources, IEnumerable<int> sinks,
            double limit = double.PositiveInfinity, Func<bool> cancelled = null)
        {
            var n = g.NodeCount;
            var result = new CutResult { SourceSide = new bool[n] };
            var isSource = new bool[n];
            var isSink = new bool[n];
            var srcList = new List<int>();
            var sinkList = new List<int>();
            foreach (var s in sources)
                if (!isSource[s])
                {
                    isSource[s] = true;
                    srcList.Add(s);
                }
            foreach (var t in sinks)
                if (!isSink[t])
                {
                    isSink[t] = true;
                    sinkList.Add(t);
                }
            for (var i = 0; i < n; i++)
                if (isSource[i] && isSink[i])
                {
                    result.Separable = false;
                    return result;
                }

            var flow = new Dinic(n + 2, g.EdgeCount * 2 + (srcList.Count + sinkList.Count) * 2);
            int superSource = n, superSink = n + 1;
            for (var e = 0; e < g.EdgeCount; e++) flow.AddPair(g.U(e), g.V(e), g.Capacity(e), g.Capacity(e));
            foreach (var s in srcList) flow.AddPair(superSource, s, Inf, 0);
            foreach (var t in sinkList) flow.AddPair(t, superSink, Inf, 0);

            result.Total = flow.Run(superSource, superSink, limit, cancelled);
            if (result.Total > limit)
            {
                result.Exceeded = true;
                return result;
            }

            var reach = flow.Reachable(superSource);
            Array.Copy(reach, result.SourceSide, n);
            double total = 0;
            for (var e = 0; e < g.EdgeCount; e++)
                if (reach[g.U(e)] != reach[g.V(e)])
                {
                    result.Edges.Add(e);
                    total += g.Capacity(e);
                }
            result.Total = total;
            return result;
        }

        /// <summary>Nodes reachable from the seeds through edges whose both ends pass <paramref name="allowed" />.</summary>
        public static List<int> Flood(CutGraph g, IEnumerable<int> seeds, Func<int, bool> allowed)
        {
            var adj = Adjacency(g);
            var seen = new bool[g.NodeCount];
            var queue = new Queue<int>();
            var list = new List<int>();
            foreach (var s in seeds)
                if (!seen[s] && allowed(s))
                {
                    seen[s] = true;
                    queue.Enqueue(s);
                }
            while (queue.Count > 0)
            {
                var u = queue.Dequeue();
                list.Add(u);
                foreach (var e in adj[u])
                {
                    var v = g.U(e) == u ? g.V(e) : g.U(e);
                    if (seen[v] || !allowed(v)) continue;
                    seen[v] = true;
                    queue.Enqueue(v);
                }
            }
            return list;
        }

        public static List<int>[] Adjacency(CutGraph g)
        {
            var adj = new List<int>[g.NodeCount];
            for (var i = 0; i < adj.Length; i++) adj[i] = new List<int>(4);
            for (var e = 0; e < g.EdgeCount; e++)
            {
                adj[g.U(e)].Add(e);
                if (g.V(e) != g.U(e)) adj[g.V(e)].Add(e);
            }
            return adj;
        }

        /// <summary>
        ///     Merge unit pieces on the same grid line that touch end to end and whose heights differ by
        ///     at most <paramref name="heightTolerance" /> from the previous piece into straight walls.
        /// </summary>
        public static List<Wall> MergeWalls(IEnumerable<WallPiece> pieces, double heightTolerance)
        {
            var sorted = new List<WallPiece>(pieces);
            sorted.Sort((a, b) =>
                a.Axis != b.Axis ? a.Axis.CompareTo(b.Axis) :
                a.Line != b.Line ? a.Line.CompareTo(b.Line) :
                a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.Low.CompareTo(b.Low));
            var walls = new List<Wall>();
            foreach (var p in sorted)
            {
                Wall into = null;
                for (var i = walls.Count - 1; i >= 0; i--)
                {
                    var w = walls[i];
                    if (w.Axis != p.Axis || w.Line != p.Line) break;
                    if (w.To != p.Start || Math.Abs(w.LowTo - p.Low) > heightTolerance ||
                        Math.Abs(w.HighTo - p.High) > heightTolerance) continue;
                    into = w;
                    break;
                }
                if (into == null)
                    walls.Add(new Wall
                    {
                        Axis = p.Axis, Line = p.Line, From = p.Start, To = p.Start + 1,
                        LowFrom = p.Low, HighFrom = p.High, LowTo = p.Low, HighTo = p.High
                    });
                else
                {
                    into.To = p.Start + 1;
                    into.LowTo = p.Low;
                    into.HighTo = p.High;
                }
            }
            return walls;
        }

        /// <summary>Dinic max flow over an arc list; arc a and a ^ 1 are each other's reverse.</summary>
        private sealed class Dinic
        {
            private readonly int _n;
            private readonly int[] _head;
            private readonly List<int> _to;
            private readonly List<int> _next;
            private readonly List<double> _res;
            private int[] _level;
            private int[] _it;
            private int[] _path;

            public Dinic(int n, int arcs)
            {
                _n = n;
                _head = new int[n];
                for (var i = 0; i < n; i++) _head[i] = -1;
                _to = new List<int>(arcs);
                _next = new List<int>(arcs);
                _res = new List<double>(arcs);
            }

            public void AddPair(int u, int v, double cap, double reverseCap)
            {
                Arc(u, v, cap);
                Arc(v, u, reverseCap);
            }

            private void Arc(int u, int v, double cap)
            {
                _to.Add(v);
                _res.Add(cap);
                _next.Add(_head[u]);
                _head[u] = _to.Count - 1;
            }

            public double Run(int s, int t, double limit, Func<bool> cancelled)
            {
                _level = new int[_n];
                _it = new int[_n];
                _path = new int[_n];
                double flow = 0;
                while (flow <= limit && Levels(s, t))
                {
                    if (cancelled != null && cancelled()) throw new OperationCanceledException();
                    Array.Copy(_head, _it, _n);
                    double f;
                    while (flow <= limit && (f = Augment(s, t)) > Eps) flow += f;
                }
                return flow;
            }

            private bool Levels(int s, int t)
            {
                for (var i = 0; i < _n; i++) _level[i] = -1;
                var queue = new Queue<int>();
                _level[s] = 0;
                queue.Enqueue(s);
                while (queue.Count > 0)
                {
                    var u = queue.Dequeue();
                    for (var a = _head[u]; a != -1; a = _next[a])
                    {
                        var v = _to[a];
                        if (_level[v] >= 0 || _res[a] <= Eps) continue;
                        _level[v] = _level[u] + 1;
                        queue.Enqueue(v);
                    }
                }
                return _level[t] >= 0;
            }

            // One augmenting path along the level graph, iterative (paths can be thousands of nodes
            // long, deeper than a recursive search should go on a pool thread).
            private double Augment(int s, int t)
            {
                var depth = 0;
                var u = s;
                while (true)
                {
                    if (u == t)
                    {
                        var f = Inf;
                        for (var k = 0; k < depth; k++) f = Math.Min(f, _res[_path[k]]);
                        for (var k = 0; k < depth; k++)
                        {
                            _res[_path[k]] -= f;
                            _res[_path[k] ^ 1] += f;
                        }
                        return f;
                    }
                    var a = _it[u];
                    while (a != -1 && !(_res[a] > Eps && _level[_to[a]] == _level[u] + 1)) a = _next[a];
                    _it[u] = a;
                    if (a == -1)
                    {
                        _level[u] = -1; // dead end for the rest of this phase
                        if (depth == 0) return 0;
                        depth--;
                        u = _to[_path[depth] ^ 1];
                        continue;
                    }
                    _path[depth++] = a;
                    u = _to[a];
                }
            }

            public bool[] Reachable(int s)
            {
                var seen = new bool[_n];
                var queue = new Queue<int>();
                seen[s] = true;
                queue.Enqueue(s);
                while (queue.Count > 0)
                {
                    var u = queue.Dequeue();
                    for (var a = _head[u]; a != -1; a = _next[a])
                    {
                        var v = _to[a];
                        if (seen[v] || _res[a] <= Eps) continue;
                        seen[v] = true;
                        queue.Enqueue(v);
                    }
                }
                return seen;
            }
        }
    }
}

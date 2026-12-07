using System;
using System.Collections.Generic;
using ValheimMCP;

// Headless checks of the safe-spot min-cut core (src/ValheimMCP/SafeSpotCutCore.cs).
// Maps: '#' blocked, 'S' source (mobs start), 'T' sink (player spot), any other char walkable.
// Each walkable cell is a node; 4-neighbours connect with 1 m of wall.
internal static class Program
{
    private static int _failed;

    private static int Main()
    {
        Run("narrow and wide gap in series: the cut closes the narrow one", NarrowBeforeWide);
        Run("three disjoint routes: every route is cut", ThreeRoutes);
        Run("source already disconnected: empty cut", AlreadyDisconnected);
        Run("cut separates and is minimal (BFS and Edmonds-Karp)", CutSeparatesAndIsMinimal);
        Run("source that is also a sink: no finite cut", SourceIsSink);
        Run("flow above the limit: exceeded, no edges", LimitExceeded);
        Run("collinear pieces merge into one wall", MergeWalls);
        Run("an agent of the set not evaluated: plan unknown, never built", PrecheckPartialAgents);
        Run("neighbour paths: local steps join, a detour by a far ramp does not", LocalPaths);
        Run("real paths: a wall crossing blocks, going round its end or passing far below does not", PathGuard);
        Console.WriteLine(_failed == 0 ? "All tests passed." : _failed + " test(s) failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            Console.WriteLine("PASS " + name);
        }
        catch (Exception e)
        {
            _failed++;
            Console.WriteLine("FAIL " + name + ": " + e.Message);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    // ------------------------------------------------------------------ tests

    private static void NarrowBeforeWide()
    {
        var wideFirst = Grid.Parse(
            "############",
            "#SSSSSSSSSS#",
            "#..........#",
            "####wwww####",
            "#..........#",
            "#####n######",
            "#..........#",
            "#TTTTTTTTTT#",
            "############");
        var narrowFirst = Grid.Parse(
            "############",
            "#SSSSSSSSSS#",
            "#..........#",
            "#####n######",
            "#..........#",
            "####wwww####",
            "#..........#",
            "#TTTTTTTTTT#",
            "############");
        foreach (var grid in new[] { wideFirst, narrowFirst })
        {
            var cut = grid.Solve();
            Check(cut.Separable && !cut.Exceeded, "expected a finite cut");
            Check(Math.Abs(cut.Total - 1) < 1e-9, "expected 1 m of wall, got " + cut.Total);
            Check(cut.Edges.Count == 1 && grid.Touches(cut.Edges[0], 'n'), "the wall is not at the narrow gap");
        }
    }

    private static void ThreeRoutes()
    {
        var grid = Grid.Parse(
            "#############",
            "#SSSSSSSSSSS#",
            "#...........#",
            "#a##bb##ccc##",
            "#a##bb##ccc##",
            "#...........#",
            "#TTTTTTTTTTT#",
            "#############");
        var cut = grid.Solve();
        Check(Math.Abs(cut.Total - 6) < 1e-9, "expected 6 m of wall, got " + cut.Total);
        foreach (var (route, width) in new[] { ('a', 1), ('b', 2), ('c', 3) })
        {
            var n = 0;
            foreach (var e in cut.Edges)
                if (grid.Touches(e, route)) n++;
            Check(n == width, "route " + route + ": " + n + " m of wall, expected " + width);
        }
        Check(grid.Separated(cut), "a route is left open");
    }

    private static void AlreadyDisconnected()
    {
        var grid = Grid.Parse(
            "#######",
            "#SS#..#",
            "####..#",
            "#.....#",
            "#TT...#",
            "#######");
        var cut = grid.Solve();
        Check(cut.Separable && !cut.Exceeded, "expected a finite cut");
        Check(cut.Total == 0 && cut.Edges.Count == 0, "expected no wall, got " + cut.Total);
    }

    private static void CutSeparatesAndIsMinimal()
    {
        var rng = new Random(20261109);
        for (var round = 0; round < 60; round++)
        {
            var size = 6 + rng.Next(12);
            var rows = new string[size];
            for (var r = 0; r < size; r++)
            {
                var chars = new char[size];
                for (var c = 0; c < size; c++)
                    chars[c] = r == 0 ? 'S' : r == size - 1 ? 'T' : rng.NextDouble() < 0.3 ? '#' : '.';
                rows[r] = new string(chars);
            }
            var grid = Grid.Parse(rows);
            var cut = grid.Solve();
            Check(grid.Separated(cut), "round " + round + ": a source still reaches a sink");
            Check(Math.Abs(cut.Total - cut.Edges.Count) < 1e-9, "round " + round + ": total is not the cut's length");
            var reference = grid.EdmondsKarp();
            Check(Math.Abs(cut.Total - reference) < 1e-9,
                "round " + round + ": cut " + cut.Total + " m, Edmonds-Karp max flow " + reference);
        }
    }

    private static void SourceIsSink()
    {
        var g = new CutGraph(2);
        g.AddEdge(0, 1, 1);
        var cut = MinCut.Solve(g, new[] { 0 }, new[] { 0, 1 });
        Check(!cut.Separable, "a node that is both source and sink cannot be separated");
    }

    private static void LimitExceeded()
    {
        var grid = Grid.Parse(
            "#####",
            "#SSS#",
            "#...#",
            "#TTT#",
            "#####");
        var cut = MinCut.Solve(grid.Graph, grid.Sources, grid.Sinks, 2);
        Check(cut.Exceeded && cut.Total > 2 && cut.Edges.Count == 0, "expected the 3 m cut to exceed a 2 m limit");
    }

    private static void MergeWalls()
    {
        var pieces = new List<WallPiece>
        {
            new WallPiece { Axis = 0, Line = 4, Start = 2, Low = 10, High = 13 },
            new WallPiece { Axis = 0, Line = 4, Start = 0, Low = 10, High = 13 },
            new WallPiece { Axis = 0, Line = 4, Start = 1, Low = 10.4, High = 13.2 },
            new WallPiece { Axis = 0, Line = 4, Start = 3, Low = 15, High = 16 }, // height jump: own wall
            new WallPiece { Axis = 1, Line = 4, Start = 3, Low = 10, High = 13 }  // other axis: own wall
        };
        var walls = MinCut.MergeWalls(pieces, 1.0);
        Check(walls.Count == 3, "expected 3 walls, got " + walls.Count);
        var first = walls.Find(w => w.Axis == 0 && w.From == 0);
        Check(first != null && first.To == 3, "the three touching pieces did not merge into one 3 m wall");
    }

    private static void PathGuard()
    {
        // One wall on the line z = 0 from x = -2 to 2, standing at y = 10.
        var walls = new[] { new CutSegment { X1 = -2, Z1 = 0, X2 = 2, Z2 = 0, YLow = 10, YHigh = 10 } };
        const double tol = CutGuard.VerticalTolerance;
        var across = new List<CutPoint> { new CutPoint(0, 10, -5), new CutPoint(0, 10, 5) };
        var around = new List<CutPoint> { new CutPoint(-5, 10, -5), new CutPoint(-5, 10, 5), new CutPoint(0, 10, 5) };
        var below = new List<CutPoint> { new CutPoint(0, 5, -5), new CutPoint(0, 5, 5) };
        Check(CutGuard.PathBlocked(across, across.Count, walls, tol), "a path through the wall is blocked");
        Check(!CutGuard.PathBlocked(around, around.Count, walls, tol), "a path round the wall's end is not blocked");
        Check(!CutGuard.PathBlocked(below, below.Count, walls, tol), "a path crossing the wall's line 5 m below is not blocked");
        Check(CutGuard.AllPathsBlocked(new IList<CutPoint>[] { across }, walls, tol), "all paths cross: blocked");
        Check(!CutGuard.AllPathsBlocked(new IList<CutPoint>[] { across, around }, walls, tol), "one open path: not all blocked");
    }

    private static void PrecheckPartialAgents()
    {
        var humanoidReaches = new CutAgentState { Evaluated = true, Reachable = true };
        var trollNotReady = new CutAgentState { Evaluated = false };
        var status = CutRules.Precheck("reachable", new[] { humanoidReaches, trollNotReady }, out var reason);
        Check(status == "unknown" && reason == "navmesh_not_ready",
            "a reachable check with an unevaluated agent must give unknown navmesh_not_ready, got " + status + " " + reason);
        var trollBlocked = new CutAgentState { Evaluated = true, Reachable = false };
        Check(CutRules.Precheck("reachable", new[] { humanoidReaches, trollBlocked }, out _) == null,
            "every agent evaluated and one reaches: the graph must be built");
        Check(CutRules.Precheck("safe", new[] { trollBlocked }, out _) == "already_safe", "no reacher: already_safe");
        Check(CutRules.Precheck("unknown", new[] { humanoidReaches }, out reason) == "unknown" && reason == "check_unknown",
            "an unknown check gives an unknown plan");
    }

    private static void LocalPaths()
    {
        var p = new CutPoint(0, 10, 0);
        var q = new CutPoint(1, 10, 0);
        Check(CutRules.IsLocalPath(new[] { p, q }, 2, p, q), "a straight step must join");
        // Round a post on the cell border: one corner 0.6 m off the line.
        Check(CutRules.IsLocalPath(new[] { p, new CutPoint(0.5, 10, 0.6), q }, 3, p, q), "a step round a post must join");
        // Ledge at 10 m over ground at 7 m, one cell apart; the only way down is a ramp 2.5 m away
        // (8.2 m of path for a 3.2 m gap).
        var ledge = new CutPoint(0, 10, 0);
        var ground = new CutPoint(1, 7, 0);
        var viaRamp = new[] { ledge, new CutPoint(0, 10, 2.5), new CutPoint(1, 7, 2.5), ground };
        Check(!CutRules.IsLocalPath(viaRamp, 4, ledge, ground), "a detour by a far ramp must not join a ledge to the ground below");
        // A climbable step of the same height straight across is one connection.
        Check(CutRules.IsLocalPath(new[] { ledge, ground }, 2, ledge, ground), "a direct climb must join");
        Check(!CutRules.IsLocalPath(new[] { p, new CutPoint(0.5, 10, 0) }, 2, p, q), "a path that stops short must not join");
    }

    // ------------------------------------------------------------------ grid

    private sealed class Grid
    {
        public CutGraph Graph;
        public readonly List<int> Sources = new List<int>();
        public readonly List<int> Sinks = new List<int>();
        private readonly List<char> _label = new List<char>();

        public static Grid Parse(params string[] rows)
        {
            var grid = new Grid { Graph = new CutGraph() };
            var id = new int[rows.Length, rows[0].Length];
            for (var r = 0; r < rows.Length; r++)
            for (var c = 0; c < rows[r].Length; c++)
            {
                id[r, c] = -1;
                var ch = rows[r][c];
                if (ch == '#') continue;
                id[r, c] = grid.Graph.AddNode();
                grid._label.Add(ch);
                if (ch == 'S') grid.Sources.Add(id[r, c]);
                if (ch == 'T') grid.Sinks.Add(id[r, c]);
            }
            for (var r = 0; r < rows.Length; r++)
            for (var c = 0; c < rows[r].Length; c++)
            {
                if (id[r, c] < 0) continue;
                if (c + 1 < rows[r].Length && id[r, c + 1] >= 0) grid.Graph.AddEdge(id[r, c], id[r, c + 1], 1);
                if (r + 1 < rows.Length && id[r + 1, c] >= 0) grid.Graph.AddEdge(id[r, c], id[r + 1, c], 1);
            }
            return grid;
        }

        public CutResult Solve()
        {
            return MinCut.Solve(Graph, Sources, Sinks);
        }

        public bool Touches(int edge, char label)
        {
            return _label[Graph.U(edge)] == label || _label[Graph.V(edge)] == label;
        }

        // Plain BFS over the graph minus the cut edges, independent of the solver's residual graph.
        public bool Separated(CutResult cut)
        {
            var removed = new HashSet<int>(cut.Edges);
            var adj = new List<int>[Graph.NodeCount];
            for (var i = 0; i < adj.Length; i++) adj[i] = new List<int>();
            for (var e = 0; e < Graph.EdgeCount; e++)
            {
                if (removed.Contains(e)) continue;
                adj[Graph.U(e)].Add(Graph.V(e));
                adj[Graph.V(e)].Add(Graph.U(e));
            }
            var seen = new bool[Graph.NodeCount];
            var queue = new Queue<int>(Sources);
            foreach (var s in Sources) seen[s] = true;
            var sink = new HashSet<int>(Sinks);
            while (queue.Count > 0)
            {
                var u = queue.Dequeue();
                if (sink.Contains(u)) return false;
                foreach (var v in adj[u])
                    if (!seen[v])
                    {
                        seen[v] = true;
                        queue.Enqueue(v);
                    }
            }
            return true;
        }

        // Reference max flow: Edmonds-Karp on a dense capacity matrix (small grids only).
        public double EdmondsKarp()
        {
            var n = Graph.NodeCount + 2;
            int s = n - 2, t = n - 1;
            var cap = new double[n, n];
            for (var e = 0; e < Graph.EdgeCount; e++)
            {
                cap[Graph.U(e), Graph.V(e)] += Graph.Capacity(e);
                cap[Graph.V(e), Graph.U(e)] += Graph.Capacity(e);
            }
            foreach (var x in Sources) cap[s, x] = 1e9;
            foreach (var x in Sinks) cap[x, t] = 1e9;
            double flow = 0;
            var parent = new int[n];
            while (true)
            {
                for (var i = 0; i < n; i++) parent[i] = -1;
                parent[s] = s;
                var queue = new Queue<int>();
                queue.Enqueue(s);
                while (queue.Count > 0 && parent[t] < 0)
                {
                    var u = queue.Dequeue();
                    for (var v = 0; v < n; v++)
                        if (parent[v] < 0 && cap[u, v] > 1e-9)
                        {
                            parent[v] = u;
                            queue.Enqueue(v);
                        }
                }
                if (parent[t] < 0) return flow;
                var f = double.MaxValue;
                for (var v = t; v != s; v = parent[v]) f = Math.Min(f, cap[parent[v], v]);
                for (var v = t; v != s; v = parent[v])
                {
                    cap[parent[v], v] -= f;
                    cap[v, parent[v]] += f;
                }
                flow += f;
            }
        }
    }
}

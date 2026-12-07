using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;
using HarmonyLib;
using UnityEngine;
using UnityEngine.AI;

namespace ValheimMCP
{
    /// <summary>
    ///     Paths over the game's own navmesh, through <c>Pathfinding.GetPath</c>: the query
    ///     every creature AI (<c>BaseAI.FindPath</c>) runs, so a path exists wherever a
    ///     Draugr could walk, dungeon interiors included (navmesh tiles are 32 m columns
    ///     spanning y -500..5500, so interiors at y ~5000 sit in the same tiles).
    ///
    ///     The game builds tiles lazily: each query pokes the 3x3 tiles around both
    ///     endpoints, the tiles build one at a time in the background, and they expire
    ///     after 30 s without a poke. A first query over an area nobody walked recently
    ///     therefore fails, so <see cref="Find" /> repeats the query from the HTTP thread
    ///     (each attempt a main-thread call) until a full path comes back or the wait ends.
    ///     GetPath only pokes the tiles around the two endpoints, so a corridor that leaves
    ///     those two 3x3 blocks (a long or L-shaped route) would cross tiles nobody builds;
    ///     each attempt therefore also pokes every tile of the endpoints' bounding box.
    ///
    ///     Built pieces are part of that navmesh: <c>Pathfinding.BuildTile</c> collects physics
    ///     colliders on <c>Pathfinding.m_layers</c> (Default, piece, terrain, static_solid,
    ///     Default_small, blocker, pathblocker), so floors and stair ramps (agentClimb 0.3 m,
    ///     agentSlope 85° for Humanoid) bake as walkable surfaces at their own height, and a
    ///     target y on an upper floor snaps to that floor (<c>SnapToNavMesh</c> samples the
    ///     nearest navmesh point in 3D). Ladders (wood_stepladder, Piece_grausten_stone_ladder)
    ///     are not: their rungs rise 0.66 m. The game climbs them through
    ///     <c>AutoJumpLedge</c> triggers that hop a grounded character moving along the
    ///     trigger's forward (<c>Character.OnAutoJump</c>), so with ladders requested a query
    ///     whose direct path fails also searches routes that walk to a ladder's foot, climb it
    ///     by walking forward, and continue from its top (or the reverse).
    /// </summary>
    internal static class Navigation
    {
        public const int DefaultWaitMs = 5000;
        public const int MaxWaitMs = 15000;
        private const int PollMs = 250;

        // The ping guides to the first waypoint at least this far (XZ) from the player.
        private const float NextWaypointMinDistance = 2f;

        // Tiles poked around the endpoints' bounding box: one tile of margin, and no box
        // poking at all past this many tiles (~380 m square), which would keep the game's
        // single-threaded tile builder busy for minutes.
        private const int CorridorMarginTiles = 1;
        private const int MaxCorridorTiles = 144;

        // A partial path that ends this close (XZ) to a mineable or breakable object reports it
        // as the blocker: Sunken Crypt mud piles and roots are solid, so the navmesh stops there.
        private const float BlockerRadius = 2.5f;

        // Ladder links: ladders searched within this margin around the endpoints' midpoint
        // (radius capped), at most MaxLadders nearest the target; the foot and top points stand
        // LadderApproach past the lowest/highest jump trigger along the climb direction, and a
        // navmesh leg must start/end within LadderEndTolerance of them. A climb costs its length
        // plus LadderClimbCost in the route search.
        private const float LadderSearchMargin = 16f;
        private const float LadderSearchMaxRadius = 64f;
        private const int MaxLadders = 4;
        private const float LadderApproach = 0.9f;
        private const float LadderFootDrop = 0.5f; // lowest trigger sits ~0.5 m over the foot
        private const float LadderTopRise = 0.3f;  // highest trigger sits ~0.2-0.3 m under the top
        private const float LadderEndTolerance = 1f;
        private const float LadderClimbCost = 2f;

        // A character counts as on the path when its collider comes within this XZ distance of a
        // path segment (and the segment's height lies within its body's height span, 1 m below).
        private const float CreatureOnPathDistance = 1f;

        // Navmesh tiles checked for `reachable`: the endpoints' bounding box plus one tile (the area
        // PokeCorridor pokes, and GetPath's 3x3 around each endpoint); a larger box reads unknown.
        private const int MaxReachableTiles = 4096;

        // Pathfinding.m_tiles (Dictionary<Vector3Int, NavMeshTile>, private) and NavMeshTile.m_instance:
        // a tile holds navmesh data once Pathfinding.UpdateAsyncBuild has added its first build.
        private static readonly System.Reflection.FieldInfo TilesField = AccessTools.Field(typeof(Pathfinding), "m_tiles");
        private static readonly System.Reflection.FieldInfo TileInstanceField =
            AccessTools.Field(AccessTools.Inner(typeof(Pathfinding), "NavMeshTile"), "m_instance");

        private static int _solidMask;

        /// <summary>
        ///     Layers that stop a character, as <c>BaseAI.m_solidRayMask</c>. MUST be called on
        ///     the main thread the first time (LayerMask lookups).
        /// </summary>
        public static int SolidMask
        {
            get
            {
                if (_solidMask == 0)
                    _solidMask = LayerMask.GetMask("Default", "static_solid", "Default_small", "piece", "terrain",
                        "vehicle");
                return _solidMask;
            }
        }

        public sealed class Blocker
        {
            public string Name;
            public string Type; // MineRock5 | MineRock | Destructible | Piece
            public Vector3 Position;
            public float Distance; // XZ from the path's last point to the object's collider
        }

        public sealed class PathResult
        {
            public Pathfinding.AgentType Agent;
            public Vector3 From;
            public Vector3 To; // requested target, y resolved
            public bool Full;
            public readonly List<Vector3> Waypoints = new List<Vector3>();
            public int Attempts;
            public long ElapsedMs;
            public int TilesRequested; // navmesh tiles poked by the last attempt besides GetPath's own
            public Blocker Blocker;    // partial paths only: what the path ends against, if known
            public bool LaddersRequested;
            // Ladder route only: the ladders climbed, and the waypoint indices reached by a climb
            // (move_to steers those at full move speed, which AutoJumpLedge needs).
            public readonly List<LadderLeg> Ladders = new List<LadderLeg>();
            public readonly HashSet<int> Climbs = new HashSet<int>();
            // yes: a full path; no: no full path inside the searched area (the endpoints' bounding box plus
            // one tile) while every navmesh tile there is built and both endpoints lie in loaded zones;
            // unknown otherwise (tiles unbuilt, an endpoint not loaded, the area too large to check).
            // `no` does not rule out a detour that leaves the searched area.
            public string Reachable;
            public readonly List<CreatureOnPath> Creatures = new List<CreatureOnPath>();
        }

        public sealed class CreatureOnPath
        {
            public string Id;
            public string Name;
            public bool Tamed;
            public Vector3 Position;
            public float PathDistance; // metres along the path to the point nearest the creature
        }

        public sealed class LadderLeg
        {
            public string Name;
            public Vector3 Position;
            public bool Up;
            public int Waypoint; // index of the waypoint the climb ends at
        }

        private struct LadderLinks
        {
            public Piece Piece;
            public Vector3 Foot; // in front of the lowest rung, ground level
            public Vector3 Top;  // past the highest rung, top level
        }

        public static bool TryParseAgent(string name, out Pathfinding.AgentType agent)
        {
            agent = Pathfinding.AgentType.Humanoid;
            if (string.IsNullOrEmpty(name)) return true;
            foreach (Pathfinding.AgentType t in Enum.GetValues(typeof(Pathfinding.AgentType)))
            {
                if (!string.Equals(t.ToString(), name, StringComparison.OrdinalIgnoreCase)) continue;
                agent = t;
                return true;
            }
            return false;
        }

        public static string AgentNames()
        {
            return string.Join(", ", Enum.GetNames(typeof(Pathfinding.AgentType)));
        }

        /// <summary>
        ///     HTTP-thread side: query a path from the local player to (x, y, z), repeating
        ///     while the navmesh around the endpoints is still building. Returns an error
        ///     message or null; <paramref name="result" /> holds the last attempt.
        /// </summary>
        public static string Find(float x, float? y, float z, Pathfinding.AgentType agent, int waitMs,
            out PathResult result, bool ladders = false)
        {
            result = null;
            var clock = Stopwatch.StartNew();
            var attempts = 0;
            while (true)
            {
                attempts++;
                if (!MainThreadDispatcher.RunBlocking(() => Query(x, y, z, agent, out var r, ladders) ?? (object)r, 5000,
                        out var outcome, out var ex))
                    return "timed out querying the navmesh (game not ticking?)";
                if (ex != null) return ex.Message;
                if (outcome is string err) return err;

                result = (PathResult)outcome;
                if (result.Full || clock.ElapsedMilliseconds >= waitMs) break;
                Thread.Sleep(PollMs);
            }
            result.Attempts = attempts;
            result.ElapsedMs = clock.ElapsedMilliseconds;
            return null;
        }

        /// <summary>
        ///     One navmesh query from the local player, no retries (a move_to replan polls it).
        ///     MUST be called on the main thread. Returns an error message or null.
        /// </summary>
        public static string Query(float x, float? y, float z, Pathfinding.AgentType agent, out PathResult r,
            bool ladders = false)
        {
            r = null;
            var p = Player.m_localPlayer;
            if (p == null) return "not in game";
            var nav = Pathfinding.instance;
            if (nav == null) return "pathfinding not available";

            var from = p.transform.position;
            float ty;
            if (y.HasValue) ty = y.Value;
            // Inside a dungeon the target shares the player's level; outside, the ground under it.
            else if (!p.InInterior() && ZoneSystem.instance != null &&
                     ZoneSystem.instance.GetGroundHeight(new Vector3(x, 0f, z), out var ground)) ty = ground;
            else ty = from.y;

            r = new PathResult { Agent = agent, From = from, To = new Vector3(x, ty, z), LaddersRequested = ladders };
            r.TilesRequested = PokeCorridor(nav, from, r.To, agent);
            // GetPath returns true for partial paths unless requireFullPath, so ask for a full one first.
            r.Full = nav.GetPath(from, r.To, r.Waypoints, agent, requireFullPath: true);
            if (!r.Full && ladders) r.Full = LadderRoute(nav, r);
            if (!r.Full)
            {
                nav.GetPath(from, r.To, r.Waypoints, agent);
                if (r.Waypoints.Count > 0) r.Blocker = FindBlocker(r.Waypoints[r.Waypoints.Count - 1]);
            }
            // ZoneSystem.IsZoneLoaded: the zone exists and its objects finished loading.
            var zs = ZoneSystem.instance;
            r.Reachable = r.Full ? "yes"
                : zs != null && zs.IsZoneLoaded(from) && zs.IsZoneLoaded(r.To) && TilesBuilt(nav, from, r.To, agent) ? "no"
                : "unknown";
            FindCreatures(r, p);
            return null;
        }

        // True when every navmesh tile of the from/to bounding box plus one tile (ids as
        // Pathfinding.GetTile) holds built data (NavMeshTile.m_instance valid). A tile that was never
        // poked, or poked but not built yet (Pathfinding.Buildtiles builds one tile at a time), makes it
        // false. A built tile waiting for its periodic rebuild (Pathfinding.m_updateInterval) counts as
        // built. MUST be called on the main thread.
        private static bool TilesBuilt(Pathfinding nav, Vector3 from, Vector3 to, Pathfinding.AgentType agent)
        {
            if (TilesField == null || TileInstanceField == null) return false;
            if (!(TilesField.GetValue(nav) is System.Collections.IDictionary tiles)) return false;
            var size = nav.m_tileSize;
            int Tile(float v) => Mathf.FloorToInt((v + size / 2f) / size);
            int x0 = Math.Min(Tile(from.x), Tile(to.x)) - CorridorMarginTiles;
            int x1 = Math.Max(Tile(from.x), Tile(to.x)) + CorridorMarginTiles;
            int z0 = Math.Min(Tile(from.z), Tile(to.z)) - CorridorMarginTiles;
            int z1 = Math.Max(Tile(from.z), Tile(to.z)) + CorridorMarginTiles;
            if ((long)(x1 - x0 + 1) * (z1 - z0 + 1) > MaxReachableTiles) return false;
            for (var tx = x0; tx <= x1; tx++)
            for (var tz = z0; tz <= z1; tz++)
            {
                var tile = tiles[new Vector3Int(tx, tz, (int)agent)];
                if (tile == null || !((NavMeshDataInstance)TileInstanceField.GetValue(tile)).valid) return false;
            }
            return true;
        }

        // Characters (not the local player) whose collider comes within CreatureOnPathDistance (XZ)
        // of a segment of r.Waypoints, nearest along the path first. The game's navmesh holds no
        // characters (Pathfinding.BuildTile collects m_layers only), so a path can run through one.
        // MUST be called on the main thread.
        private static void FindCreatures(PathResult r, Player self)
        {
            var pts = r.Waypoints;
            if (pts.Count == 0) return;
            foreach (var c in Character.GetAllCharacters())
            {
                if (c == null || c == self || c.IsDead()) continue;
                var col = c.GetCollider();
                if (col == null) continue;
                var b = col.bounds;
                var radius = Mathf.Max(b.extents.x, b.extents.z);
                var pos = c.transform.position;
                var best = float.PositiveInfinity;
                var along = 0f;
                var bestAlong = 0f;
                for (var i = 0; i < pts.Count; i++)
                {
                    var a = pts[i];
                    var e = i + 1 < pts.Count ? pts[i + 1] : a;
                    var dx = e.x - a.x;
                    var dz = e.z - a.z;
                    var len2 = dx * dx + dz * dz;
                    var t = len2 > 1e-6f ? Mathf.Clamp01(((b.center.x - a.x) * dx + (b.center.z - a.z) * dz) / len2) : 0f;
                    var q = Vector3.Lerp(a, e, t);
                    var segLen = Vector3.Distance(a, e);
                    if (q.y >= b.min.y - 1f && q.y <= b.max.y)
                    {
                        var d = Mathf.Sqrt((q.x - b.center.x) * (q.x - b.center.x) + (q.z - b.center.z) * (q.z - b.center.z)) - radius;
                        if (d < best)
                        {
                            best = d;
                            bestAlong = along + segLen * t;
                        }
                    }
                    along += segLen;
                }
                if (best > CreatureOnPathDistance) continue;
                r.Creatures.Add(new CreatureOnPath
                {
                    Id = Interaction.IdOf(c.gameObject), Name = Interaction.PrefabOf(c.gameObject), Tamed = c.IsTamed(),
                    Position = pos, PathDistance = bestAlong
                });
            }
            r.Creatures.Sort((a, b) => a.PathDistance.CompareTo(b.PathDistance));
        }

        // Ladders near the route between the endpoints: pieces with two or more AutoJumpLedge
        // triggers (wood_stepladder, Piece_grausten_stone_ladder), nearest the target first.
        private static List<LadderLinks> FindLadders(Vector3 from, Vector3 to)
        {
            var found = new List<LadderLinks>();
            var pieces = new List<Piece>();
            var radius = Mathf.Min(Utils.DistanceXZ(from, to) * 0.5f + LadderSearchMargin, LadderSearchMaxRadius);
            Piece.GetAllPiecesInRadius((from + to) * 0.5f, radius, pieces);
            foreach (var piece in pieces)
            {
                var nview = piece.GetComponent<ZNetView>();
                if (nview == null || !nview.IsValid()) continue; // plan preview ghosts have no ZDO
                var ledges = piece.GetComponentsInChildren<AutoJumpLedge>();
                if (ledges.Length < 2) continue;
                AutoJumpLedge low = ledges[0], high = ledges[0];
                foreach (var l in ledges)
                {
                    if (l.transform.position.y < low.transform.position.y) low = l;
                    if (l.transform.position.y > high.transform.position.y) high = l;
                }
                var dir = low.transform.forward;
                dir.y = 0f;
                if (dir.sqrMagnitude < 0.01f) continue;
                dir.Normalize();
                var foot = low.transform.position - dir * LadderApproach;
                foot.y = low.transform.position.y - LadderFootDrop;
                var top = high.transform.position + dir * LadderApproach;
                top.y = high.transform.position.y + LadderTopRise;
                if (top.y - foot.y < 1f) continue;
                found.Add(new LadderLinks { Piece = piece, Foot = foot, Top = top });
            }
            found.Sort((a, b) => Vector3.Distance(a.Piece.transform.position, to)
                .CompareTo(Vector3.Distance(b.Piece.transform.position, to)));
            if (found.Count > MaxLadders) found.RemoveRange(MaxLadders, found.Count - MaxLadders);
            return found;
        }

        // Shortest route from r.From to r.To over navmesh legs and ladder climbs (Dijkstra; nodes
        // are the endpoints and each ladder's foot and top). On success fills r.Waypoints,
        // r.Ladders and r.Climbs and returns true; otherwise leaves r untouched. Called only after
        // the direct full path failed. MUST be called on the main thread.
        private static bool LadderRoute(Pathfinding nav, PathResult r)
        {
            var ladders = FindLadders(r.From, r.To);
            if (ladders.Count == 0) return false;
            // 0 = start, 1 = target, 2 + 2i = foot of ladder i, 3 + 2i = its top (partner = k ^ 1).
            var n = 2 + 2 * ladders.Count;
            Vector3 Pt(int k) => k == 0 ? r.From : k == 1 ? r.To :
                (k % 2 == 0 ? ladders[(k - 2) / 2].Foot : ladders[(k - 2) / 2].Top);
            var dist = new float[n];
            var prev = new int[n];
            var climb = new bool[n];
            var done = new bool[n];
            for (var k = 0; k < n; k++) dist[k] = float.PositiveInfinity;
            dist[0] = 0f;
            var leg = new List<Vector3>();
            while (true)
            {
                var u = -1;
                for (var k = 0; k < n; k++)
                    if (!done[k] && !float.IsPositiveInfinity(dist[k]) && (u < 0 || dist[k] < dist[u])) u = k;
                if (u < 0 || u == 1) break;
                done[u] = true;
                if (u >= 2)
                {
                    var partner = u ^ 1;
                    var c = dist[u] + Vector3.Distance(Pt(u), Pt(partner)) + LadderClimbCost;
                    if (!done[partner] && c < dist[partner])
                    {
                        dist[partner] = c;
                        prev[partner] = u;
                        climb[partner] = true;
                    }
                }
                for (var v = 1; v < n; v++)
                {
                    if (done[v] || v == u || (u == 0 && v == 1)) continue;
                    if (!Leg(nav, Pt(u), Pt(v), u >= 2, v >= 2, r.Agent, leg, false)) continue;
                    var c = dist[u] + Length(leg);
                    if (c >= dist[v]) continue;
                    dist[v] = c;
                    prev[v] = u;
                    climb[v] = false;
                }
            }
            if (float.IsPositiveInfinity(dist[1])) return false;

            var chain = new List<int>();
            for (var k = 1; k != 0; k = prev[k]) chain.Add(k);
            chain.Reverse();
            var pts = new List<Vector3>();
            var legs = new List<LadderLeg>();
            var climbs = new HashSet<int>();
            var cur = 0;
            foreach (var k in chain)
            {
                if (climb[k])
                {
                    // Step onto the ladder's own end first, then walk along it to the other end.
                    pts.Add(Pt(cur));
                    pts.Add(Pt(k));
                    climbs.Add(pts.Count - 1);
                    var piece = ladders[(k - 2) / 2].Piece;
                    legs.Add(new LadderLeg
                    {
                        Name = PrefabName(piece.gameObject), Position = piece.transform.position,
                        Up = Pt(k).y > Pt(cur).y, Waypoint = pts.Count - 1
                    });
                }
                else
                {
                    if (!Leg(nav, Pt(cur), Pt(k), cur >= 2, k >= 2, r.Agent, leg, true)) return false;
                    pts.AddRange(leg);
                }
                cur = k;
            }
            r.Waypoints.Clear();
            r.Waypoints.AddRange(pts);
            r.Ladders.AddRange(legs);
            foreach (var c in climbs) r.Climbs.Add(c);
            r.Blocker = null;
            return true;
        }

        // One full navmesh leg; a ladder end must be where the leg starts/ends (the navmesh snap
        // may otherwise land on another level or beside the ladder).
        private static bool Leg(Pathfinding nav, Vector3 a, Vector3 b, bool aIsLadder, bool bIsLadder,
            Pathfinding.AgentType agent, List<Vector3> leg, bool cleanup)
        {
            if (!nav.GetPath(a, b, leg, agent, requireFullPath: true, cleanup: cleanup) || leg.Count == 0) return false;
            if (aIsLadder && Vector3.Distance(leg[0], a) > LadderEndTolerance) return false;
            if (bIsLadder && Vector3.Distance(leg[leg.Count - 1], b) > LadderEndTolerance) return false;
            return true;
        }

        // Poke every tile of the from/to bounding box (plus a margin) so the tiles a corridor
        // crosses between the endpoints get built too. FindValidPoint is the public entry that
        // pokes a single tile (Pathfinding.PokePoint); tile ids follow Pathfinding.GetTile.
        // Returns the number of tiles poked (0 when the box exceeds the cap).
        private static int PokeCorridor(Pathfinding nav, Vector3 from, Vector3 to, Pathfinding.AgentType agent)
        {
            var size = nav.m_tileSize;
            int Tile(float v) => Mathf.FloorToInt((v + size / 2f) / size);
            int x0 = Math.Min(Tile(from.x), Tile(to.x)) - CorridorMarginTiles;
            int x1 = Math.Max(Tile(from.x), Tile(to.x)) + CorridorMarginTiles;
            int z0 = Math.Min(Tile(from.z), Tile(to.z)) - CorridorMarginTiles;
            int z1 = Math.Max(Tile(from.z), Tile(to.z)) + CorridorMarginTiles;
            var count = (x1 - x0 + 1) * (z1 - z0 + 1);
            if (count > MaxCorridorTiles) return 0;
            var y = (from.y + to.y) * 0.5f;
            for (var tx = x0; tx <= x1; tx++)
            for (var tz = z0; tz <= z1; tz++)
                nav.FindValidPoint(out _, new Vector3(tx * size, y, tz * size), 0.1f, agent);
            return count;
        }

        // The mineable/breakable object nearest to a partial path's last point, within
        // BlockerRadius, or null. MUST be called on the main thread.
        private static Blocker FindBlocker(Vector3 end)
        {
            Blocker best = null;
            foreach (var col in Physics.OverlapSphere(end + Vector3.up, BlockerRadius, SolidMask,
                         QueryTriggerInteraction.Ignore))
            {
                string type;
                Component owner;
                if ((owner = col.GetComponentInParent<MineRock5>()) != null) type = "MineRock5";
                else if ((owner = col.GetComponentInParent<MineRock>()) != null) type = "MineRock";
                else if ((owner = col.GetComponentInParent<Destructible>()) != null) type = "Destructible";
                else if ((owner = col.GetComponentInParent<WearNTear>()) != null) type = "Piece";
                else continue;

                var closest = col.bounds.ClosestPoint(end);
                var d = Utils.DistanceXZ(closest, end);
                if (d > BlockerRadius || (best != null && d >= best.Distance)) continue;
                best = new Blocker
                {
                    Name = PrefabName(owner.gameObject), Type = type, Position = owner.transform.position, Distance = d
                };
            }
            return best;
        }

        // Same resolution as get_nearby: the ZDO's prefab through ZNetScene, else the instance name.
        private static string PrefabName(GameObject go)
        {
            var nview = go.GetComponentInParent<ZNetView>();
            var zdo = nview != null ? nview.GetZDO() : null;
            var prefab = zdo != null && ZNetScene.instance != null ? ZNetScene.instance.GetPrefab(zdo.GetPrefab()) : null;
            return prefab != null ? prefab.name : go.name;
        }

        /// <summary>The blocker as a JSON value ({name,type,x,y,z,distance} or null).</summary>
        public static string BlockerJson(Blocker b)
        {
            if (b == null) return "null";
            return "{\"name\":" + Json.Str(b.Name) + ",\"type\":" + Json.Str(b.Type) +
                   ",\"x\":" + N(b.Position.x) + ",\"y\":" + N(b.Position.y) + ",\"z\":" + N(b.Position.z) +
                   ",\"distance\":" + N(b.Distance) + "}";
        }

        /// <summary>Sum of the 3D segment lengths.</summary>
        public static float Length(List<Vector3> points)
        {
            var total = 0f;
            for (var i = 1; i < points.Count; i++) total += Vector3.Distance(points[i - 1], points[i]);
            return total;
        }

        /// <summary>Index of the waypoint to head for next, or -1 when the path is empty.</summary>
        public static int NextWaypoint(PathResult r)
        {
            var pts = r.Waypoints;
            for (var i = 1; i < pts.Count; i++)
                if (Utils.DistanceXZ(pts[i], r.From) >= NextWaypointMinDistance)
                    return i;
            return pts.Count - 1;
        }

        /// <summary>The find_path payload.</summary>
        public static string ToJson(PathResult r, int next, bool pinged)
        {
            var pts = r.Waypoints;
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"found\":").Append(r.Full ? "true" : "false")
                .Append(",\"partial\":").Append(!r.Full && pts.Count > 0 ? "true" : "false")
                .Append(",\"agent\":").Append(Json.Str(r.Agent.ToString()))
                .Append(",\"from\":").Append(P(r.From))
                .Append(",\"to\":").Append(P(r.To))
                .Append(",\"length\":").Append(N(Length(pts)))
                .Append(",\"endGap\":").Append(pts.Count > 0 ? N(Vector3.Distance(pts[pts.Count - 1], r.To)) : "null")
                .Append(",\"next\":");
            if (next >= 0) sb.Append(P(pts[next], next));
            else sb.Append("null");
            sb.Append(",\"pinged\":").Append(pinged ? "true" : "false")
                .Append(",\"attempts\":").Append(r.Attempts.ToString(CultureInfo.InvariantCulture))
                .Append(",\"elapsedMs\":").Append(r.ElapsedMs.ToString(CultureInfo.InvariantCulture))
                .Append(",\"tilesRequested\":").Append(r.TilesRequested.ToString(CultureInfo.InvariantCulture))
                .Append(",\"blocker\":").Append(BlockerJson(r.Blocker))
                .Append(",\"reachable\":").Append(Json.Str(r.Reachable))
                .Append(",\"creatures\":[");
            for (var i = 0; i < r.Creatures.Count; i++)
            {
                var c = r.Creatures[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":").Append(Json.Str(c.Id))
                    .Append(",\"name\":").Append(Json.Str(c.Name))
                    .Append(",\"tamed\":").Append(c.Tamed ? "true" : "false")
                    .Append(",\"position\":").Append(P(c.Position))
                    .Append(",\"pathDistance\":").Append(N(c.PathDistance)).Append('}');
            }
            sb.Append(']');
            if (r.LaddersRequested)
            {
                sb.Append(",\"ladders\":[");
                for (var i = 0; i < r.Ladders.Count; i++)
                {
                    var l = r.Ladders[i];
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"name\":").Append(Json.Str(l.Name))
                        .Append(",\"x\":").Append(N(l.Position.x)).Append(",\"y\":").Append(N(l.Position.y))
                        .Append(",\"z\":").Append(N(l.Position.z))
                        .Append(",\"up\":").Append(l.Up ? "true" : "false")
                        .Append(",\"waypoint\":").Append(l.Waypoint.ToString(CultureInfo.InvariantCulture)).Append('}');
                }
                sb.Append(']');
            }
            sb.Append(",\"waypoints\":[");
            for (var i = 0; i < pts.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(P(pts[i]));
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private static string P(Vector3 v, int index = -1)
        {
            return "{" + (index >= 0 ? "\"index\":" + index.ToString(CultureInfo.InvariantCulture) + "," : "") +
                   "\"x\":" + N(v.x) + ",\"y\":" + N(v.y) + ",\"z\":" + N(v.z) + "}";
        }

        private static string N(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return "null";
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }
}

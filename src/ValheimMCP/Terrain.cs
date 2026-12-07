using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;
using HarmonyLib;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     <c>level_area</c>: bring the terrain of a rectangle to an exact height with the hoe, through
    ///     the <c>build</c> job (<see cref="Actions.Build" />), so stamina, durability, stone cost, the
    ///     workbench rule, ward and no-build zones are the game's. No terrain is written here: every
    ///     change is a hoe placement or a pickaxe swing whose <c>TerrainOp</c> the game applies.
    ///     <para>
    ///         The game's rules it builds on (assembly_valheim, Player.UpdatePlacementGhost,
    ///         TerrainComp.InternalDoOperation): a hoe ground piece is a <c>TerrainOp</c> spawned at the
    ///         placement ghost's position. "Level ground" (<c>mud_road_v2</c>) only smooths
    ///         (<c>SmoothTerrain</c>, radius 3, power 1): every terrain vertex within 3 m of the ghost
    ///         moves the fraction 1 - d/3 of the way to the ghost's y, and the total a vertex can be
    ///         moved that way is clamped to ±1 m (<c>Heightmap.c_SmoothMaxDelta</c>). The ghost's y is
    ///         the terrain height under the player's feet (<c>ZoneSystem.GetGroundHeight(transform.position)</c>),
    ///         or, with AltPlace held (<c>m_allowAltGroundPlacement</c>), the height of the aimed terrain
    ///         point. "Raise ground" (<c>raise_v2</c>, 2 stone, workbench) is <c>RaiseTerrain</c> at the
    ///         aimed point P, radius 2, delta 1, power 0.1: each vertex within 2 m goes to
    ///         min(P.y + f, h + f), f = (1 - d/2)^0.1, and only if P.y + f >= h; it folds the vertex's
    ///         smoothing into its level delta, which renews the ±1 m smoothing range. Level and raise
    ///         deltas are clamped to ±8 m from the generated terrain.
    ///     </para>
    ///     <para>
    ///         So the hoe levels toward a height that already exists on the ground. This tool aims "Level
    ///         ground" with AltPlace (build's noSnap) at a point Q whose terrain height is the target y
    ///         (a sampled vertex within epsilon of y, or the y crossing found by bisection between a vertex
    ///         below and one above), so each op pulls the ground within 3 m toward exactly y, and the
    ///         flattened patch is where the next Q is found. With no ground at y in reach it raises (fill),
    ///         or, for a cut, digs with a carried pickaxe: <c>digg_v3</c> spawned where the swing hits
    ///         terrain (Attack.DoMeleeAttack, Attack.SpawnOnHitTerrain). The decisions live in
    ///         <see cref="LevelLoop" /> and <see cref="PickaxePlanner" /> (TerrainPlan.cs, Unity-free);
    ///         this class runs them in game.
    ///     </para>
    /// </summary>
    internal static class TerrainLevel
    {
        public const int MaxTimeoutMs = LevelLoop.MaxTimeoutMs;
        public const int DefaultMaxOps = LevelLoop.DefaultMaxOps;
        public const int MaxOpsCap = LevelLoop.MaxOpsCap;
        public const float MaxSide = 32f;         // largest rectangle side
        public const string LevelPiece = "mud_road_v2";
        public const string RaisePiece = "raise_v2";
        private const float SeedMargin = 4f;      // ground this far around the area may hold the seed point
        private const int MainThreadMs = 5000;
        private const int MaxListed = 50;
        private const int StaminaStallMs = 15000; // stamina not rising this long ends a wait for a swing
        private const int AttackEndMs = 4000;

        private static readonly object Lock = new object();
        private static bool _running;
        private static volatile bool _cancel;

        private static readonly AccessTools.FieldRef<TerrainComp, float[]> LevelDeltaRef =
            AccessTools.FieldRefAccess<TerrainComp, float[]>("m_levelDelta");
        private static readonly AccessTools.FieldRef<TerrainComp, float[]> SmoothDeltaRef =
            AccessTools.FieldRefAccess<TerrainComp, float[]>("m_smoothDelta");
        private static readonly AccessTools.FieldRef<TerrainComp, int> CompWidthRef =
            AccessTools.FieldRefAccess<TerrainComp, int>("m_width");

        public static void Cancel()
        {
            lock (Lock)
                if (_running) _cancel = true;
        }

        /// <summary>HTTP-thread side: level the area and block until it stops.</summary>
        public static string LevelArea(LevelAreaRequest req)
        {
            lock (Lock)
            {
                if (_running) return Json.Error("level_area is already running");
                _running = true;
                _cancel = false;
            }
            try
            {
                return Run(req);
            }
            finally
            {
                lock (Lock)
                {
                    _running = false;
                    _cancel = false;
                }
            }
        }

        private static string Run(LevelAreaRequest req)
        {
            var clock = Stopwatch.StartNew();
            if (!Main(() => BuildGrid(req), out var grid, out var merr)) return Json.Error(merr);
            if (grid == null) return Json.Error("the area's terrain is not loaded (go closer)");
            if (!Main(Tools, out var tools, out merr)) return Json.Error(merr);
            if (tools.Error != null) return Json.Error(tools.Error);
            var stoneBefore = tools.Stone;

            var outcome = new LevelLoop(req, grid, tools, new GameWorld(clock, tools)).Run();
            if (outcome.Error != null) return Json.Error(outcome.Error);
            var before = Stats(outcome.Samples, req.Y, req.Tolerance, true);
            var after = Stats(outcome.Samples, req.Y, req.Tolerance, false);
            var stoneAfter = stoneBefore;
            if (!req.DryRun && Main(Tools, out var tEnd, out _) && tEnd.Error == null) stoneAfter = tEnd.Stone;
            return Result(req, grid, outcome, before, after, tools, stoneBefore, stoneAfter, clock.ElapsedMilliseconds);
        }

        /// <summary>The game side of <see cref="LevelLoop" />: every call reads or acts through the game's own paths.</summary>
        private sealed class GameWorld : ILevelWorld
        {
            private readonly Stopwatch _clock;
            private readonly LevelTools _tools;

            public GameWorld(Stopwatch clock, LevelTools tools)
            {
                _clock = clock;
                _tools = tools;
            }

            public bool Cancelled => _cancel;
            public long ElapsedMs => _clock.ElapsedMilliseconds;

            public string Measure(TerrainGrid g)
            {
                return Main(() => MeasureGrid(g), out _, out var err) ? null : err;
            }

            public bool PlayerPos(out float x, out float y, out float z)
            {
                x = y = z = 0f;
                if (!Main(() => Player.m_localPlayer != null ? Player.m_localPlayer.transform.position : new Vector3(float.NaN, 0f, 0f),
                        out var pos, out _) || float.IsNaN(pos.x)) return false;
                x = pos.x;
                y = pos.y;
                z = pos.z;
                return true;
            }

            public bool Bisect(float ax, float az, float bx, float bz, float y, float eps, out float qx, out float qz, out float qh)
            {
                qx = qz = 0f;
                qh = float.NaN;
                if (!Main(() =>
                    {
                        LevelLoop.Bisect(GroundAt, ax, az, bx, bz, y, eps, out var rx, out var rz, out var rh);
                        return new Vector3(rx, rz, rh);
                    }, out var r, out _)) return false;
                qx = r.x;
                qz = r.y;
                qh = r.z;
                return true;
            }

            // Place the batch's ops with the build job. Returns a stop reason (anything but completed) or null.
            public string Place(bool raise, List<LevelOp> batch, int timeoutMs, out string detail)
            {
                detail = null;
                // cancel_actions between batches (after a level batch, before the raise batch) finds no
                // job running for Actions.Cancel to stop.
                if (_cancel) return "cancelled";
                var breq = new BuildRequest { Piece = raise ? RaisePiece : LevelPiece, NoSnap = true, SnapTolerance = 0.05f };
                foreach (var o in batch) breq.Targets.Add(new BuildTarget { X = o.X, Z = o.Z });
                breq.TimeoutMs = (int)Math.Max(1000, Math.Min(batch.Count * Actions.BuildDefaultMsPerTarget + 15000, timeoutMs));
                var body = Actions.Build(breq);
                for (var i = 0; i < batch.Count; i++) batch[i].Result = breq.Targets[i].Result;
                return Stop(body, out detail);
            }

            public string RaiseRefused(out string detail)
            {
                if (Main(Tools, out var t2, out _) && t2.Error == null && t2.Stone >= RaiseStone(t2))
                {
                    detail = "Raise ground needs a workbench in range of the player";
                    return "missing_station";
                }
                detail = "Raise ground costs " + _tools.RaiseCost;
                return "out_of_materials";
            }

            public void Sleep(int ms)
            {
                Thread.Sleep(ms);
            }

            public SwingPlan PlanSwing(SwingQuery q)
            {
                if (q.Collect == null || q.HereOnly)
                    return Main(() => Player.m_localPlayer == null ? null : PickaxePlanner.Choose(q, new PhysicsProbe(q.Spec, Player.m_localPlayer)),
                        out var plan, out _) ? plan : null;
                // A pit floor lists every swing over the fine stand grid: one aim point per main-thread call, so no frame
                // runs more than one aim's sweeps.
                SwingPlan best = null;
                q.AimCount = 1;
                for (q.AimFrom = 0; ; q.AimFrom++)
                {
                    if (!Main(() => Player.m_localPlayer == null ? null : PickaxePlanner.Choose(q, new PhysicsProbe(q.Spec, Player.m_localPlayer)),
                            out var part, out _)) break;
                    if (part != null && (best == null || part.Cost > best.Cost)) best = part;
                    if (q.AimFrom + 1 >= q.AimsFound) break;
                }
                q.AimFrom = 0;
                q.AimCount = 0;
                return best;
            }

            public string WalkTo(float x, float z, int timeoutMs)
            {
                if (_cancel) return "cancelled";
                var body = Actions.MoveTo(x, z, 0.3f, false, timeoutMs);
                var parsed = MiniJson.Parse(body) as Dictionary<string, object>;
                if (parsed == null) return "error";
                if (!(parsed.TryGetValue("ok", out var ok) && ok is bool b && b))
                    return parsed.TryGetValue("error", out var e) && e as string == "busy" ? "busy" : "error";
                return parsed.TryGetValue("stopped", out var so) ? so as string : "error";
            }

            // Equip the pickaxe the game's way (Humanoid.EquipItem, as the build job does for the hoe), wait for
            // the stamina a swing costs, face the yaw and swing through the swing job (Humanoid.StartAttack), then
            // wait for the attack to end, when its trigger frame has dug.
            public string Swing(float yaw, out string detail)
            {
                detail = null;
                if (_cancel) return "cancelled";
                var spec = _tools.Pick;
                if (!Main(() => EquipPickaxe(spec), out var eq, out var err)) { detail = err; return "not_in_game"; }
                if (eq != null) { detail = eq; return eq == "tool_broken" ? "tool_broken" : "error"; }

                var rise = _clock.ElapsedMilliseconds;
                var best = -1f;
                while (true)
                {
                    if (_cancel) return "cancelled";
                    if (!Main(() =>
                        {
                            var p = Player.m_localPlayer;
                            return p == null ? -1f : p.HaveStamina(spec.Stamina + 0.1f) ? float.MaxValue : p.GetStamina();
                        }, out var st, out err)) { detail = err; return "not_in_game"; }
                    if (st < 0f) return "not_in_game";
                    if (st == float.MaxValue) break;
                    if (st > best + 0.001f)
                    {
                        best = st;
                        rise = _clock.ElapsedMilliseconds;
                    }
                    else if (_clock.ElapsedMilliseconds - rise > StaminaStallMs)
                    {
                        detail = "stamina stopped rising below the swing's cost (" + spec.Stamina + ")";
                        return "no_stamina";
                    }
                    Thread.Sleep(250);
                }

                var body = Actions.Swing(1, false, yaw);
                var parsed = MiniJson.Parse(body) as Dictionary<string, object>;
                if (parsed == null) { detail = body; return "error"; }
                if (!(parsed.TryGetValue("ok", out var ok) && ok is bool b && b))
                {
                    detail = parsed.TryGetValue("error", out var e) ? e as string : body;
                    return detail == "busy" ? "busy" : "error";
                }
                var stopped = parsed.TryGetValue("stopped", out var so) ? so as string : null;
                if (stopped != "completed")
                {
                    detail = "the swing job stopped as " + stopped;
                    return stopped == "no_weapon" ? "error" : stopped ?? "error";
                }
                var waited = 0;
                while (waited < AttackEndMs)
                {
                    Thread.Sleep(100);
                    waited += 100;
                    if (!Main(() => Player.m_localPlayer != null && Player.m_localPlayer.InAttack(), out var inAttack, out _) || !inAttack) break;
                }
                return null;
            }
        }

        private static string EquipPickaxe(SwingSpec spec)
        {
            var p = Player.m_localPlayer;
            if (p == null) return "not_in_game";
            ItemDrop.ItemData pick = null;
            foreach (var it in p.GetInventory().GetAllItems())
            {
                if (ItemPrefab(it) != spec.Item) continue;
                if (it.m_shared.m_useDurability && it.m_durability <= 0f) continue;
                if (pick == null || p.IsItemEquiped(it)) pick = it;
            }
            if (pick == null) return "tool_broken";
            if (!p.IsItemEquiped(pick)) p.EquipItem(pick);
            return p.IsItemEquiped(pick) ? null : "the game did not equip " + spec.Item;
        }

        private static string Stop(string body, out string detail)
        {
            detail = null;
            var parsed = MiniJson.Parse(body) as Dictionary<string, object>;
            if (parsed == null) { detail = body; return "error"; }
            if (!(parsed.TryGetValue("ok", out var ok) && ok is bool b && b))
            {
                detail = parsed.TryGetValue("error", out var e) ? e as string : body;
                return detail == "busy" ? "busy" : "error";
            }
            var stopped = parsed.TryGetValue("stopped", out var so) ? so as string : null;
            if (stopped == null || stopped == "completed") return null;
            if (stopped.StartsWith("error: ", StringComparison.Ordinal))
            {
                detail = stopped.Substring(7);
                return "error";
            }
            return stopped;
        }

        /// <summary>
        ///     Attack.DoMeleeAttack's hit test, run with the same physics queries from a pose: origin = feet +
        ///     m_attackHeight up + m_attackOffset right (m_attackOriginJoint empty, so the character transform),
        ///     direction = the body's forward (m_maxYAngle 0), a sphere of m_attackRayWidth cast every 4° across
        ///     m_attackAngle (vertical sweep: Quaternion.Euler(a, 0, 0), from up to down), distance
        ///     m_attackRange - m_attackRayWidth, mask m_attackMaskTerrain, nearest hit per ray. The terrain
        ///     point is the first / average / closest of the Heightmap's hits; with m_pickaxeSpecial any other
        ///     object earlier in the hit list means no dig.
        /// </summary>
        private sealed class PhysicsProbe : ISwingProbe
        {
            // Attack.m_attackMaskTerrain (Attack.Start).
            private static readonly int Mask = LayerMask.GetMask("Default", "static_solid", "Default_small", "piece", "piece_nonsolid",
                "terrain", "character", "character_net", "character_ghost", "hitbox", "character_noenv", "vehicle");
            private static readonly RaycastHit[] Buf = new RaycastHit[128];
            private readonly SwingSpec _s;
            private readonly Player _p;

            public PhysicsProbe(SwingSpec spec, Player player)
            {
                _s = spec;
                _p = player;
            }

            public float Ground(float x, float z) => GroundAt(x, z);

            public bool Predict(float sx, float sz, float feetY, float yawDeg, out float hx, out float hy, out float hz)
            {
                hx = hy = hz = float.NaN;
                var rot = Quaternion.Euler(0f, yawDeg, 0f);
                var forward = rot * Vector3.forward;
                var right = rot * Vector3.right;
                var origin = new Vector3(sx, feetY, sz) + Vector3.up * _s.Height + right * _s.Offset;
                var half = _s.Angle / 2f;
                var range = _s.Range;
                var order = new List<GameObject>();
                var terrainPoints = new List<Vector3>();
                var terrainDist = new List<float>();
                GameObject terrain = null;
                for (var a = -half; a <= half; a += _s.StepDeg)
                {
                    var q = _s.Vertical ? Quaternion.Euler(a, 0f, 0f) : Quaternion.Euler(0f, -a, 0f);
                    var dir = rot * (q * Vector3.forward);
                    var n = _s.RayWidth > 0f
                        ? Physics.SphereCastNonAlloc(origin, _s.RayWidth, dir, Buf, Mathf.Max(0f, range - _s.RayWidth), Mask, QueryTriggerInteraction.Ignore)
                        : Physics.RaycastNonAlloc(origin, dir, Buf, range, Mask, QueryTriggerInteraction.Ignore);
                    var hits = new List<RaycastHit>();
                    for (var i = 0; i < n; i++) hits.Add(Buf[i]);
                    hits.Sort((x, y) => x.distance.CompareTo(y.distance));
                    foreach (var h in hits)
                    {
                        if (h.collider.gameObject == _p.gameObject) continue;
                        var point = h.point;
                        if (h.normal == -dir && h.point == Vector3.zero)
                            point = h.collider is MeshCollider ? origin + dir * range : h.collider.ClosestPoint(origin);
                        if (_s.Angle < 180f && Vector3.Dot(point - origin, forward) <= 0f) continue;
                        var go = Projectile.FindHitObject(h.collider);
                        if (go == null || go == _p.gameObject) continue;
                        var vagon = go.GetComponent<Vagon>();
                        if (vagon != null && vagon.IsAttached(_p)) continue;
                        var c = go.GetComponent<Character>();
                        if (c != null)
                        {
                            var enemy = BaseAI.IsEnemy(_p, c) || (c.GetBaseAI() != null && c.GetBaseAI().IsAggravatable());
                            if (!_p.IsPVPEnabled() && !enemy) continue; // the swing passes friends
                        }
                        if (!order.Contains(go)) order.Add(go);
                        if (go.GetComponent<Heightmap>() != null && (terrain == null || terrain == go))
                        {
                            terrain = go;
                            terrainPoints.Add(point);
                            terrainDist.Add(h.distance);
                        }
                        break; // m_hitThroughWalls is off for every pickaxe
                    }
                    if (terrain != null && _s.HitPoint == 2) break; // First: later rays cannot change the dig
                }
                if (terrain == null) return false;
                // DoMeleeAttack digs at the first Heightmap in the hit list, and with m_pickaxeSpecial only if no
                // other object came before it.
                var at = order.IndexOf(terrain);
                if (_s.PickaxeSpecial && at > 0) return false;
                Vector3 p;
                if (_s.HitPoint == 2) p = terrainPoints[0];
                else if (_s.HitPoint == 1)
                {
                    p = Vector3.zero;
                    foreach (var tp in terrainPoints) p += tp;
                    p /= terrainPoints.Count;
                }
                else
                {
                    var bi = 0;
                    for (var i = 1; i < terrainDist.Count; i++)
                        if (terrainDist[i] < terrainDist[bi]) bi = i;
                    p = terrainPoints[bi];
                }
                hx = p.x;
                hy = p.y;
                hz = p.z;
                return true;
            }
        }

        // ---- main-thread reads ----

        private static float GroundAt(float x, float z)
        {
            var zs = ZoneSystem.instance;
            return zs != null && zs.GetGroundHeight(new Vector3(x, 0f, z), out var h) ? h : float.NaN;
        }

        internal static TerrainGrid BuildGrid(LevelAreaRequest req)
        {
            var center = new Vector3((req.X1 + req.X2) * 0.5f, 0f, (req.Z1 + req.Z2) * 0.5f);
            var hm = Heightmap.FindHeightmap(center);
            if (hm == null) return null;
            var g = new TerrainGrid { Scale = hm.m_scale };
            var origin = hm.transform.position - new Vector3(hm.m_width / 2 * hm.m_scale, 0f, hm.m_width / 2 * hm.m_scale);
            g.Ox = origin.x;
            g.Oz = origin.z;
            // The area's samples are the vertices of the terrain cells that cover the rectangle.
            var ai0 = Mathf.FloorToInt((req.X1 - g.Ox) / g.Scale + 1e-4f);
            var ai1 = Mathf.CeilToInt((req.X2 - g.Ox) / g.Scale - 1e-4f);
            var aj0 = Mathf.FloorToInt((req.Z1 - g.Oz) / g.Scale + 1e-4f);
            var aj1 = Mathf.CeilToInt((req.Z2 - g.Oz) / g.Scale - 1e-4f);
            var m = Mathf.CeilToInt(SeedMargin / g.Scale);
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

        // Heights, and from the vertex's TerrainComp (read only) the smoothing delta the hoe has spent and the
        // generated height (TerrainComp.ApplyToHeightmap: h = clamp(base + level + smooth, base - 8, base + 8)).
        internal static bool MeasureGrid(TerrainGrid g)
        {
            var zs = ZoneSystem.instance;
            for (var i = 0; i < g.Ni; i++)
            for (var j = 0; j < g.Nj; j++)
            {
                var k = g.K(i, j);
                var pos = new Vector3(g.X(i), 0f, g.Z(j));
                var h = zs != null && zs.GetGroundHeight(pos, out var gh) ? gh : float.NaN;
                g.H[k] = h;
                g.Smooth[k] = 0f;
                g.Level[k] = 0f;
                g.Base[k] = h;
                if (float.IsNaN(h)) continue;
                var tc = TerrainComp.FindTerrainCompiler(pos);
                if (tc == null) continue;
                var level = LevelDeltaRef(tc);
                var smooth = SmoothDeltaRef(tc);
                if (level == null || smooth == null) continue;
                var w = CompWidthRef(tc);
                var cpos = tc.transform.position;
                var vx = Mathf.FloorToInt((pos.x - cpos.x) / g.Scale + 0.5f) + w / 2;
                var vy = Mathf.FloorToInt((pos.z - cpos.z) / g.Scale + 0.5f) + w / 2;
                if (vx < 0 || vy < 0 || vx > w || vy > w) continue;
                var idx = vy * (w + 1) + vx;
                if (idx >= level.Length) continue;
                g.Smooth[k] = smooth[idx];
                g.Level[k] = level[idx];
                g.Base[k] = h - Mathf.Clamp(level[idx] + smooth[idx], -LevelLoop.ClampDepth, LevelLoop.ClampDepth);
            }
            return true;
        }

        private static string ItemPrefab(ItemDrop.ItemData it)
        {
            return it.m_dropPrefab != null ? it.m_dropPrefab.name : it.m_shared.m_name;
        }

        private static GameObject CarriedPiece(Player p, string name)
        {
            foreach (var item in p.GetInventory().GetAllItems())
            {
                var table = item.m_shared.m_buildPieces;
                if (table == null) continue;
                foreach (var go in table.m_pieces)
                    if (go != null && go.name == name) return go;
            }
            return null;
        }

        private static LevelTools Tools()
        {
            var t = new LevelTools();
            var p = Player.m_localPlayer;
            if (p == null || ZNetScene.instance == null)
            {
                t.Error = "not_in_game";
                return t;
            }
            // Terrain ops have no ZNetView, so ZNetScene may not index them: take the hoe's own piece first.
            var lp = CarriedPiece(p, LevelPiece) ?? ZNetScene.instance.GetPrefab(LevelPiece);
            var rp = CarriedPiece(p, RaisePiece) ?? ZNetScene.instance.GetPrefab(RaisePiece);
            var lop = lp != null ? lp.GetComponent<TerrainOp>() : null;
            var rop = rp != null ? rp.GetComponent<TerrainOp>() : null;
            if (lop == null)
            {
                t.Error = LevelPiece + " (Level ground) is not a TerrainOp in this game version";
                return t;
            }
            t.LevelRadius = lop.m_settings.GetRadius();
            if (lop.m_settings.m_smooth) t.LevelRadius = lop.m_settings.m_smoothRadius;
            if (rop != null)
            {
                t.RaiseRadius = rop.m_settings.m_raiseRadius;
                t.RaiseDelta = rop.m_settings.m_raiseDelta;
                t.RaisePower = rop.m_settings.m_raisePower;
                var piece = rp.GetComponent<Piece>();
                if (piece != null)
                {
                    var parts = new List<string>();
                    foreach (var r in piece.m_resources)
                        if (r.m_resItem != null)
                            parts.Add(r.m_amount + " " + Localization.instance.Localize(r.m_resItem.m_itemData.m_shared.m_name));
                    t.RaiseCost = string.Join(", ", parts);
                }
            }
            ItemDrop.ItemData pick = null;
            TerrainOp dig = null;
            foreach (var item in p.GetInventory().GetAllItems())
            {
                var table = item.m_shared.m_buildPieces;
                if (table != null)
                    foreach (var go in table.m_pieces)
                    {
                        if (go == null) continue;
                        if (go.name == LevelPiece) t.LevelCarried = true;
                        if (go.name == RaisePiece) t.RaiseCarried = true;
                    }
                // A digging tool: its primary attack hits terrain and spawns a lowering TerrainOp there.
                var spawn = item.m_shared.m_spawnOnHitTerrain;
                var op = spawn != null ? spawn.GetComponentInChildren<TerrainOp>() : null;
                if (op == null || !op.m_settings.m_raise || op.m_settings.m_raiseDelta >= 0f || item.m_shared.m_attack == null ||
                    !item.m_shared.m_attack.m_hitTerrain) continue;
                var usable = !item.m_shared.m_useDurability || item.m_durability > 0f;
                var better = pick == null || (usable && pick.m_shared.m_useDurability && pick.m_durability <= 0f) ||
                             (usable && p.IsItemEquiped(item));
                if (!better) continue;
                pick = item;
                dig = op;
            }
            if (pick != null)
            {
                var a = pick.m_shared.m_attack;
                if (a.m_attackType != Attack.AttackType.Vertical && a.m_attackType != Attack.AttackType.Horizontal)
                    t.PickError = "the pickaxe's attack type " + a.m_attackType + " is not a melee sweep";
                else if (!string.IsNullOrEmpty(a.m_attackOriginJoint))
                    t.PickError = "the pickaxe swings from bone " + a.m_attackOriginJoint + " (animation-dependent origin)";
                else if (a.m_maxYAngle != 0f)
                    t.PickError = "the pickaxe's attack follows the look pitch (m_maxYAngle " + a.m_maxYAngle + ")";
                else
                    t.Pick = new SwingSpec
                    {
                        Item = ItemPrefab(pick), Name = Localization.instance.Localize(pick.m_shared.m_name),
                        Vertical = a.m_attackType == Attack.AttackType.Vertical, Range = a.m_attackRange, Height = a.m_attackHeight,
                        Offset = a.m_attackOffset, Angle = a.m_attackAngle, RayWidth = a.m_attackRayWidth, MaxYAngle = a.m_maxYAngle,
                        HitPoint = (int)a.m_hitPointtype, PickaxeSpecial = a.m_pickaxeSpecial, Stamina = a.m_attackStamina,
                        DigPiece = pick.m_shared.m_spawnOnHitTerrain.name, DigRadius = dig.m_settings.m_raiseRadius,
                        DigDelta = dig.m_settings.m_raiseDelta, DigPower = dig.m_settings.m_raisePower
                    };
            }
            if (!t.LevelCarried) t.Error = "no carried tool offers " + LevelPiece + " (Level ground): carry a hoe";
            t.Stone = p.GetInventory().CountItems("$item_stone");
            return t;
        }

        private static int RaiseStone(LevelTools t)
        {
            var n = 0;
            foreach (var part in t.RaiseCost.Split(','))
            {
                var bits = part.Trim().Split(' ');
                if (bits.Length > 0 && int.TryParse(bits[0], out var k)) n = Math.Max(n, k);
            }
            return n;
        }

        // ---- helpers ----

        private static bool Main<T>(Func<T> f, out T result, out string error)
        {
            error = null;
            if (!MainThreadDispatcher.RunBlocking(f, MainThreadMs, out result, out var ex))
            {
                error = "the game did not tick (paused or quit)";
                return false;
            }
            if (ex == null) return true;
            error = ex.Message;
            return false;
        }

        private static string Stats(List<LevelSample> samples, float y, float tol, bool initial)
        {
            float min = float.MaxValue, max = float.MinValue, sum = 0f, sumAbs = 0f, maxAbs = 0f;
            int n = 0, within = 0;
            foreach (var s in samples)
            {
                if (s.NoGoal) continue; // not in the request's goals
                var h = initial ? s.H0 : s.H;
                if (float.IsNaN(h)) continue;
                var d = h - s.Ty; // y, or a protected vertex's minimum above it
                n++;
                min = Math.Min(min, d);
                max = Math.Max(max, d);
                sum += d;
                sumAbs += Math.Abs(d);
                maxAbs = Math.Max(maxAbs, Math.Abs(d));
                if (Math.Abs(d) <= s.Tol) within++;
            }
            if (n == 0) return "{\"samples\":0}";
            return "{\"samples\":" + Containers.N(n) + ",\"within\":" + Containers.N(within) +
                   ",\"minDev\":" + Containers.N(min) + ",\"maxDev\":" + Containers.N(max) +
                   ",\"meanDev\":" + Containers.N(sum / n) + ",\"meanAbsDev\":" + Containers.N(sumAbs / n) +
                   ",\"maxAbsDev\":" + Containers.N(maxAbs) + "}";
        }

        // clamp_8m's limit: the nearest height the engine lets the vertex reach, base -+ 8 m (LevelLoop.ClampDepth).
        private static float ClampLimit(TerrainGrid grid, LevelSample s, float y)
        {
            if (s.Blocked != "clamp_8m" || grid.Base == null) return float.NaN;
            var b = grid.Base[grid.K(s.I, s.J)];
            return y < b ? b - LevelLoop.ClampDepth : b + LevelLoop.ClampDepth;
        }

        private static string Result(LevelAreaRequest req, TerrainGrid grid, LevelOutcome o, string before, string after,
            LevelTools tools, int stoneBefore, int stoneAfter, long elapsedMs)
        {
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"dryRun\":").Append(req.DryRun ? "true" : "false")
                .Append(",\"stopped\":").Append(Json.Str(o.Stopped))
                .Append(ResultState.StopJson(ResultState.LevelArea, o.Stopped));
            if (o.Detail != null) sb.Append(",\"detail\":").Append(Json.Str(o.Detail));
            sb.Append(",\"mode\":").Append(Json.Str(req.Mode))
                .Append(",\"y\":").Append(Containers.N(req.Y))
                .Append(",\"tolerance\":").Append(Containers.N(req.Tolerance))
                .Append(",\"area\":{\"x1\":").Append(Containers.N(req.X1)).Append(",\"z1\":").Append(Containers.N(req.Z1))
                .Append(",\"x2\":").Append(Containers.N(req.X2)).Append(",\"z2\":").Append(Containers.N(req.Z2))
                .Append(",\"vertexSpacing\":").Append(Containers.N(grid.Scale)).Append('}')
                .Append(",\"before\":").Append(before)
                .Append(",\"after\":").Append(after)
                .Append(",\"ops\":{\"level\":").Append(Containers.N(o.LevelOps)).Append(",\"raise\":").Append(Containers.N(o.RaiseOps))
                .Append(",\"pickaxe\":").Append(Containers.N(o.DigOps)).Append(",\"swings\":").Append(Containers.N(o.Swings))
                .Append(",\"misses\":").Append(Containers.N(o.Misses))
                .Append(",\"passes\":").Append(Containers.N(o.Passes)).Append('}')
                .Append(",\"pitFloor\":").Append(o.PitFloor ? "true" : "false")
                .Append(",\"floorTolerance\":").Append(o.PitFloor ? Containers.N(Math.Max(req.Tolerance, LevelLoop.FloorTolerance)) : "null")
                .Append(",\"protected\":{\"vertices\":").Append(Containers.N(o.ProtectedCount))
                .Append(",\"belowMin\":").Append(Containers.N(o.ProtectedLowered)).Append('}')
                .Append(",\"reversals\":").Append(Containers.N(o.Reversals))
                .Append(",\"trimReversals\":").Append(Containers.N(o.TrimReversals))
                .Append(",\"tools\":{\"level\":{\"piece\":").Append(Json.Str(LevelPiece)).Append(",\"radius\":").Append(Containers.N(tools.LevelRadius))
                .Append("},\"raise\":{\"piece\":").Append(Json.Str(RaisePiece)).Append(",\"carried\":").Append(tools.RaiseCarried ? "true" : "false")
                .Append(",\"radius\":").Append(Containers.N(tools.RaiseRadius)).Append(",\"delta\":").Append(Containers.N(tools.RaiseDelta))
                .Append(",\"cost\":").Append(Json.Str(tools.RaiseCost)).Append('}')
                .Append(",\"pickaxe\":");
            var pk = tools.Pick;
            if (pk == null)
                sb.Append("{\"carried\":false,\"used\":false").Append(tools.PickError != null ? ",\"error\":" + Json.Str(tools.PickError) : "").Append('}');
            else
                sb.Append("{\"carried\":true,\"used\":").Append(req.Pickaxe && req.Mode != "raiseOnly" ? "true" : "false")
                    .Append(",\"item\":").Append(Json.Str(pk.Item)).Append(",\"name\":").Append(Json.Str(pk.Name))
                    .Append(",\"attack\":{\"type\":").Append(Json.Str(pk.Vertical ? "vertical" : "horizontal"))
                    .Append(",\"range\":").Append(Containers.N(pk.Range)).Append(",\"height\":").Append(Containers.N(pk.Height))
                    .Append(",\"offset\":").Append(Containers.N(pk.Offset)).Append(",\"angle\":").Append(Containers.N(pk.Angle))
                    .Append(",\"rayWidth\":").Append(Containers.N(pk.RayWidth)).Append(",\"maxYAngle\":").Append(Containers.N(pk.MaxYAngle))
                    .Append(",\"hitPoint\":").Append(Json.Str(pk.HitPoint == 2 ? "first" : pk.HitPoint == 1 ? "average" : "closest"))
                    .Append(",\"pickaxeSpecial\":").Append(pk.PickaxeSpecial ? "true" : "false")
                    .Append(",\"stamina\":").Append(Containers.N(pk.Stamina)).Append('}')
                    .Append(",\"dig\":{\"piece\":").Append(Json.Str(pk.DigPiece)).Append(",\"radius\":").Append(Containers.N(pk.DigRadius))
                    .Append(",\"delta\":").Append(Containers.N(pk.DigDelta)).Append(",\"power\":").Append(Containers.N(pk.DigPower)).Append("}}");
            sb.Append('}')
                .Append(",\"stone\":{\"before\":").Append(Containers.N(stoneBefore)).Append(",\"after\":").Append(Containers.N(stoneAfter)).Append('}');
            if (req.DryRun && o.DigTargets > 0)
            {
                sb.Append(",\"digTargets\":").Append(Containers.N(o.DigTargets));
                var w = o.NextSwing;
                if (w != null)
                    sb.Append(",\"nextSwing\":{\"stand\":{\"x\":").Append(Containers.N(w.StandX)).Append(",\"z\":").Append(Containers.N(w.StandZ))
                        .Append(",\"y\":").Append(Containers.N(w.FeetY)).Append("},\"yaw\":").Append(Containers.N(w.Yaw))
                        .Append(",\"hit\":{\"x\":").Append(Containers.N(w.HitX)).Append(",\"y\":").Append(Containers.N(w.HitY))
                        .Append(",\"z\":").Append(Containers.N(w.HitZ)).Append("},\"fromHere\":").Append(w.FromHere ? "true" : "false").Append('}');
            }
            if (o.Planned != null)
            {
                sb.Append(",\"nextPass\":[");
                for (var i = 0; i < o.Planned.Count; i++)
                {
                    var op = o.Planned[i];
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"piece\":").Append(Json.Str(op.Raise ? RaisePiece : LevelPiece))
                        .Append(",\"x\":").Append(Containers.N(op.X)).Append(",\"z\":").Append(Containers.N(op.Z));
                    if (!float.IsNaN(op.SeedY)) sb.Append(",\"levelTo\":").Append(Containers.N(op.SeedY));
                    sb.Append(",\"for\":{\"x\":").Append(Containers.N(op.For.X)).Append(",\"z\":").Append(Containers.N(op.For.Z))
                        .Append(",\"y\":").Append(Containers.N(op.For.H)).Append("}}");
                }
                sb.Append(']');
            }
            var missed = new List<LevelSample>();
            var ignored = 0;
            var states = new ResultState.Counts();
            foreach (var s in o.Samples)
            {
                if (s.NoGoal) { ignored++; continue; }
                if (float.IsNaN(s.H)) { missed.Add(s); continue; }
                if (Math.Abs(s.H - s.Ty) <= s.Tol) { states.Add(ResultState.Done); continue; }
                if (s.Target || s.Blocked != null) missed.Add(s);
                else ignored++;
            }
            foreach (var s in missed) states.Add(ResultState.Row(ResultState.LevelArea, s.Blocked ?? (req.DryRun ? "pending" : "open")).State);
            sb.Append(",\"ignoredByMode\":").Append(Containers.N(ignored))
                .Append(",\"notReachedCount\":").Append(Containers.N(missed.Count))
                .Append(",\"notReached\":[");
            for (var i = 0; i < missed.Count && i < MaxListed; i++)
            {
                var s = missed[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"x\":").Append(Containers.N(s.X)).Append(",\"z\":").Append(Containers.N(s.Z))
                    .Append(",\"y\":").Append(Containers.N(s.H))
                    .Append(",\"dev\":").Append(Containers.N(s.H - s.Ty))
                    .Append(",\"reason\":").Append(Json.Str(s.Blocked ?? (req.DryRun ? "pending" : "open")))
                    .Append(ResultState.RowJson(ResultState.LevelArea, s.Blocked ?? (req.DryRun ? "pending" : "open"), ClampLimit(grid, s, req.Y)))
                    .Append('}');
            }
            sb.Append(']').Append(states.Json());
            sb.Append(",\"elapsedMs\":").Append(elapsedMs.ToString(CultureInfo.InvariantCulture)).Append('}');
            return sb.ToString();
        }
    }
}

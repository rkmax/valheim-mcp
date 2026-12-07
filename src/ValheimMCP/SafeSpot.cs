using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.AI;

namespace ValheimMCP
{
    /// <summary>
    ///     Whether ground mobs can walk up to where the player stands, answered with the game's own
    ///     navmesh (<c>safety_check</c>, the auto check, the HUD line and the route line). The rules and values are the constants below.
    ///
    ///     Engine facts this relies on (assembly_valheim, <c>Pathfinding</c>):
    ///     - Each agent type has its own navmesh, filtered by <c>AgentSettings.m_build.agentTypeID</c>
    ///       (<c>GetAgentID</c>). <c>FindValidPoint</c> filters by <c>(int)m_agentType</c> instead, a
    ///       different id, so ring points are sampled here with <c>NavMesh.SamplePosition</c> and the
    ///       real id.
    ///     - Tiles (32 m columns, key <c>(x, z, agentType)</c>) build one at a time, only while poked
    ///       in the last 30 s; a tile is usable once <c>NavMeshTile.m_instance.valid</c>. The check
    ///       pokes every tile within <see cref="TileWaitRadius" /> and waits for that, at most
    ///       <see cref="BudgetSeconds" /> of real time (the game stops building tiles while paused).
    ///     - <c>GetPath</c> snaps the target with an extended search (up to 12 m), which on a rock
    ///       lands on the ground below; <c>HavePath</c> (<c>havePath: true</c>) snaps it 1 m only. The
    ///       target is the player spot already sampled on that agent's navmesh, so it does not move.
    ///     Main thread only, except <see cref="CheckBlocking" />.
    /// </summary>
    internal static class SafeSpot
    {
        // ---- Definitions (normative) ----
        private const float RingMin = 20f;
        internal const float RingMax = 40f;
        private const float AgentScanRadius = 80f;
        private const float RangedRadius = 60f;
        private const float DefaultMeleeReach = 3f;
        internal const float SpotMaxVertical = 1f;
        internal const float BudgetSeconds = 10f;
        internal const float ShowSeconds = 4f;
        private const float AutoStillSeconds = 2f;
        private const float AutoMinHeight = 1.5f;
        private const float AutoThreatRadius = 40f;
        private const float AutoRearmDistance = 5f;
        private const float DungeonY = 4000f;

        // ---- Sampling choices ----
        private static readonly float[] RingRadii = { RingMin, (RingMin + RingMax) / 2f, RingMax };
        private const int RingAngles = 16;
        private const float RingSampleRadius = 4f;
        private const float TileWaitRadius = 64f;   // tiles within this are waited on: a route may leave the ring
        private const float PokeInterval = 0.5f;
        private const float StillTolerance = 0.3f;  // moving less than this counts as standing still
        private const float AutoGateInterval = 0.5f;
        private const int GroundProbes = 16;        // ring points whose partial path finds the nearest ground
        private static readonly float[] NearestMeshRadii = { 1.5f, 3f, 6f, 12f };
        private const double EvalFrameBudgetMs = 4.0; // navmesh queries per frame once the tiles are built

        // ---- Pathfinding internals (no publicizer) ----
        private static readonly MethodInfo GetAgentIdMethod = AccessTools.Method(typeof(Pathfinding), "GetAgentID");
        private static readonly MethodInfo GetSettingsMethod = AccessTools.Method(typeof(Pathfinding), "GetSettings");
        private static readonly MethodInfo PokeTileMethod = AccessTools.Method(typeof(Pathfinding), "PokeTile");
        private static readonly FieldInfo TilesField = AccessTools.Field(typeof(Pathfinding), "m_tiles");
        private static readonly Type TileType = AccessTools.Inner(typeof(Pathfinding), "NavMeshTile");
        private static readonly FieldInfo TileInstanceField = TileType != null ? AccessTools.Field(TileType, "m_instance") : null;
        private static readonly Type SettingsType = AccessTools.Inner(typeof(Pathfinding), "AgentSettings");
        private static readonly FieldInfo AreaMaskField = SettingsType != null ? AccessTools.Field(SettingsType, "m_areaMask") : null;
        private static readonly FieldInfo CanWalkField = SettingsType != null ? AccessTools.Field(SettingsType, "m_canWalk") : null;
        private static readonly FieldInfo CanSwimField = SettingsType != null ? AccessTools.Field(SettingsType, "m_canSwim") : null;
        private static readonly FieldInfo SwimDepthField = SettingsType != null ? AccessTools.Field(SettingsType, "m_swimDepth") : null;

        private static readonly Color SafeColor = new Color32(0x4C, 0xD9, 0x64, 0xFF);
        private static readonly Color CautionColor = new Color32(0xFF, 0xCC, 0x00, 0xFF);
        private static readonly Color ReachableColor = new Color32(0xFF, 0x3B, 0x30, 0xFF);
        private static readonly Color UnknownColor = new Color32(0xA0, 0xA0, 0xA0, 0xFF);

        /// <summary>A non-tamed hostile that can attack, as seen by the check.</summary>
        internal sealed class Creature
        {
            public Character Character;
            public string Name;
            public Pathfinding.AgentType Agent;
            public float Distance;
            public bool Flying;
            public bool Ranged;
            public float Melee; // largest m_aiAttackRange of its melee weapons, 0 = none
        }

        /// <summary>One agent type of the check's set, with what the check found on its navmesh.</summary>
        internal sealed class AgentCheck
        {
            public Pathfinding.AgentType Type;
            public int AgentTypeId;
            public int AreaMask;
            public bool CanSwim;
            public float SwimDepth;
            public readonly List<Vector3Int> Tiles = new List<Vector3Int>();
            public bool Ready;          // every tile built when evaluated
            public bool Evaluated;
            public bool SpotOnMesh;     // the player spot is on this agent's navmesh
            public Vector3 Spot;
            public readonly List<Vector3> Ring = new List<Vector3>(); // ring points on this navmesh, nearest ring first
            public bool Reachable;
            public readonly List<Vector3> Route = new List<Vector3>(); // ring point -> spot, when reachable
            public bool HasGround;      // nearest reachable ground point found
            public Vector3 Ground;

            public NavMeshQueryFilter Filter => new NavMeshQueryFilter { agentTypeID = AgentTypeId, areaMask = AreaMask };

            public string Status =>
                !Evaluated ? "navmesh_not_ready" :
                Reachable ? "reachable" :
                Ring.Count == 0 ? "no_ground_navmesh" :
                !SpotOnMesh ? "not_on_navmesh" : "no_path";
        }

        /// <summary>Everything one check saw; the cut builds on it.</summary>
        internal sealed class CheckContext
        {
            public Vector3 Feet;
            public string Verdict;
            public string Message; // the text returned to the AI client, English
            public Func<string> HudMessage; // the same text for the HUD, in the game's language, without colour
            public float? Height;
            public readonly List<AgentCheck> Agents = new List<AgentCheck>();
            public readonly List<Creature> Creatures = new List<Creature>(); // ground creatures within AgentScanRadius
        }

        private sealed class Run
        {
            public bool Manual;
            public CheckContext Ctx;
            public float StartedAt;     // Time.unscaledTime: the budget runs while the game is paused
            public float NextPoll;
            public IEnumerator Eval;    // the evaluation, advanced a few milliseconds per frame
            public ManualResetEventSlim Done;
            public string Json;
        }

        private static bool _init;
        private static bool _auto;
        private static bool _route;
        private static bool _cut;
        private static Run _run;
        private static string _lastJson;
        private static CheckContext _lastCtx;

        // HUD line under the crosshair.
        private static TMP_Text _text;
        private static Func<string> _hudLine;
        private static float _hudUntil;

        // Route line: shown until _routeUntil (infinity while the route toggle holds it).
        private static WorldLine _routeLine;
        private static WorldLine _routeMark;
        private static float _routeUntil;

        // Auto check.
        private static Vector3 _stillAnchor;
        private static float _stillSince;
        private static float _nextGate;
        private static bool _armed = true;
        private static Vector3 _usedSpot;

        private static void EnsureInit()
        {
            if (_init) return;
            _init = true;
            _auto = ModConfig.SafeSpotAuto;
        }

        // ---------------------------------------------------------------- tools

        /// <summary>
        ///     HTTP thread: start a manual check on the main thread and wait for its result (up to the
        ///     navmesh budget plus slack). Returns the Check JSON or {ok:false, error}.
        /// </summary>
        public static string CheckBlocking()
        {
            if (!MainThreadDispatcher.RunBlocking(StartManual, 5000, out var started, out var err))
                return Json.Error("timeout");
            if (err != null) return Json.Error(err.Message);
            if (started is string error) return error;
            var run = (Run)started;
            if (!run.Done.Wait((int)((BudgetSeconds + 4f) * 1000f))) return Json.Error("timeout");
            return run.Json;
        }

        /// <summary>The safety_state payload. Main thread.</summary>
        public static string State()
        {
            EnsureInit();
            if (Player.m_localPlayer == null) return Json.Error("not_in_game");
            return "{\"ok\":true,\"auto\":" + B(_auto) + ",\"route\":" + B(_route) + ",\"cut\":" + B(_cut) +
                   ",\"running\":" + B(_run != null) +
                   ",\"last\":" + (_lastJson ?? "null") + ",\"cutPlan\":" + (_cutPlanJson ?? "null") + "}";
        }

        /// <summary>safety_set: change the given toggles (memory only), then the state. Main thread.</summary>
        public static string Set(bool? auto, bool? route, bool? cut)
        {
            EnsureInit();
            if (Player.m_localPlayer == null) return Json.Error("not_in_game");
            if (auto.HasValue && auto.Value != _auto)
            {
                _auto = auto.Value;
                _stillSince = Time.time;
            }
            if (route.HasValue && route.Value != _route)
            {
                _route = route.Value;
                if (_route && _lastCtx != null && _lastCtx.Verdict == "reachable") ShowRoute(_lastCtx, true);
                else if (!_route) HideRoute();
            }
            if (cut.HasValue && cut.Value != _cut)
            {
                _cut = cut.Value;
                if (_cut) UpdateCut(_lastCtx);
                else ClearCut();
            }
            return State();
        }

        // ---------------------------------------------------------------- frame

        /// <summary>Advance a running check, the auto trigger, the HUD line and the route. Every frame.</summary>
        public static void Tick()
        {
            EnsureInit();
            var player = Player.m_localPlayer;
            if (_run != null) Step(_run, player);
            else if (_auto && player != null) AutoTick(player);
            if (player == null)
            {
                // No local player (main menu, after logout): the last check and its plan are stale.
                _lastJson = null;
                _lastCtx = null;
                if (_cutPlanJson != null) ClearCut();
            }
            UpdateHud(player);
            if (_cut)
            {
                SafeSpotCut.Tick();
                _cutPlanJson = SafeSpotCut.PlanJson;
            }
            if (_routeLine != null && (player == null || Time.unscaledTime >= _routeUntil)) HideRoute();
        }

        private static object StartManual()
        {
            EnsureInit();
            var player = Player.m_localPlayer;
            if (player == null) return Json.Error("not_in_game");
            if (_run != null) return Json.Error("busy");
            return Start(player, true);
        }

        private static Run Start(Player player, bool manual)
        {
            var run = new Run
            {
                Manual = manual, Ctx = new CheckContext { Feet = player.transform.position },
                StartedAt = Time.unscaledTime, Done = manual ? new ManualResetEventSlim(false) : null
            };
            var ctx = run.Ctx;
            var nav = Pathfinding.instance;
            string early = null;
            if (!player.IsOnGround() || player.IsAttached()) early = "not_on_ground";
            else if (player.IsSwimming()) early = "swimming";
            else if (ctx.Feet.y > DungeonY || player.InInterior()) early = "in_dungeon";
            else if (nav == null || ZoneSystem.instance == null) early = "navmesh_not_ready";
            else if (!InternalsFound()) early = "engine_mismatch";
            if (early != null)
            {
                ctx.Verdict = "unknown";
                Finish(run, ResultJson(ctx, "unknown", early, new List<string[]>()));
                return run;
            }

            foreach (var c in Scan(player, AgentScanRadius))
                if (!c.Flying) ctx.Creatures.Add(c);
            AddAgent(nav, ctx, Pathfinding.AgentType.Humanoid);
            ctx.Creatures.Sort((a, b) => a.Distance.CompareTo(b.Distance));
            foreach (var c in ctx.Creatures) AddAgent(nav, ctx, c.Agent);
            _run = run;
            Step(run, player);
            return run;
        }

        private static void AddAgent(Pathfinding nav, CheckContext ctx, Pathfinding.AgentType type)
        {
            foreach (var a in ctx.Agents)
                if (a.Type == type) return;
            var settings = GetSettingsMethod.Invoke(nav, new object[] { type });
            if (settings == null || !(bool)CanWalkField.GetValue(settings)) return; // fish swim, they do not come ashore
            var agent = new AgentCheck
            {
                Type = type,
                AgentTypeId = (int)GetAgentIdMethod.Invoke(nav, new object[] { type }),
                AreaMask = (int)AreaMaskField.GetValue(settings),
                CanSwim = (bool)CanSwimField.GetValue(settings),
                SwimDepth = (float)SwimDepthField.GetValue(settings)
            };
            // Tiles (Pathfinding.GetTile) whose square comes within TileWaitRadius: 19-23 at 32 m.
            var size = nav.m_tileSize;
            var feet = ctx.Feet;
            var reach = TileWaitRadius;
            int Tile(float v) => Mathf.FloorToInt((v + size / 2f) / size);
            for (var tx = Tile(feet.x - reach); tx <= Tile(feet.x + reach); tx++)
            for (var tz = Tile(feet.z - reach); tz <= Tile(feet.z + reach); tz++)
            {
                var dx = Mathf.Max(0f, Mathf.Abs(tx * size - feet.x) - size / 2f);
                var dz = Mathf.Max(0f, Mathf.Abs(tz * size - feet.z) - size / 2f);
                if (dx * dx + dz * dz <= reach * reach) agent.Tiles.Add(new Vector3Int(tx, tz, (int)type));
            }
            ctx.Agents.Add(agent);
        }

        // A check that throws still ends: the run clears (no lasting busy), the caller gets
        // {ok:false, error:"error", message} and the HUD stays quiet. The spot is used up, so the
        // auto check does not retry the same failure every few seconds.
        private static void Step(Run run, Player player)
        {
            try
            {
                Advance(run, player);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("Safe-spot check failed: " + e);
                _armed = false;
                _usedSpot = run.Ctx.Feet;
                Finish(run, "{\"ok\":false,\"error\":\"error\",\"message\":" + Json.Str(e.Message) + "}");
            }
        }

        private static void Advance(Run run, Player player)
        {
            if (player == null)
            {
                Finish(run, Json.Error("not_in_game"));
                return;
            }
            var nav = Pathfinding.instance;
            if (nav == null)
            {
                run.Ctx.Verdict = "unknown";
                Finish(run, ResultJson(run.Ctx, "unknown", "navmesh_not_ready", new List<string[]>()));
                return;
            }
            if (run.Eval == null)
            {
                var now = Time.unscaledTime;
                var timedOut = now - run.StartedAt >= BudgetSeconds;
                if (now < run.NextPoll && !timedOut) return;
                run.NextPoll = now + PokeInterval;

                var allReady = true;
                foreach (var a in run.Ctx.Agents)
                {
                    a.Ready = PokeTiles(nav, a);
                    allReady &= a.Ready;
                }
                if (!allReady && !timedOut) return;
                run.Eval = Evaluate(nav, player, run).GetEnumerator();
            }

            // The same queries in the same order as one pass, cut at query boundaries; Evaluate ends in Finish.
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed.TotalMilliseconds < EvalFrameBudgetMs)
                if (!run.Eval.MoveNext()) return;
        }

        // ---------------------------------------------------------------- evaluation

        // An iterator: each step is one navmesh query (or a few cheap ones), so Step can stop between them.
        private static IEnumerable Evaluate(Pathfinding nav, Player player, Run run)
        {
            var ctx = run.Ctx;
            var feet = ctx.Feet;
            foreach (var a in ctx.Agents)
                if (a.Ready)
                    foreach (var step in EvaluateAgent(nav, a, feet))
                        yield return step;

            var cautions = new List<string[]>(); // kind, name, detail
            string verdict, reason;
            var notReady = ctx.Agents.Exists(a => !a.Evaluated);
            var noGround = ctx.Agents.Exists(a => a.Evaluated && a.Ring.Count == 0);
            if (ctx.Agents.Exists(a => a.Reachable))
            {
                verdict = "reachable";
                reason = "path";
            }
            else if (notReady || noGround)
            {
                verdict = "unknown";
                reason = notReady ? "navmesh_not_ready" : "no_ground_navmesh";
            }
            else
            {
                Cautions(player, ctx, cautions);
                verdict = cautions.Count > 0 ? "caution" : "safe";
                reason = cautions.Count > 0 ? cautions[0][0] : "no_path";
            }
            var humanoid = ctx.Agents.Find(a => a.Type == Pathfinding.AgentType.Humanoid);
            if (humanoid != null && humanoid.HasGround) ctx.Height = feet.y - humanoid.Ground.y;
            ctx.Verdict = verdict;
            Finish(run, ResultJson(ctx, verdict, reason, cautions));
        }

        private static IEnumerable EvaluateAgent(Pathfinding nav, AgentCheck a, Vector3 feet)
        {
            a.Evaluated = true;
            var filter = a.Filter;
            // The player spot: this agent's navmesh within SpotMaxVertical of the feet, else it cannot stand there.
            if (NavMesh.SamplePosition(feet, out var spot, SpotMaxVertical, filter) &&
                Mathf.Abs(spot.position.y - feet.y) <= SpotMaxVertical)
            {
                a.SpotOnMesh = true;
                a.Spot = spot.position;
            }
            yield return null;

            // Ground on the ring: the terrain (or water surface for swimmers) under each ring point,
            // sampled on this agent's navmesh.
            var water = ZoneSystem.instance.m_waterLevel;
            for (var r = 0; r < RingRadii.Length; r++)
            for (var k = 0; k < RingAngles; k++)
            {
                var ang = (k + (r % 2) * 0.5f) * Mathf.PI * 2f / RingAngles;
                var p = new Vector3(feet.x + Mathf.Cos(ang) * RingRadii[r], feet.y, feet.z + Mathf.Sin(ang) * RingRadii[r]);
                if (ZoneSystem.instance.GetGroundHeight(p, out var ground)) p.y = ground;
                if (a.CanSwim) p.y = Mathf.Max(p.y, water - a.SwimDepth);
                if (NavMesh.SamplePosition(p, out var hit, RingSampleRadius, filter)) a.Ring.Add(hit.position);
                yield return null;
            }
            if (a.Ring.Count == 0) yield break;

            if (a.SpotOnMesh)
                foreach (var from in a.Ring)
                {
                    if (!nav.HavePath(from, a.Spot, a.Type))
                    {
                        yield return null;
                        continue;
                    }
                    a.Reachable = true;
                    // Same snap as HavePath (havePath: true), now keeping the corners for the route line.
                    nav.GetPath(from, a.Spot, a.Route, a.Type, requireFullPath: true, cleanup: true, havePath: true);
                    if (a.Route.Count == 0) a.Route.AddRange(new[] { from, a.Spot });
                    a.HasGround = true;
                    a.Ground = a.Spot;
                    yield break;
                }

            // Nearest reachable ground: a partial path from a ring point toward the spot ends at the
            // reachable point closest to it. Off the agent's navmesh, aim at the nearest navmesh point.
            var target = a.Spot;
            if (!a.SpotOnMesh)
            {
                var found = false;
                foreach (var radius in NearestMeshRadii)
                    if (NavMesh.SamplePosition(feet, out var near, radius, filter))
                    {
                        target = near.position;
                        found = true;
                        break;
                    }
                if (!found) yield break;
            }
            var step = Mathf.Max(1, a.Ring.Count / GroundProbes);
            var corners = new List<Vector3>();
            var best = float.PositiveInfinity;
            for (var i = 0; i < a.Ring.Count; i += step)
            {
                var got = nav.GetPath(a.Ring[i], target, corners, a.Type, requireFullPath: false, cleanup: false, havePath: true);
                yield return null;
                if (!got || corners.Count == 0) continue;
                var end = corners[corners.Count - 1];
                var d = Vector3.Distance(end, feet);
                if (d >= best) continue;
                best = d;
                a.HasGround = true;
                a.Ground = end;
            }
        }

        // No path for any agent: ranged hostiles in sight, and melee reach from the nearest reachable ground.
        private static void Cautions(Player player, CheckContext ctx, List<string[]> cautions)
        {
            var feet = ctx.Feet;
            var eye = player.GetEyePoint();
            var seen = new HashSet<string>();
            foreach (var c in ctx.Creatures)
            {
                if (!c.Ranged || c.Distance > RangedRadius || c.Character == null) continue;
                if (Physics.Linecast(c.Character.GetEyePoint(), eye, ViewBlockMask, QueryTriggerInteraction.Ignore)) continue;
                if (seen.Add("r" + c.Name)) cautions.Add(new[] { "ranged", c.Name, I(c.Distance) + " m away, in sight" });
            }

            var melee = false;
            foreach (var c in ctx.Creatures)
            {
                if (c.Melee <= 0f) continue;
                melee = true;
                var a = ctx.Agents.Find(x => x.Type == c.Agent);
                if (a == null || !a.HasGround || !InReach(a.Ground, feet, c.Melee) || !seen.Add("m" + c.Name)) continue;
                cautions.Add(new[] { "melee_reach", c.Name, Reach(a.Ground, feet, c.Melee) });
            }
            if (melee) return;
            // No melee creature near: the default reach over the Humanoid navmesh.
            var h = ctx.Agents.Find(x => x.Type == Pathfinding.AgentType.Humanoid);
            if (h != null && h.HasGround && InReach(h.Ground, feet, DefaultMeleeReach))
                cautions.Add(new[] { "melee_reach", "ground mobs", Reach(h.Ground, feet, DefaultMeleeReach) });
        }

        private static bool InReach(Vector3 ground, Vector3 feet, float reach)
        {
            return Utils.DistanceXZ(ground, feet) <= reach && feet.y - ground.y < reach;
        }

        private static string Reach(Vector3 ground, Vector3 feet, float reach)
        {
            return (feet.y - ground.y).ToString("0.0", CultureInfo.InvariantCulture) + " m above ground, reach " +
                   reach.ToString("0.0", CultureInfo.InvariantCulture) + " m";
        }

        private static int _viewBlockMask;

        // BaseAI.m_viewBlockMask: what blocks a creature's sight.
        private static int ViewBlockMask
        {
            get
            {
                if (_viewBlockMask == 0)
                    _viewBlockMask = LayerMask.GetMask("Default", "static_solid", "Default_small", "piece", "terrain",
                        "viewblock", "vehicle");
                return _viewBlockMask;
            }
        }

        // Non-tamed hostile creatures (MonsterAI, enemy of the player, with an attack) within radius.
        private static List<Creature> Scan(Player player, float radius)
        {
            var list = new List<Creature>();
            var pos = player.transform.position;
            foreach (var ai in BaseAI.BaseAIInstances)
            {
                if (ai == null || !(ai is MonsterAI)) continue;
                var ch = ai.GetComponent<Character>();
                if (ch == null || ch.IsDead() || ch.IsTamed() || !BaseAI.IsEnemy(ch, player)) continue;
                var d = Vector3.Distance(ch.transform.position, pos);
                if (d > radius || !(ch is Humanoid hum) || hum.GetInventory() == null) continue;
                var c = new Creature
                {
                    Character = ch, Agent = ai.m_pathAgentType, Distance = d, Flying = ch.m_flying,
                    Name = Localization.instance != null ? Localization.instance.Localize(ch.m_name) : ch.m_name
                };
                var attacks = false;
                foreach (var item in hum.GetInventory().GetAllItems())
                {
                    if (!item.IsWeapon() || item.m_shared.m_aiTargetType != ItemDrop.ItemData.AiTarget.Enemy) continue;
                    attacks = true;
                    var type = item.m_shared.m_attack != null ? item.m_shared.m_attack.m_attackType : Attack.AttackType.None;
                    if (type == Attack.AttackType.Projectile || type == Attack.AttackType.TriggerProjectile) c.Ranged = true;
                    else c.Melee = Mathf.Max(c.Melee, item.m_shared.m_aiAttackRange);
                }
                if (attacks) list.Add(c);
            }
            return list;
        }

        private static bool InternalsFound()
        {
            return GetAgentIdMethod != null && GetSettingsMethod != null && PokeTileMethod != null &&
                   TilesField != null && TileInstanceField != null && AreaMaskField != null && CanWalkField != null &&
                   CanSwimField != null && SwimDepthField != null;
        }

        // ---------------------------------------------------------------- result

        private static void Finish(Run run, string json)
        {
            if (_run == run) _run = null;
            run.Json = json;
            var ctx = json.StartsWith("{\"ok\":true") ? run.Ctx : null;
            if (ctx != null)
            {
                var show = true;
                // Any result but unknown uses the spot up, manual or auto. Auto: unknown is not shown (it
                // retries after standing still again); a spot barely above reachable ground stays quiet.
                if (ctx.Verdict != "unknown")
                {
                    _armed = false;
                    _usedSpot = ctx.Feet;
                }
                if (!run.Manual)
                {
                    if (ctx.Verdict == "unknown")
                    {
                        show = false;
                        _stillSince = Time.time;
                    }
                    else if (ctx.Verdict != "reachable" && ctx.Height.HasValue && ctx.Height.Value < AutoMinHeight)
                        show = false;
                }
                if (show)
                {
                    _lastJson = json;
                    _lastCtx = ctx;
                    _hudLine = () => HudLine(ctx.Verdict, ctx.HudMessage());
                    _hudUntil = Time.unscaledTime + ShowSeconds;
                    if (ctx.Verdict == "reachable") ShowRoute(ctx, _route);
                    else if (_route) HideRoute();
                    if (_cut) UpdateCut(ctx);
                }
            }
            run.Done?.Set();
        }

        private static string ResultJson(CheckContext ctx, string verdict, string reason, List<string[]> cautions)
        {
            var sb = new StringBuilder();
            var message = ctx.Message = Message(ctx, verdict, reason, cautions);
            ctx.HudMessage = () => Message(ctx, verdict, reason, cautions, true);
            sb.Append("{\"ok\":true,\"verdict\":").Append(Json.Str(verdict))
                .Append(",\"reason\":").Append(Json.Str(reason))
                .Append(",\"message\":").Append(Json.Str(message))
                .Append(",\"reachers\":[");
            var first = true;
            foreach (var a in ctx.Agents)
            {
                if (!a.Reachable) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"agent\":").Append(Json.Str(a.Type.ToString()))
                    .Append(",\"names\":").Append(Json.Array(NamesOf(ctx, a.Type))).Append('}');
            }
            sb.Append("],\"cautions\":[");
            for (var i = 0; i < cautions.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"kind\":").Append(Json.Str(cautions[i][0]))
                    .Append(",\"name\":").Append(Json.Str(cautions[i][1]))
                    .Append(",\"detail\":").Append(Json.Str(cautions[i][2])).Append('}');
            }
            sb.Append("],\"agents\":[");
            for (var i = 0; i < ctx.Agents.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"agent\":").Append(Json.Str(ctx.Agents[i].Type.ToString()))
                    .Append(",\"status\":").Append(Json.Str(ctx.Agents[i].Status)).Append('}');
            }
            sb.Append("],\"height\":").Append(ctx.Height.HasValue ? N(ctx.Height.Value) : "null")
                .Append(",\"at\":{\"x\":").Append(N(ctx.Feet.x)).Append(",\"y\":").Append(N(ctx.Feet.y))
                .Append(",\"z\":").Append(N(ctx.Feet.z)).Append('}')
                .Append(",\"time\":").Append(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture))
                .Append('}');
            return sb.ToString();
        }

        private static List<string> NamesOf(CheckContext ctx, Pathfinding.AgentType type)
        {
            var names = new List<string>();
            foreach (var c in ctx.Creatures)
                if (c.Agent == type && !names.Contains(c.Name)) names.Add(c.Name);
            return names;
        }

        // The HUD text without colour: SAFE, NO PATH - <reason>, REACHABLE - <names>, UNKNOWN - <reason>.
        private static string Message(CheckContext ctx, string verdict, string reason, List<string[]> cautions, bool hud = false)
        {
            Func<string, string, string> t = (en, es) => hud ? Lang.T(en, es) : en;
            switch (verdict)
            {
                case "safe":
                    return t("SAFE", "SEGURO");
                case "reachable":
                {
                    var names = new List<string>();
                    foreach (var a in ctx.Agents)
                    {
                        if (!a.Reachable) continue;
                        var of = NamesOf(ctx, a.Type);
                        if (of.Count == 0 && !names.Contains(a.Type.ToString())) names.Add(a.Type.ToString());
                        foreach (var n in of)
                            if (!names.Contains(n)) names.Add(n);
                    }
                    return t("REACHABLE - ", "ALCANZABLE - ") + Join(names);
                }
                case "caution":
                {
                    var shoot = new List<string>();
                    var hit = new List<string>();
                    foreach (var c in cautions) (c[0] == "ranged" ? shoot : hit).Add(c[1]);
                    var parts = new List<string>();
                    if (shoot.Count > 0) parts.Add(Join(shoot) + t(" can shoot", shoot.Count > 1 ? " pueden disparar" : " puede disparar"));
                    if (hit.Count == 1 && hit[0] == "ground mobs") parts.Add(t("in reach from below", "al alcance desde abajo"));
                    else if (hit.Count > 0)
                        parts.Add(Join(hit.ConvertAll(h => h == "ground mobs" ? t(h, "mobs terrestres") : h)) +
                                  t(" can hit", hit.Count > 1 ? " pueden golpear" : " puede golpear"));
                    return t("NO PATH - ", "SIN CAMINO - ") + string.Join(", ", parts.ToArray());
                }
                default:
                    return t("UNKNOWN - ", "DESCONOCIDO - ") + (hud ? Lang.Reason(reason) : reason == "in_dungeon" ? "in a dungeon" : reason.Replace('_', ' '));
            }
        }

        private static string Join(List<string> names)
        {
            const int max = 3;
            if (names.Count <= max) return string.Join(", ", names.ToArray());
            return string.Join(", ", names.GetRange(0, max).ToArray()) + " +" + (names.Count - max);
        }

        // ---------------------------------------------------------------- auto

        private static void AutoTick(Player player)
        {
            var pos = player.transform.position;
            var now = Time.time; // game time: standing still while paused does not count
            if (!_armed)
            {
                if (Vector3.Distance(pos, _usedSpot) <= AutoRearmDistance) return;
                _armed = true;
            }
            if (Vector3.Distance(pos, _stillAnchor) > StillTolerance)
            {
                _stillAnchor = pos;
                _stillSince = now;
                return;
            }
            if (now - _stillSince < AutoStillSeconds || now < _nextGate) return;
            _nextGate = now + AutoGateInterval;
            if (player.IsDead() || !player.IsOnGround() || player.IsAttached() || player.IsSwimming() ||
                player.InInterior() || pos.y > DungeonY || ZoneSystem.instance == null) return;
            // Up high: the terrain under the feet (rocks and pieces excluded) is at least AutoMinHeight below.
            // The check then measures the nearest reachable ground and stays quiet if it is closer.
            if (!ZoneSystem.instance.GetGroundHeight(pos, out var terrain) || pos.y - terrain < AutoMinHeight) return;
            if (player.CanSwitchPVP() && Scan(player, AutoThreatRadius).Count == 0) return;
            Start(player, false);
        }

        // ---------------------------------------------------------------- HUD

        private const float FontScale = 0.6f;          // of the centre message's font size
        private const float BelowCrosshair = 90f;      // canvas units under the screen centre
        private static readonly Vector2 HudSize = new Vector2(1600f, 60f);

        private static string HudLine(string verdict, string message)
        {
            var color = verdict == "safe" ? SafeColor : verdict == "caution" ? CautionColor :
                verdict == "reachable" ? ReachableColor : UnknownColor;
            return "<color=#" + ColorUtility.ToHtmlStringRGB(color) + ">" + message + "</color>";
        }

        // Same text clone as AgentHud (MessageHud's centre text: the game's font and outline), centred
        // under the crosshair; never goes through MessageHud, so nothing lands in the message log.
        private static void UpdateHud(Player player)
        {
            var show = _hudLine != null && Time.unscaledTime < _hudUntil && player != null &&
                       Hud.instance != null && Hud.instance.IsVisible();
            if (!show)
            {
                if (_text != null && _text.gameObject.activeSelf) _text.gameObject.SetActive(false);
                return;
            }
            if (_text == null && !CreateHud()) return;
            if (!_text.gameObject.activeSelf) _text.gameObject.SetActive(true);
            var line = _hudLine();
            if (_text.text != line) _text.text = line;
        }

        private static bool CreateHud()
        {
            _text = CloneCenterText("valheimmcp_safe_spot", -BelowCrosshair);
            return _text != null;
        }

        /// <summary>A rich-text clone of MessageHud's centre text, centred at y canvas units from the screen centre.</summary>
        internal static TMP_Text CloneCenterText(string name, float y)
        {
            var src = MessageHud.instance != null ? MessageHud.instance.m_messageCenterText : null;
            if (src == null || src.canvas == null) return null;
            var text = UnityEngine.Object.Instantiate(src, src.canvas.rootCanvas.transform);
            text.name = name;
            var rt = text.rectTransform;
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = HudSize;
            rt.anchoredPosition = new Vector2(0f, y);
            text.enableAutoSizing = false;
            text.fontSize = src.fontSize * FontScale;
            text.alignment = TextAlignmentOptions.Center;
            text.overflowMode = TextOverflowModes.Overflow;
            text.richText = true;
            text.canvasRenderer.SetAlpha(1f);
            text.CrossFadeAlpha(1f, 0f, true);
            return text;
        }

        // ---------------------------------------------------------------- route line

        private const float RouteLift = 0.35f;   // m above the navmesh corners
        private const float RouteMarkHeight = 2.5f;

        // The path of the first reachable agent, from its ring point to the player, plus a post where it
        // starts. Held while the route toggle is on, else for ShowSeconds.
        private static void ShowRoute(CheckContext ctx, bool hold)
        {
            var a = ctx.Agents.Find(x => x.Reachable && x.Route.Count >= 2);
            if (a == null)
            {
                HideRoute();
                return;
            }
            var pts = new List<Vector3>();
            foreach (var p in a.Route) pts.Add(p + Vector3.up * RouteLift);
            if (_routeLine == null) _routeLine = new WorldLine("valheimmcp_safe_route", ReachableColor, 0.12f);
            if (_routeMark == null) _routeMark = new WorldLine("valheimmcp_safe_route_start", ReachableColor, 0.2f);
            _routeLine.Show(pts);
            _routeMark.Show(new List<Vector3> { a.Route[0], a.Route[0] + Vector3.up * RouteMarkHeight });
            _routeUntil = hold ? float.PositiveInfinity : Time.unscaledTime + ShowSeconds;
        }

        private static void HideRoute()
        {
            _routeLine?.Hide();
            _routeMark?.Hide();
            _routeLine = null;
            _routeMark = null;
        }

        /// <summary>
        ///     A world-space polyline readable by day and night: an unlit core over a darker, wider
        ///     outline (Sprites/Default, as the BallisticLock and CoverRays mods do). Lives in the
        ///     game scene, so leaving the world removes it. Main thread only.
        /// </summary>
        internal sealed class WorldLine
        {
            private static Material _backMaterial;
            private static Material _frontMaterial;
            private readonly string _name;
            private readonly Color _color;
            private readonly float _width;
            private LineRenderer _back;
            private LineRenderer _front;

            public WorldLine(string name, Color color, float width)
            {
                _name = name;
                _color = color;
                _width = width;
            }

            public void Show(IList<Vector3> points)
            {
                if (points == null || points.Count < 2 || !Ensure())
                {
                    Hide();
                    return;
                }
                foreach (var line in new[] { _back, _front })
                {
                    line.positionCount = points.Count;
                    for (var i = 0; i < points.Count; i++) line.SetPosition(i, points[i]);
                    line.enabled = true;
                }
            }

            public void Hide()
            {
                if (_back != null) UnityEngine.Object.Destroy(_back.gameObject);
                if (_front != null) UnityEngine.Object.Destroy(_front.gameObject);
                _back = _front = null;
            }

            private bool Ensure()
            {
                if (_back != null && _front != null) return true;
                Hide();
                if (_frontMaterial == null)
                {
                    var shader = Shader.Find("Sprites/Default") ?? Shader.Find("UI/Default");
                    if (shader == null) return false;
                    // The outline renders first, the core over it.
                    _backMaterial = new Material(shader) { renderQueue = 3999 };
                    _frontMaterial = new Material(shader) { renderQueue = 4000 };
                }
                _back = NewLine(_name + "_outline", _backMaterial, new Color(0f, 0f, 0f, 0.6f), _width * 2f);
                _front = NewLine(_name, _frontMaterial, _color, _width);
                return true;
            }

            private static LineRenderer NewLine(string name, Material material, Color color, float width)
            {
                var go = new GameObject(name);
                var line = go.AddComponent<LineRenderer>();
                line.sharedMaterial = material;
                line.useWorldSpace = true;
                line.startWidth = line.endWidth = width;
                line.startColor = line.endColor = color;
                line.numCapVertices = 2;
                line.numCornerVertices = 2;
                line.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                line.receiveShadows = false;
                return line;
            }
        }

        // ---------------------------------------------------------------- cut

        // CutPlan JSON, shown as safety_state.cutPlan; null while cut is off.
        private static string _cutPlanJson;

        /// <summary>
        ///     Main thread. Called when cut is switched on (ctx = the last shown check, or null when
        ///     none ran yet) and after every shown check while cut is on, unknown results included.
        ///     Starts the minimum cut for ctx (<see cref="SafeSpotCut" />); Tick advances it.
        /// </summary>
        private static void UpdateCut(CheckContext ctx)
        {
            SafeSpotCut.Begin(ctx);
            _cutPlanJson = SafeSpotCut.PlanJson;
        }

        /// <summary>Main thread. Called when cut is switched off: drop the plan and its overlay.</summary>
        private static void ClearCut()
        {
            SafeSpotCut.Clear();
            _cutPlanJson = null;
        }

        /// <summary>Poke every navmesh tile the agent needs (keeping them alive); true when all are built.</summary>
        internal static bool PokeTiles(Pathfinding nav, AgentCheck a)
        {
            var tiles = (IDictionary)TilesField.GetValue(nav);
            var ready = true;
            foreach (var key in a.Tiles)
            {
                PokeTileMethod.Invoke(nav, new object[] { key });
                var tile = tiles[key];
                if (tile == null || !((NavMeshDataInstance)TileInstanceField.GetValue(tile)).valid) ready = false;
            }
            return ready;
        }

        // ---------------------------------------------------------------- formatting

        private static string B(bool v)
        {
            return v ? "true" : "false";
        }

        private static string I(float v)
        {
            return v.ToString("0", CultureInfo.InvariantCulture);
        }

        private static string N(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return "null";
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }
}

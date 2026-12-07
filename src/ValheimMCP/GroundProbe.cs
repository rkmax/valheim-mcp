using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using HarmonyLib;
using UnityEngine;
using UnityEngine.AI;

namespace ValheimMCP
{
    /// <summary>
    ///     What the player's body meets along a straight line (<c>probe_way</c>) and where it can stand
    ///     (<c>probe_ground</c>), read live with physics queries shaped like the body.
    ///
    ///     Engine rules used (assembly_valheim):
    ///     - Body: the player's <c>CapsuleCollider</c> (<c>Character.m_collider</c>, sizes through
    ///       <c>Character.GetRadius</c> / <c>GetHeight</c>), swept at 0.9 of its radius as
    ///       <c>Actions.CanSweep</c> does so a body grazing a wall still passes.
    ///     - Slope: <c>Character.ApplySlide</c> makes a grounded character slide when the angle of its
    ///       ground contact normal (<c>m_lastGroundNormal</c>, the most upward contact
    ///       <c>Character.OnCollisionStay</c> takes from any collider it touches) exceeds <c>GetSlideAngle</c>, which is
    ///       <c>Character.m_minSlideDegreesPlayer</c> (38) for a player. The player prefab's
    ///       <c>m_groundTilt</c> is None, so the tilt normal does not apply.
    ///     - Water: <c>Floating.GetLiquidLevel(p, 1, LiquidType.Water)</c>, the surface of the water
    ///       volume containing p (waves included); <c>Character.CalculateLiquidDepth</c> takes depth as
    ///       surface minus feet, and <c>Character.InLiquidSwimDepth</c> swims past
    ///       <c>m_swimDepth - 0.4</c>. Tar: the same call with <c>LiquidType.Tar</c>; the character's
    ///       liquid level is the higher of water and tar (<c>Character.SetLiquidLevel</c>), so it wades
    ///       and swims in tar too, and <c>Character.UpdateWater</c> tars it.
    ///     - Layers: the engine takes ground contact from any collider the body touches
    ///       (<c>Character.OnCollisionStay</c>), creatures included. These probes rest the body only on
    ///       <c>Character.s_groundRayMask</c> (Default, static_solid, Default_small, piece, terrain,
    ///       blocker, vehicle) and leave creatures out of the ground and of the room check on purpose,
    ///       since creatures move; <c>probe_way</c> sweeps them as obstacles (character /
    ///       character_net / character_noenv: <c>Character.UpdateLayer</c>, <c>s_characterLayerMask</c>).
    ///       Each layer is kept only when the physics matrix lets the player's layer collide with it.
    ///     - Ground casts reach down to the loaded terrain (<c>ZoneSystem.GetGroundHeight</c>) and
    ///       GroundCastRange past it, so loaded ground is always found.
    ///     - Step: the navmesh's Humanoid <c>agentClimb</c> (<c>Pathfinding.SetupAgents</c>), read live,
    ///       is the rise a walk treats as a step; the engine has no step rule for the body itself.
    ///     MUST be called on the main thread.
    /// </summary>
    internal static class GroundProbe
    {
        public const int MaxWaySamples = 256;   // way samples per call
        public const float WayStep = 0.25f;      // metres between way samples, so at most 64 m
        public const int MaxGroundPoints = 200; // probe_ground points per call

        private const float SweepRadiusFactor = 0.9f;
        private const float GroundCastRange = 100f; // how far below the start (or past the terrain) a ground cast looks
        private const float RoomLift = 0.05f;      // gap between the resting body and the ground in the room check

        // `ahead`: from the blocker's contact, every AheadStep along the line for AheadLength (13 samples
        // at most), a body-wide sphere dropped from AheadHeight above the terrain and the contact.
        public const float AheadStep = 0.5f;
        public const float AheadLength = 6f;
        private const float AheadHeight = 100f;
        private const float MaxDropHeight = 100f; // a deeper drop reports height null

        private static readonly RaycastHit[] Hits = new RaycastHit[32];
        private static int _terrainMask;
        private static int TerrainMask => _terrainMask != 0 ? _terrainMask : _terrainMask = LayerMask.GetMask("terrain");
        private static int _groundMask;
        private static int _wayMask;
        private static float _climb = -1f;

        private static readonly System.Reflection.FieldInfo AgentSettingsField =
            AccessTools.Field(typeof(Pathfinding), "m_agentSettings");

        private struct Body
        {
            public Player Player;
            public float Radius;   // swept radius (collider radius * SweepRadiusFactor)
            public float Height;   // collider height
            public float Climb;    // navmesh agentClimb
            public float SlideDeg; // Character.m_minSlideDegreesPlayer
            public float SwimDepth;
        }

        // ---- probe_way ----

        /// <summary>
        ///     probe_way: args x, z. A body-sized sweep from the player's feet toward (x, z), following
        ///     the ground in WayStep samples (at most MaxWaySamples, so at most 64 m).
        /// </summary>
        public static string Way(Dictionary<string, object> args)
        {
            if (!TryNum(args, "x", out var tx) || !TryNum(args, "z", out var tz))
                return Json.Error("probe_way needs numeric 'x' and 'z'");
            var err = Setup(out var body);
            if (err != null) return Json.Error(err);

            var p = body.Player;
            var start = p.transform.position;
            var flat = new Vector3(tx - start.x, 0f, tz - start.z);
            var total = flat.magnitude;
            if (total > MaxWaySamples * WayStep)
                return Json.Error("point is " + Containers.N(total) + " m away; probe_way reaches at most " +
                                  Containers.N(MaxWaySamples * WayStep) + " m");

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"distance\":").Append(Containers.N(total));
            if (total < 0.01f)
                return sb.Append(",\"clear\":true,\"blocker\":null,\"ahead\":[],\"drops\":[],\"water\":null}").ToString();

            var dir = flat / total;
            var steps = Mathf.CeilToInt(total / WayStep);
            var maxRise = WayStep * Mathf.Tan(body.SlideDeg * Mathf.Deg2Rad);
            var feet = start;
            var travelled = 0f;

            Collider blocker = null;
            Vector3 blockerPoint = default;
            var blockerDistance = 0f;
            var reached = true;

            var drops = new StringBuilder();
            var dropCount = 0;
            var dropStart = -1f;
            var dropFrom = 0f;

            var waterStart = -1f;
            var waterDepth = 0f;
            var waterDone = false;

            // Open steep uphill run: where it began, its ground collider and contact point.
            var climbStart = -1f;
            var climbFrom = 0f;
            Collider climbCollider = null;
            var climbPoint = Vector3.zero;

            for (var k = 1; k <= steps; k++)
            {
                var len = Mathf.Min(WayStep, total - travelled);
                if (len <= 1e-4f) break;

                // 1. The body moved len along dir, its feet lifted by the step allowance.
                var low = feet + Vector3.up * (body.Climb + body.Radius);
                var high = feet + Vector3.up * Mathf.Max(body.Climb + body.Radius, body.Height - body.Radius / SweepRadiusFactor);
                if (NearestHit(Physics.CapsuleCastNonAlloc(low, high, body.Radius, dir, Hits, len, _wayMask,
                        QueryTriggerInteraction.Ignore), p, out var hit))
                {
                    blocker = hit.collider;
                    blockerPoint = hit.point;
                    blockerDistance = climbStart >= 0f ? climbStart : Vector3.Dot(hit.point - start, dir);
                    break;
                }

                // 2. The ground under the body at the new spot: a body-wide sphere dropped from where the
                // sweep left the lower sphere (its contact normal is what Character.OnCollisionStay reads).
                var origin = low + dir * len;
                var next = new Vector3(origin.x, 0f, origin.z);
                travelled += len;
                if (!Physics.SphereCast(origin, body.Radius, Vector3.down, out var g, CastRange(origin), _groundMask,
                        QueryTriggerInteraction.Ignore))
                {
                    if (dropStart >= 0f) AppendDrop(drops, ref dropCount, dropStart, dropFrom - feet.y, body.Climb);
                    dropStart = -1f;
                    drops.Append(dropCount++ > 0 ? "," : "").Append("{\"distance\":").Append(Containers.N(travelled))
                        .Append(",\"height\":null}");
                    reached = false;
                    break;
                }
                next.y = origin.y - g.distance - body.Radius;
                var rise = next.y - feet.y;
                var steep = Mathf.Acos(Mathf.Clamp01(g.normal.y)) * Mathf.Rad2Deg > body.SlideDeg;

                // 3. Uphill steeper than the slide angle (or a rise past what a walk climbs in one step):
                // the body slides back. A run that gains more than the step allowance is in the way.
                if (rise > 0f && (steep || rise > maxRise))
                {
                    if (climbStart < 0f)
                    {
                        climbStart = travelled - len;
                        climbFrom = feet.y;
                        climbCollider = g.collider;
                        climbPoint = g.point;
                    }
                }
                else if (climbStart >= 0f)
                {
                    if (feet.y - climbFrom > body.Climb)
                    {
                        blocker = climbCollider;
                        blockerPoint = climbPoint;
                        blockerDistance = climbStart;
                        break;
                    }
                    climbStart = -1f;
                }

                // 4. Downhill steeper than the slide angle, or a fall: a drop when it loses more than a step.
                if (rise < 0f && (steep || -rise > maxRise))
                {
                    if (dropStart < 0f)
                    {
                        dropStart = travelled - len;
                        dropFrom = feet.y;
                    }
                }
                else if (dropStart >= 0f)
                {
                    AppendDrop(drops, ref dropCount, dropStart, dropFrom - feet.y, body.Climb);
                    dropStart = -1f;
                }

                feet = next;

                // 5. Water over the ground here.
                if (!waterDone)
                {
                    var depth = WaterDepth(feet);
                    if (depth > 0f)
                    {
                        if (waterStart < 0f) waterStart = travelled;
                        waterDepth = Mathf.Max(waterDepth, depth);
                    }
                    else if (waterStart >= 0f) waterDone = true;
                }
            }

            // A steep climb still open at the end of the line.
            if (blocker == null && climbStart >= 0f && feet.y - climbFrom > body.Climb)
            {
                blocker = climbCollider;
                blockerPoint = climbPoint;
                blockerDistance = climbStart;
            }
            if (dropStart >= 0f) AppendDrop(drops, ref dropCount, dropStart, dropFrom - feet.y, body.Climb);

            sb.Append(",\"clear\":").Append(blocker == null && reached ? "true" : "false").Append(",\"blocker\":");
            if (blocker == null) sb.Append("null");
            else
            {
                // A creature's top is its collider's (the one hit, or its body capsule when higher); the
                // probe does not follow faces, so every other kind reads null and `ahead` shows the shape.
                var top = float.NaN;
                var who = blocker.GetComponentInParent<Character>();
                if (who != null)
                    top = Mathf.Max(blocker.bounds.max.y, who.GetCollider() != null ? who.GetCollider().bounds.max.y : float.MinValue);
                sb.Append("{\"kind\":").Append(Json.Str(Kind(blocker)))
                    .Append(",\"id\":").Append(Json.Str(Interaction.IdOf(blocker.gameObject)))
                    .Append(",\"name\":").Append(Json.Str(Name(blocker)))
                    .Append(",\"distance\":").Append(Containers.N(Mathf.Max(0f, blockerDistance)))
                    .Append(",\"top\":").Append(Containers.N(top))
                    .Append('}');
            }
            sb.Append(",\"ahead\":[");
            if (blocker != null) AppendAhead(sb, start, dir, Mathf.Max(0f, blockerDistance), blockerPoint.y, blocker.bounds.max.y, body.Radius);
            sb.Append(']');
            sb.Append(",\"drops\":[").Append(drops).Append("],\"water\":");
            if (waterStart < 0f) sb.Append("null");
            else
                sb.Append("{\"distance\":").Append(Containers.N(waterStart))
                    .Append(",\"depth\":").Append(Containers.N(waterDepth)).Append('}');
            return sb.Append('}').ToString();
        }

        private static void AppendDrop(StringBuilder drops, ref int count, float distance, float height, float climb)
        {
            if (height <= climb) return;
            drops.Append(count++ > 0 ? "," : "").Append("{\"distance\":").Append(Containers.N(distance))
                .Append(",\"height\":").Append(height > MaxDropHeight ? "null" : Containers.N(height)).Append('}');
        }

        // The surface seen from above along the line past the blocker: per sample {distance (from the
        // player, XZ), y (feet height of a body-wide sphere dropped on the ground layers, creatures left
        // out; a roof when there is one; null when nothing is hit)}. The sphere is body-wide, so a thin
        // wall reads its top up to one body radius on each side. Stops at the 64 m line cap.
        private static void AppendAhead(StringBuilder sb, Vector3 start, Vector3 dir, float from, float contactY, float blockerTop,
            float radius)
        {
            var zs = ZoneSystem.instance;
            var first = true;
            for (var i = 0; i * AheadStep <= AheadLength + 1e-4f; i++)
            {
                var d = from + i * AheadStep;
                if (d > MaxWaySamples * WayStep + 1e-4f) break;
                var at = start + dir * d;
                var floor = contactY;
                if (zs != null && zs.GetGroundHeight(at, out var terrainY)) floor = Mathf.Min(floor, terrainY);
                else terrainY = contactY;
                // Above the terrain and the contact, and above the blocker's bounds so a tall rock mesh is
                // seen from outside (a cast starting inside a mesh collider does not hit it).
                var origin = new Vector3(at.x, Mathf.Max(Mathf.Max(terrainY, contactY) + AheadHeight, blockerTop + 1f), at.z);
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"distance\":").Append(Containers.N(d)).Append(",\"y\":");
                if (Physics.SphereCast(origin, radius, Vector3.down, out var g, origin.y - floor + GroundCastRange, _groundMask,
                        QueryTriggerInteraction.Ignore))
                    sb.Append(Containers.N(origin.y - g.distance - radius));
                else sb.Append("null");
                sb.Append('}');
            }
        }

        // Nearest swept hit that is not the player's own collider nor an overlap at the start
        // (PhysX reports those at distance 0 with no direction).
        private static bool NearestHit(int n, Player p, out RaycastHit best)
        {
            best = default;
            var found = false;
            for (var i = 0; i < n; i++)
            {
                var h = Hits[i];
                if (h.collider == null || h.distance <= 0f) continue;
                if (h.collider.transform.IsChildOf(p.transform)) continue;
                if (found && h.distance >= best.distance) continue;
                best = h;
                found = true;
            }
            return found;
        }

        // How far down a ground cast from `origin` must look: to the loaded terrain under it and
        // GroundCastRange past it, or GroundCastRange when no terrain is loaded there.
        private static float CastRange(Vector3 origin)
        {
            var zs = ZoneSystem.instance;
            if (zs != null && zs.GetGroundHeight(origin, out var terrainY))
                return Mathf.Max(0f, origin.y - terrainY) + GroundCastRange;
            return GroundCastRange;
        }

        // ---- probe_ground ----

        /// <summary>
        ///     probe_ground: args points [[x, z] or [x, z, y], ...] (at most MaxGroundPoints). Per point the
        ///     body is rested on the highest surface no more than its own height above the reference level:
        ///     the point's y when given, else the player's feet, never below the loaded terrain.
        /// </summary>
        public static string Ground(Dictionary<string, object> args)
        {
            if (args == null || !(args.TryGetValue("points", out var po) && po is List<object> pts) || pts.Count == 0)
                return Json.Error("probe_ground needs 'points': [[x, z], ...]");
            if (pts.Count > MaxGroundPoints)
                return Json.Error("probe_ground takes at most " + MaxGroundPoints + " points, got " + pts.Count);
            for (var i = 0; i < pts.Count; i++)
                if (!(pts[i] is List<object> pair) || pair.Count < 2 || pair.Count > 3 || !(pair[0] is double) ||
                    !(pair[1] is double) || (pair.Count == 3 && !(pair[2] is double)))
                    return Json.Error("points[" + i + "] must be [x, z] or [x, z, y]");
            var err = Setup(out var body);
            if (err != null) return Json.Error(err);

            var feetY = body.Player.transform.position.y;
            var zs = ZoneSystem.instance;
            var terrainY = 0f;
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"points\":[");
            for (var i = 0; i < pts.Count; i++)
            {
                var pair = (List<object>)pts[i];
                var x = (float)(double)pair[0];
                var z = (float)(double)pair[1];
                if (i > 0) sb.Append(',');
                sb.Append("{\"x\":").Append(Containers.N(x)).Append(",\"z\":").Append(Containers.N(z));

                var baseY = pair.Count == 3 ? (float)(double)pair[2] : feetY;
                var loaded = zs != null && zs.GetGroundHeight(new Vector3(x, 0f, z), out terrainY);
                if (loaded) baseY = Mathf.Max(baseY, terrainY);
                var origin = new Vector3(x, baseY + body.Height, z);
                var range = loaded ? origin.y - terrainY + GroundCastRange : GroundCastRange;
                float y, slope;
                Vector3 centre;
                if (Physics.SphereCast(origin, body.Radius, Vector3.down, out var g, range, _groundMask,
                        QueryTriggerInteraction.Ignore))
                {
                    centre = origin - Vector3.up * g.distance;
                    y = centre.y - body.Radius;
                    slope = Mathf.Acos(Mathf.Clamp01(g.normal.y)) * Mathf.Rad2Deg;
                }
                else if (loaded && Physics.Raycast(new Vector3(x, terrainY + 1f, z), Vector3.down, out var t, 2f,
                             TerrainMask, QueryTriggerInteraction.Ignore))
                {
                    // The body did not settle (a sphere wedged in a gap is still a miss): the terrain itself.
                    y = t.point.y;
                    centre = new Vector3(x, y + body.Radius, z);
                    slope = Mathf.Acos(Mathf.Clamp01(t.normal.y)) * Mathf.Rad2Deg;
                }
                else
                {
                    sb.Append(",\"y\":null,\"slopeDeg\":null,\"standable\":false,\"reason\":\"no_ground\",\"waterDepth\":null}");
                    continue;
                }
                var feet = new Vector3(x, y, z);
                var depth = WaterDepth(feet);
                var water = Floating.GetLiquidLevel(feet, 1f, LiquidType.Water);
                var tar = Floating.GetLiquidLevel(feet, 1f, LiquidType.Tar);

                string reason = null;
                // Character.InTar: tar level above the water level, and above the feet (InLiquid).
                if (tar > water && tar > y) reason = "tar";
                else if (depth > Mathf.Max(0f, body.SwimDepth - 0.4f)) reason = "water";
                else if (slope > body.SlideDeg) reason = "too_steep";
                else if (Physics.CheckCapsule(centre + Vector3.up * RoomLift,
                             centre + Vector3.up * (RoomLift + Mathf.Max(0f, body.Height - 2f * body.Radius / SweepRadiusFactor)),
                             body.Radius, _groundMask, QueryTriggerInteraction.Ignore))
                    reason = "blocked";

                sb.Append(",\"y\":").Append(Containers.N(y))
                    .Append(",\"slopeDeg\":").Append(Containers.N(slope))
                    .Append(",\"standable\":").Append(reason == null ? "true" : "false")
                    .Append(",\"reason\":").Append(Json.Str(reason))
                    .Append(",\"waterDepth\":").Append(Containers.N(depth)).Append('}');
            }
            return sb.Append("]}").ToString();
        }

        // ---- shared ----

        private static string Setup(out Body body)
        {
            body = default;
            var p = Player.m_localPlayer;
            if (p == null) return "not_in_game";
            var col = p.GetCollider();
            if (col == null) return "player has no collider";
            if (_groundMask == 0)
            {
                var self = LayerMask.NameToLayer("character");
                _groundMask = Colliding(self, "Default", "static_solid", "Default_small", "piece", "terrain", "blocker", "vehicle");
                _wayMask = _groundMask | Colliding(self, "character", "character_net", "character_noenv");
            }
            if (_climb < 0f)
            {
                var climb = HumanoidClimb();
                if (float.IsNaN(climb)) return "cannot read the navmesh's Humanoid agentClimb (Pathfinding changed?)";
                _climb = climb;
            }
            body = new Body
            {
                Player = p,
                Radius = p.GetRadius() * SweepRadiusFactor,
                Height = p.GetHeight(),
                Climb = _climb,
                SlideDeg = Character.m_minSlideDegreesPlayer,
                SwimDepth = p.m_swimDepth
            };
            return null;
        }

        // The named layers the physics matrix lets `self` collide with.
        private static int Colliding(int self, params string[] names)
        {
            var mask = 0;
            foreach (var n in names)
            {
                var layer = LayerMask.NameToLayer(n);
                if (layer < 0) continue;
                if (self >= 0 && Physics.GetIgnoreLayerCollision(self, layer)) continue;
                mask |= 1 << layer;
            }
            return mask;
        }

        // Pathfinding.m_agentSettings[Humanoid].m_build.agentClimb (set in Pathfinding.SetupAgents).
        private static float HumanoidClimb()
        {
            var nav = Pathfinding.instance;
            if (nav == null || AgentSettingsField == null) return float.NaN;
            if (!(AgentSettingsField.GetValue(nav) is IList list)) return float.NaN;
            var i = (int)Pathfinding.AgentType.Humanoid;
            if (i >= list.Count || list[i] == null) return float.NaN;
            var build = AccessTools.Field(list[i].GetType(), "m_build");
            if (build == null || !(build.GetValue(list[i]) is NavMeshBuildSettings s)) return float.NaN;
            return s.agentClimb;
        }

        // Water over `feet` (Floating.GetLiquidLevel, water only; -10000 outside any water volume).
        private static float WaterDepth(Vector3 feet)
        {
            var level = Floating.GetLiquidLevel(feet, 1f, LiquidType.Water);
            return level <= -10000f ? 0f : Mathf.Max(0f, level - feet.y);
        }

        // What the collider is, by the component on it: Character, Piece, TreeBase / TreeLog /
        // Destructible of DestructibleType.Tree (stumps), MineRock / MineRock5 / a Destructible only a
        // pickaxe damages (chop Immune or Ignore: rock4_coast, rock1_mountain, cliffs), Heightmap.
        private static string Kind(Collider col)
        {
            if (col.GetComponentInParent<Character>() != null) return "creature";
            if (col.GetComponentInParent<Piece>() != null) return "piece";
            if (col.GetComponentInParent<TreeBase>() != null || col.GetComponentInParent<TreeLog>() != null) return "tree";
            if (col.GetComponentInParent<MineRock5>() != null || col.GetComponentInParent<MineRock>() != null) return "rock";
            var d = col.GetComponentInParent<Destructible>();
            if (d != null)
            {
                if (d.m_destructibleType == DestructibleType.Tree) return "tree";
                var chop = d.m_damages.m_chop;
                var pick = d.m_damages.m_pickaxe;
                if ((chop == HitData.DamageModifier.Immune || chop == HitData.DamageModifier.Ignore) &&
                    pick != HitData.DamageModifier.Immune && pick != HitData.DamageModifier.Ignore)
                    return "rock";
            }
            if (col.GetComponent<Heightmap>() != null || col.GetComponentInParent<Heightmap>() != null) return "terrain";
            return "other";
        }

        private static string Name(Collider col)
        {
            if (col.GetComponent<Heightmap>() != null || col.GetComponentInParent<Heightmap>() != null) return "terrain";
            return Interaction.PrefabOf(col.gameObject);
        }

        private static bool TryNum(Dictionary<string, object> args, string key, out float v)
        {
            v = 0f;
            if (args == null || !args.TryGetValue(key, out var o) || !(o is double d) || double.IsNaN(d) || double.IsInfinity(d))
                return false;
            v = (float)d;
            return true;
        }
    }
}

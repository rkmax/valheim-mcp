using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     Why a piece says it is exposed (or has no roof) and where to close it, replayed live with the
    ///     game's own physics. <c>Cover.GetCoverForPoint</c> (assembly_utils) casts 17 rays from the
    ///     piece's check point: straight up, the 8 horizontal directions and the 8 up-diagonals, each
    ///     starting at point + v * minDistance and running 30 - minDistance m along v, where v is the
    ///     unnormalized ray (<c>CreateCoverRays</c> normalizes copies), on the layers Default,
    ///     static_solid, Default_small, piece, terrain and vehicle. Cover is hits / 17.
    ///     <c>Cover.IsUnderRoof</c> is a 0.1 m sphere cast 100 m up on the same layers; any hit not tagged
    ///     "leaky" is a roof. The thresholds and check points per component are the game's
    ///     (assembly_valheim): Fermenter and CraftingStation need a roof and cover &gt;= 0.7 at
    ///     m_roofCheckPoint; Bed needs a roof and cover &gt;= 0.8 at its spawn point; Fireplace burns low
    ///     when the wind intensity is &gt;= 0.8 and cover &lt; 0.7, or when the environment is wet and it has
    ///     no roof, at position + up * m_coverCheckOffset; Smelter (kiln, furnace...) with m_requiresRoof
    ///     needs only the roof; Beehive needs cover below m_maxCover at m_coverPoint; Windmill has no threshold:
    ///     it grinds at (1 - cover) x wind, cover taken at m_propeller. MUST be called on the
    ///     main thread.
    /// </summary>
    internal static class CoverCheck
    {
        public const float DefaultRadius = 4f;
        public const float MaxRadius = 30f;
        public const float DefaultWallDistance = 2f;

        private const float RayDistance = 30f;
        private const float MinDistance = 0.5f;

        // Cover.CreateCoverRays, in the game's order, with a compass label (+z north, +x east).
        private static readonly Vector3[] Rays =
        {
            new Vector3(0f, 1f, 0f), new Vector3(1f, 0f, 0f), new Vector3(-1f, 0f, 0f),
            new Vector3(0f, 0f, 1f), new Vector3(0f, 0f, -1f), new Vector3(-1f, 0f, -1f),
            new Vector3(1f, 0f, -1f), new Vector3(-1f, 0f, 1f), new Vector3(1f, 0f, 1f),
            new Vector3(-1f, 1f, 0f), new Vector3(1f, 1f, 0f), new Vector3(0f, 1f, 1f),
            new Vector3(0f, 1f, -1f), new Vector3(-1f, 1f, -1f), new Vector3(1f, 1f, -1f),
            new Vector3(-1f, 1f, 1f), new Vector3(1f, 1f, 1f)
        };

        private static readonly FieldInfo SmelterBlockedSmoke =
            typeof(Smelter).GetField("m_blockedSmoke", BindingFlags.Instance | BindingFlags.NonPublic);

        private static int _mask;
        private static readonly RaycastHit[] SphereHits = new RaycastHit[128];

        private sealed class Rule
        {
            public string Kind;
            public Vector3 Point;
            public bool NeedsRoof;     // a missing roof fails the check
            public float MinCover = -1; // cover must be >= this; -1 = cover not checked
            public float MaxCover = -1; // cover must be < this (beehive); -1 = not checked
            public string Note;
            public Windmill Mill;       // windmill: report its power factor instead of a threshold
        }

        // Pieces near (x, z), or the hovered piece / the player's position when x/z are NaN.
        public static string Check(float x, float z, float radius, string filter, float wallDistance)
        {
            var p = Player.m_localPlayer;
            if (p == null) return Json.Error("not_in_game");
            if (_mask == 0)
                _mask = LayerMask.GetMask("Default", "static_solid", "Default_small", "piece", "terrain", "vehicle");

            var pieces = new List<Piece>();
            var hovered = p.GetHoverObject()?.GetComponentInParent<Piece>();
            var useHover = float.IsNaN(x) && filter == null && hovered != null && RulesFor(hovered).Count > 0;
            var centre = !float.IsNaN(x) && !float.IsNaN(z)
                ? new Vector3(x, p.transform.position.y, z)
                : p.transform.position;

            if (useHover)
                pieces.Add(hovered);
            else
            {
                var found = new List<Piece>();
                Piece.GetAllPiecesInRadius(centre, radius, found);
                foreach (var piece in found)
                {
                    if (piece == null || RulesFor(piece).Count == 0) continue;
                    if (filter != null && !Matches(piece, filter)) continue;
                    pieces.Add(piece);
                }
                pieces.Sort((a, b) => Dist(a, centre).CompareTo(Dist(b, centre)));
            }
            if (pieces.Count == 0)
                return Json.Error("no fermenter, crafting station, bed, fire, smelter, windmill or beehive within " +
                                  N(radius) + " m" + (filter != null ? " matching '" + filter + "'" : ""));

            var env = EnvMan.instance;
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"weather\":{\"wet\":").Append(B(EnvMan.IsWet()))
                .Append(",\"windIntensity\":").Append(N(env != null ? env.GetWindIntensity() : 0f))
                .Append("},\"pieces\":[");
            for (var i = 0; i < pieces.Count; i++)
            {
                if (i > 0) sb.Append(',');
                AppendPiece(sb, pieces[i], wallDistance);
            }
            return sb.Append("]}").ToString();
        }

        private static void AppendPiece(StringBuilder sb, Piece piece, float wallDistance)
        {
            var pos = piece.transform.position;
            sb.Append("{\"prefab\":").Append(Json.Str(Utils.GetPrefabName(piece.gameObject)))
                .Append(",\"name\":").Append(Json.Str(Localization.instance.Localize(piece.m_name)))
                .Append(",\"x\":").Append(N(pos.x)).Append(",\"y\":").Append(N(pos.y)).Append(",\"z\":").Append(N(pos.z))
                .Append(",\"checks\":[");
            var rules = RulesFor(piece);
            for (var i = 0; i < rules.Count; i++)
            {
                if (i > 0) sb.Append(',');
                AppendRule(sb, rules[i], wallDistance);
            }
            sb.Append("]}");
        }

        private static void AppendRule(StringBuilder sb, Rule r, float wallDistance)
        {
            var hits = new bool[Rays.Length];
            var count = 0;
            var rays = new StringBuilder();
            for (var i = 0; i < Rays.Length; i++)
            {
                var v = Rays[i];
                var hit = Physics.Raycast(r.Point + v * MinDistance, v, out var info, RayDistance - MinDistance, _mask);
                hits[i] = hit;
                if (hit) count++;
                if (i > 0) rays.Append(',');
                rays.Append("{\"dir\":").Append(Json.Str(Label(v))).Append(",\"hit\":").Append(B(hit));
                if (hit)
                    rays.Append(",\"by\":").Append(Json.Str(What(info.collider)))
                        .Append(",\"distance\":").Append(N(info.distance + MinDistance * v.magnitude));
                rays.Append('}');
            }
            var cover = count / (float)Rays.Length;
            var roofBy = Roof(r.Point, out var leakyOnly);
            var underRoof = roofBy != null;

            var problems = new List<string>();
            if (r.NeedsRoof && !underRoof)
                problems.Add(leakyOnly ? "no roof: only leaky pieces above" : "no roof straight above");
            int need = 0;
            if (r.MinCover >= 0 && cover < r.MinCover)
            {
                need = Mathf.CeilToInt(r.MinCover * Rays.Length - 0.0001f) - count;
                problems.Add("exposed: " + count + "/17 rays blocked, needs " + (count + need) + " (" +
                             N(r.MinCover) + ")");
            }
            if (r.MaxCover >= 0 && cover >= r.MaxCover)
                problems.Add("too covered: " + count + "/17 rays blocked, must be under " + N(r.MaxCover * 17) +
                             " (" + N(r.MaxCover) + ")");

            sb.Append("{\"kind\":").Append(Json.Str(r.Kind))
                .Append(",\"point\":").Append(V(r.Point))
                .Append(",\"ok\":").Append(B(problems.Count == 0))
                .Append(",\"problems\":").Append(Json.Array(problems))
                .Append(",\"cover\":").Append(N(cover)).Append(",\"blocked\":").Append(count)
                .Append(",\"underRoof\":").Append(B(underRoof))
                .Append(",\"roofBy\":").Append(Json.Str(roofBy));
            if (r.MinCover >= 0) sb.Append(",\"minCover\":").Append(N(r.MinCover));
            if (r.MaxCover >= 0) sb.Append(",\"maxCover\":").Append(N(r.MaxCover));
            if (r.Mill != null)
                sb.Append(",\"power\":").Append(N(1f - cover))
                    .Append(",\"powerOutput\":").Append(N(r.Mill.GetPowerOutput()));
            if (r.Note != null) sb.Append(",\"note\":").Append(Json.Str(r.Note));
            sb.Append(",\"rays\":[").Append(rays).Append(']');
            if (need > 0) sb.Append(",\"closeAtLeast\":").Append(need).Append(",\"fix\":").Append(Fix(r.Point, hits, wallDistance));
            if (r.NeedsRoof && !underRoof)
                sb.Append(",\"roofAt\":").Append(V(r.Point + Vector3.up * 2f));
            sb.Append('}');
        }

        // For each side (N/E/S/W wall plane at wallDistance, and a roof plane at wallDistance above), the
        // open rays a solid piece there would block and the world points each one crosses that plane.
        // Sides are listed by how many open rays they would close, most first.
        private static string Fix(Vector3 p, bool[] hits, float d)
        {
            var sides = new[]
            {
                ("E", new Vector3(1, 0, 0)), ("W", new Vector3(-1, 0, 0)),
                ("N", new Vector3(0, 0, 1)), ("S", new Vector3(0, 0, -1)), ("roof", new Vector3(0, 1, 0))
            };
            var entries = new List<(int n, string json)>();
            foreach (var (side, normal) in sides)
            {
                var pts = new StringBuilder();
                var n = 0;
                for (var i = 0; i < Rays.Length; i++)
                {
                    if (hits[i]) continue;
                    var dir = Rays[i].normalized;
                    var along = Vector3.Dot(dir, normal);
                    if (along < 0.01f) continue;
                    // Only the side that the ray actually crosses first: skip it when another plane is nearer.
                    var t = d / along;
                    var nearest = true;
                    foreach (var (_, other) in sides)
                    {
                        var a2 = Vector3.Dot(dir, other);
                        if (other != normal && a2 > along + 0.001f) nearest = false;
                    }
                    if (!nearest) continue;
                    if (n > 0) pts.Append(',');
                    pts.Append("{\"ray\":").Append(Json.Str(Label(Rays[i]))).Append(",\"at\":").Append(V(p + dir * t)).Append('}');
                    n++;
                }
                if (n == 0) continue;
                entries.Add((n, "{\"side\":" + Json.Str(side) + ",\"closes\":" + n + ",\"points\":[" + pts + "]}"));
            }
            entries.Sort((a, b) => b.n.CompareTo(a.n));
            var sb = new StringBuilder("[");
            for (var i = 0; i < entries.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(entries[i].json);
            }
            return sb.Append(']').ToString();
        }

        // Cover.IsUnderRoof; returns what is the roof, or null (leakyOnly when only leaky colliders hit).
        private static string Roof(Vector3 p, out bool leakyOnly)
        {
            leakyOnly = false;
            var n = Physics.SphereCastNonAlloc(p, 0.1f, Vector3.up, SphereHits, 100f, _mask);
            string best = null;
            var bestDist = float.MaxValue;
            for (var i = 0; i < n; i++)
            {
                var h = SphereHits[i];
                if (h.collider.gameObject.CompareTag("leaky"))
                {
                    leakyOnly = true;
                    continue;
                }
                if (h.distance < bestDist)
                {
                    bestDist = h.distance;
                    best = What(h.collider) + " at +" + N(h.distance) + " m";
                }
            }
            if (best != null) leakyOnly = false;
            return best;
        }

        private static List<Rule> RulesFor(Piece piece)
        {
            var rules = new List<Rule>();
            var fer = piece.GetComponent<Fermenter>();
            if (fer != null)
                rules.Add(new Rule
                {
                    Kind = "fermenter", Point = (fer.m_roofCheckPoint ? fer.m_roofCheckPoint : fer.transform).position,
                    NeedsRoof = true, MinCover = 0.7f,
                    Note = "an exposed or roofless fermenter restarts its fermentation timer every 10 s"
                });
            var cs = piece.GetComponent<CraftingStation>();
            if (cs != null && cs.m_craftRequireRoof)
                rules.Add(new Rule
                {
                    Kind = "craftingStation", Point = (cs.m_roofCheckPoint ? cs.m_roofCheckPoint : cs.transform).position,
                    NeedsRoof = true, MinCover = 0.7f
                });
            var bed = piece.GetComponent<Bed>();
            if (bed != null)
                rules.Add(new Rule { Kind = "bed", Point = bed.GetSpawnPoint(), NeedsRoof = true, MinCover = 0.8f });
            var fp = piece.GetComponent<Fireplace>();
            if (fp != null && fp.m_enabledObjectLow != null && fp.m_enabledObjectHigh != null)
                rules.Add(new Rule
                {
                    Kind = "fire", Point = fp.transform.position + Vector3.up * fp.m_coverCheckOffset,
                    NeedsRoof = true, MinCover = 0.7f,
                    Note = "burns low in rain without a roof, or in wind >= 0.8 with cover < 0.7; same fuel use"
                });
            var sm = piece.GetComponent<Smelter>();
            if (sm != null && sm.m_requiresRoof)
            {
                var blocked = SmelterBlockedSmoke != null && (bool)SmelterBlockedSmoke.GetValue(sm);
                rules.Add(new Rule
                {
                    Kind = "smelter", Point = (sm.m_roofCheckPoint ? sm.m_roofCheckPoint : sm.transform).position,
                    NeedsRoof = true, Note = blocked ? "smoke is blocked: it also stops for that" : null
                });
            }
            var mill = piece.GetComponent<Windmill>();
            if (mill != null && mill.m_propeller != null)
                rules.Add(new Rule
                {
                    Kind = "windmill", Point = mill.m_propeller.position, Mill = mill,
                    Note = "grinds at (1 - cover) x LerpStep(m_minWindSpeed, 1, wind): each blocked ray costs 1/17 of its speed"
                });
            var hive = piece.GetComponent<Beehive>();
            if (hive != null && hive.m_maxCover > 0f)
                rules.Add(new Rule
                {
                    Kind = "beehive", Point = (hive.m_coverPoint ? hive.m_coverPoint : hive.transform).position,
                    MaxCover = hive.m_maxCover, Note = "bees need open space: remove what the hit rays show"
                });
            return rules;
        }

        private static bool Matches(Piece piece, string filter)
        {
            var f = filter.ToLowerInvariant();
            return Utils.GetPrefabName(piece.gameObject).ToLowerInvariant().Contains(f) ||
                   Localization.instance.Localize(piece.m_name).ToLowerInvariant().Contains(f);
        }

        private static string What(Collider c)
        {
            var piece = c.GetComponentInParent<Piece>();
            if (piece != null)
            {
                var pp = piece.transform.position;
                return Utils.GetPrefabName(piece.gameObject) + " (" + N(pp.x) + "," + N(pp.y) + "," + N(pp.z) + ")";
            }
            if (c.GetComponentInParent<Heightmap>() != null) return "terrain";
            var root = c.transform.root != null ? c.transform.root.gameObject : c.gameObject;
            return Utils.GetPrefabName(root);
        }

        private static string Label(Vector3 v)
        {
            var h = (v.z > 0 ? "N" : v.z < 0 ? "S" : "") + (v.x > 0 ? "E" : v.x < 0 ? "W" : "");
            if (v.y > 0) return h.Length == 0 ? "up" : h + "-up";
            return h;
        }

        private static float Dist(Piece p, Vector3 c)
        {
            var d = p.transform.position - c;
            d.y = 0f;
            return d.magnitude;
        }

        private static string V(Vector3 v)
        {
            return "{\"x\":" + N(v.x) + ",\"y\":" + N(v.y) + ",\"z\":" + N(v.z) + "}";
        }

        private static string B(bool b)
        {
            return b ? "true" : "false";
        }

        private static string N(float v)
        {
            return v.ToString("0.##", CultureInfo.InvariantCulture);
        }
    }
}

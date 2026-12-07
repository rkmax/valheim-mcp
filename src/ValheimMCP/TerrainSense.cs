using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     <c>get_terrain</c>: the live per-vertex terrain of a rectangle with what each vertex can still be
    ///     lowered or raised, read-only. The heights, the generated height and the hoe's spent smoothing come
    ///     from <see cref="TerrainLevel.MeasureGrid" />, the code <c>level_area</c> measures with. MUST be
    ///     called on the main thread (the caller wraps it like <c>CoverCheck.Check</c>).
    ///     <para>
    ///         Engine rules (assembly_valheim): TerrainComp.ApplyToHeightmap sets a vertex to
    ///         clamp(h0 + levelDelta + smoothDelta, base - 8, base + 8), so a vertex lowers 8 m below and
    ///         raises 8 m above its generated height at most (the 8 f literals, also the clamp of
    ///         m_levelDelta in TerrainComp.LevelTerrain / RaiseTerrain). TerrainComp.SmoothTerrain, what the
    ///         hoe's Level ground runs, adds to m_smoothDelta clamped to [-1, 1] (Heightmap.c_SmoothMaxDelta),
    ///         so the hoe's smoothing ends at level - 1 or level + 1, and the engine clamps the sum.
    ///     </para>
    /// </summary>
    internal static class TerrainSense
    {
        public const float MaxSide = 64f;
        public const float DefaultSize = 4f;

        public static string Read(Dictionary<string, object> args)
        {
            var err = ParseArea(args, out var req);
            if (err != null) return Json.Error(err);
            if (ZoneSystem.instance == null) return Json.Error("not_in_game");
            var g = TerrainLevel.BuildGrid(req);
            if (g == null) return Json.Error("the area's terrain is not loaded (go closer)");
            TerrainLevel.MeasureGrid(g);

            var nx = g.InnerI1 - g.InnerI0 + 1;
            var nz = g.InnerJ1 - g.InnerJ0 + 1;
            var height = new List<string>(nx * nz);
            var bas = new List<string>(nx * nz);
            var lower = new List<string>(nx * nz);
            var raise = new List<string>(nx * nz);
            var levelDown = new List<string>(nx * nz);
            var levelUp = new List<string>(nx * nz);
            float min = float.MaxValue, max = float.MinValue;
            for (var j = g.InnerJ0; j <= g.InnerJ1; j++)
            for (var i = g.InnerI0; i <= g.InnerI1; i++)
            {
                var k = g.K(i, j);
                var h = g.H[k];
                if (float.IsNaN(h))
                {
                    height.Add("null"); bas.Add("null"); lower.Add("null"); raise.Add("null"); levelDown.Add("null"); levelUp.Add("null");
                    continue;
                }
                min = Math.Min(min, h);
                max = Math.Max(max, h);
                height.Add(Num(h));
                // Base = h and Level = 0 where the vertex has no terrain op (MeasureGrid), which is what the engine holds there.
                var b = g.Base[k];
                var lv = g.Level[k];
                // TerrainComp.ApplyToHeightmap: height = clamp(base + level + smooth, base - 8, base + 8).
                var lo = Math.Max(0f, h - (b - LevelLoop.ClampDepth));
                var hi = Math.Max(0f, b + LevelLoop.ClampDepth - h);
                // The hoe's smooth delta ends at -1 / +1 (TerrainComp.SmoothTerrain Clamp(-1, 1)); the engine clamps the sum.
                var down = h - Mathf.Clamp(b + lv - LevelLoop.HoeReach, b - LevelLoop.ClampDepth, b + LevelLoop.ClampDepth);
                var up = Mathf.Clamp(b + lv + LevelLoop.HoeReach, b - LevelLoop.ClampDepth, b + LevelLoop.ClampDepth) - h;
                bas.Add(Num(b)); lower.Add(Num(lo)); raise.Add(Num(hi)); levelDown.Add(Num(Math.Max(0f, down))); levelUp.Add(Num(Math.Max(0f, up)));
            }

            var sb = new StringBuilder(height.Count * 40 + 256);
            sb.Append("{\"ok\":true,\"x0\":").Append(Num(g.X(g.InnerI0)))
                .Append(",\"z0\":").Append(Num(g.Z(g.InnerJ0)))
                .Append(",\"nx\":").Append(nx).Append(",\"nz\":").Append(nz).Append(",\"step\":1");
            Arr(sb, "height", height);
            Arr(sb, "base", bas);
            Arr(sb, "lowerLeft", lower);
            Arr(sb, "raiseLeft", raise);
            Arr(sb, "levelDownLeft", levelDown);
            Arr(sb, "levelUpLeft", levelUp);
            sb.Append(",\"limits\":{\"lower\":").Append(Num(LevelLoop.ClampDepth))
                .Append(",\"raise\":").Append(Num(LevelLoop.ClampDepth))
                .Append(",\"level\":").Append(Num(LevelLoop.HoeReach)).Append('}');
            sb.Append(",\"min\":").Append(min > max ? "null" : Num(min))
                .Append(",\"max\":").Append(min > max ? "null" : Num(max)).Append('}');
            return sb.ToString();
        }

        private static string ParseArea(Dictionary<string, object> args, out LevelAreaRequest req)
        {
            req = new LevelAreaRequest();
            var x1 = Num(args, "x1"); var z1 = Num(args, "z1"); var x2 = Num(args, "x2"); var z2 = Num(args, "z2");
            if (!double.IsNaN(x1) || !double.IsNaN(z1) || !double.IsNaN(x2) || !double.IsNaN(z2))
            {
                if (double.IsNaN(x1) || double.IsNaN(z1) || double.IsNaN(x2) || double.IsNaN(z2))
                    return "a rectangle needs all of 'x1', 'z1', 'x2', 'z2'";
                req.X1 = (float)Math.Min(x1, x2);
                req.X2 = (float)Math.Max(x1, x2);
                req.Z1 = (float)Math.Min(z1, z2);
                req.Z2 = (float)Math.Max(z1, z2);
            }
            else
            {
                var x = Num(args, "x"); var z = Num(args, "z");
                if (double.IsNaN(x) || double.IsNaN(z))
                    return "give the area as 'x', 'z' (+ 'size') or 'x1', 'z1', 'x2', 'z2'";
                var size = args.TryGetValue("size", out var so) && so is double sd ? sd : DefaultSize;
                if (!(size > 0)) return "'size' must be positive";
                req.X1 = (float)(x - size / 2);
                req.X2 = (float)(x + size / 2);
                req.Z1 = (float)(z - size / 2);
                req.Z2 = (float)(z + size / 2);
            }
            if (req.X2 - req.X1 > MaxSide || req.Z2 - req.Z1 > MaxSide)
                return "each side of the area is at most " + MaxSide.ToString("0", CultureInfo.InvariantCulture) + " m";
            return null;
        }

        private static double Num(Dictionary<string, object> args, string key)
        {
            return args != null && args.TryGetValue(key, out var v) && v is double d && !double.IsInfinity(d) ? d : double.NaN;
        }

        private static string Num(float v)
        {
            var r = (float)Math.Round(v, 2);
            if (r == 0f) r = 0f; // no "-0"
            return r.ToString("0.##", CultureInfo.InvariantCulture);
        }

        private static void Arr(StringBuilder sb, string name, List<string> items)
        {
            sb.Append(",\"").Append(name).Append("\":[").Append(string.Join(",", items)).Append(']');
        }
    }
}

using System;
using System.Collections.Generic;

namespace ValheimMCP
{
    /// <summary>Ground under one lattice cell, from a single ground query.</summary>
    internal struct SowGround
    {
        public bool Ok;          // the query hit terrain
        public float Y;          // ground height
        public float NormalY;    // ground normal's y (1 = flat)
        public bool Cultivated;
    }

    internal struct SowCell
    {
        public int Row, Col; // lattice indices offset by Half, so never negative
        public float X, Z;
        public SowGround Ground;
    }

    internal sealed class SowArea
    {
        public float Spacing;
        public int Half;              // Row/Col = lattice index + Half
        public bool AnchorCultivated; // field only
        public readonly List<SowCell> Cells = new List<SowCell>(); // in lattice order
    }

    /// <summary>
    ///     The lattice <c>plant_capacity</c> and the <c>plant</c> modes field / circle / square share
    ///     (no UnityEngine types, so tests can link it). Cell (r, c) sits at
    ///     center + dir * c * spacing + right * r * spacing, where dir is compass heading
    ///     <c>angle</c> (0 = +Z, 90 = +X) and right is 90 degrees clockwise of it.
    ///     The ground callback runs once per lattice cell the area considers.
    /// </summary>
    internal static class SowLattice
    {
        public const float SpacingPad = 0.01f;     // at exactly minSpacing float rounding fails too_close checks
        public const float FieldMaxRadius = 25f;   // field BFS bound from the anchor
        public const float MinNormalY = 0.8f;      // flatter than ~37 degrees
        public const float MaxStep = 0.3f;         // field: max ground step between 4-neighbours
        public const float MinSize = 1f, MaxSize = 60f;

        public static float Spacing(float minSpacing)
        {
            return minSpacing + SpacingPad;
        }

        public static void Point(float cx, float cz, float angle, float spacing, int r, int c, out float x, out float z)
        {
            var a = angle * Math.PI / 180.0;
            double dx = Math.Sin(a), dz = Math.Cos(a); // row heading
            double rx = dz, rz = -dx;                  // right of it
            x = (float)(cx + dx * c * spacing + rx * r * spacing);
            z = (float)(cz + dz * c * spacing + rz * r * spacing);
        }

        /// <summary>
        ///     Cells of a circle (diameter <paramref name="size" />) or square (side
        ///     <paramref name="size" />, edges along <paramref name="angle" />) whose ground was hit and
        ///     is flat enough.
        /// </summary>
        public static SowArea Shape(string shape, float cx, float cz, float angle, float spacing, float size,
            Func<float, float, SowGround> ground)
        {
            var half = size / 2f;
            var n = (int)Math.Floor(half / spacing + 1e-4);
            var area = new SowArea { Spacing = spacing, Half = n };
            for (var r = -n; r <= n; r++)
            for (var c = -n; c <= n; c++)
            {
                float or = r * spacing, oc = c * spacing;
                if (shape == "circle" ? or * or + oc * oc > half * half : Math.Abs(or) > half || Math.Abs(oc) > half)
                    continue;
                Point(cx, cz, angle, spacing, r, c, out var x, out var z);
                var g = ground(x, z);
                if (!g.Ok || g.NormalY < MinNormalY) continue;
                area.Cells.Add(new SowCell { Row = r + n, Col = c + n, X = x, Z = z, Ground = g });
            }
            Order(area.Cells);
            return area;
        }

        /// <summary>
        ///     Cells 4-connected to the anchor cell (0, 0) that are cultivated, flat enough, within
        ///     <paramref name="radius" /> of the anchor and less than <see cref="MaxStep" /> above or below
        ///     the neighbour they were reached from, never stepping where <paramref name="divided" /> finds
        ///     a construction between two neighbours (ground cultivated before a fence went up on it
        ///     stays cultivated under it).
        /// </summary>
        public static SowArea Field(float cx, float cz, float angle, float spacing, float radius,
            Func<float, float, SowGround> ground, Func<SowCell, SowCell, bool> divided = null)
        {
            var n = (int)Math.Floor(radius / spacing + 1e-4);
            var area = new SowArea { Spacing = spacing, Half = n };
            var seen = new Dictionary<long, SowGround>();
            var admitted = new HashSet<long>();

            SowGround At(int r, int c, out float x, out float z)
            {
                Point(cx, cz, angle, spacing, r, c, out x, out z);
                var k = Key(r, c);
                if (!seen.TryGetValue(k, out var g)) seen[k] = g = ground(x, z);
                return g;
            }

            bool Fits(SowGround g)
            {
                return g.Ok && g.Cultivated && g.NormalY >= MinNormalY;
            }

            var g0 = At(0, 0, out var x0, out var z0);
            area.AnchorCultivated = g0.Ok && g0.Cultivated;
            if (!Fits(g0)) return area;

            var queue = new Queue<SowCell>();
            var start = new SowCell { Row = 0, Col = 0, X = x0, Z = z0, Ground = g0 };
            admitted.Add(Key(0, 0));
            queue.Enqueue(start);
            var steps = new[] { 1, 0, -1, 0, 0, 1, 0, -1 };
            while (queue.Count > 0)
            {
                var cell = queue.Dequeue();
                area.Cells.Add(new SowCell
                    { Row = cell.Row + n, Col = cell.Col + n, X = cell.X, Z = cell.Z, Ground = cell.Ground });
                for (var i = 0; i < 8; i += 2)
                {
                    int r = cell.Row + steps[i], c = cell.Col + steps[i + 1];
                    if (Math.Abs(r) > n || Math.Abs(c) > n) continue;
                    float or = r * spacing, oc = c * spacing;
                    if (or * or + oc * oc > radius * radius) continue;
                    var k = Key(r, c);
                    if (admitted.Contains(k)) continue;
                    var g = At(r, c, out var x, out var z);
                    if (!Fits(g) || Math.Abs(g.Y - cell.Ground.Y) >= MaxStep) continue;
                    var next = new SowCell { Row = r, Col = c, X = x, Z = z, Ground = g };
                    if (divided != null && divided(cell, next)) continue;
                    admitted.Add(k);
                    queue.Enqueue(next);
                }
            }
            Order(area.Cells);
            return area;
        }

        /// <summary>Lattice order: rows ascending, every other row reversed so the walk goes back and forth.</summary>
        public static void Order(List<SowCell> cells)
        {
            cells.Sort((a, b) =>
            {
                if (a.Row != b.Row) return a.Row.CompareTo(b.Row);
                return a.Row % 2 == 0 ? a.Col.CompareTo(b.Col) : b.Col.CompareTo(a.Col);
            });
        }

        /// <summary>
        ///     The area's cells along a square spiral out of the anchor cell, so the first N of them are
        ///     a compact block around the anchor (a rectangle plus part of one side, clipped to the area)
        ///     instead of whole rows across it.
        /// </summary>
        public static List<SowCell> Compact(SowArea area)
        {
            var side = 2 * area.Half + 1;
            var index = new Dictionary<long, int>(side * side);
            int r = 0, c = 0, dr = 0, dc = -1;
            for (var i = 0; i < side * side; i++)
            {
                index[Key(r, c)] = i;
                if (r == c || (r < 0 && r == -c) || (r > 0 && r == 1 - c))
                {
                    var t = dr;
                    dr = -dc;
                    dc = t;
                }
                r += dr;
                c += dc;
            }
            var cells = new List<SowCell>(area.Cells);
            cells.Sort((a, b) => index[Key(a.Row - area.Half, a.Col - area.Half)]
                .CompareTo(index[Key(b.Row - area.Half, b.Col - area.Half)]));
            return cells;
        }

        private static long Key(int r, int c)
        {
            return ((long)r << 32) ^ (uint)c;
        }

        // ---- field default anchor and angle ----

        public const float ParcelSample = 0.5f;       // parcel shape: cultivated cells sampled on this grid
        public const int MinParcelCells = 16;         // smaller parcels have no edge to follow
        public const float ParcelSmooth = 1f;         // Gaussian sigma (m) over the parcel before its edge headings
        public const float MinEdgeCoherence = 0.3f;   // 4x edge headings' mean resultant length: rectangles of
                                                      // 8 x 6 m and up >= 0.42, discs and blobs <= 0.17
        public const float CropNeighbourMax = 3f;     // a crop farther than this from every other is no row
        public const int MinCrops = 3;
        public const float MinCropCoherence = 0.8f;   // mean resultant length of the 4x neighbour headings

        /// <summary>
        ///     Defaults for a <c>field</c> area. A given <paramref name="angle" /> leaves everything as is
        ///     (x/z default to the player). Otherwise the rows follow, in order: the existing crops on the
        ///     parcel (the headings to each crop's nearest neighbour), the parcel's edges (when they agree
        ///     on one heading mod 90, see <see cref="ParcelHeading" />), else the player yaw; of the four
        ///     equivalent headings (mod 90) the one closest to the yaw, in [0, 360).
        ///     When x/z were not given and the rows come from crops, the anchor moves to the crop lattice
        ///     point nearest the player that is cultivated, so the lattice continues the crops' grid.
        ///     Returns the source: given | crops | parcel | yaw.
        /// </summary>
        public static string FieldDefaults(ref float x, ref float z, ref float angle, float px, float pz, float yaw,
            IList<SowPoint> crops, Func<float, float, SowGround> ground, Func<SowCell, SowCell, bool> divided = null)
        {
            var anchorGiven = !float.IsNaN(x) && !float.IsNaN(z);
            if (!anchorGiven)
            {
                x = px;
                z = pz;
            }
            if (!float.IsNaN(angle)) return "given";

            var parcel = Field(x, z, 0f, ParcelSample, FieldMaxRadius, ground, divided);
            var onParcel = OnParcel(parcel, x, z, crops);
            string source;
            double heading;
            if (CropHeading(onParcel, out heading)) source = "crops";
            else if (ParcelHeading(parcel, out heading)) source = "parcel";
            else
            {
                angle = Normalize(yaw);
                return "yaw";
            }
            angle = ClosestTo(heading, yaw);
            if (source == "crops" && !anchorGiven) SnapToCrops(onParcel, angle, ground, ref x, ref z);
            return source;
        }

        // Of heading + k * 90, the one closest to yaw, in [0, 360).
        public static float ClosestTo(double heading, float yaw)
        {
            var b = heading % 90.0;
            if (b < 0) b += 90.0;
            double best = b, bestD = double.MaxValue;
            for (var k = 0; k < 4; k++)
            {
                var h = b + k * 90.0;
                var d = Math.Abs(((h - yaw) % 360.0 + 540.0) % 360.0 - 180.0);
                if (d < bestD - 1e-9)
                {
                    bestD = d;
                    best = h;
                }
            }
            return Normalize((float)best);
        }

        private static float Normalize(float a)
        {
            var n = a % 360f;
            return n < 0f ? n + 360f : n;
        }

        // Crops standing on (or next to) a cell of the parcel.
        private static List<SowPoint> OnParcel(SowArea parcel, float cx, float cz, IList<SowPoint> crops)
        {
            var list = new List<SowPoint>();
            if (crops == null || parcel.Cells.Count == 0) return list;
            var cells = new HashSet<long>();
            foreach (var c in parcel.Cells) cells.Add(Key(c.Row - parcel.Half, c.Col - parcel.Half));
            foreach (var p in crops)
            {
                // Field at angle 0: rows step along +X, columns along +Z.
                var r = (int)Math.Round((p.X - cx) / ParcelSample);
                var c = (int)Math.Round((p.Z - cz) / ParcelSample);
                var found = false;
                for (var dr = -1; dr <= 1 && !found; dr++)
                for (var dc = -1; dc <= 1 && !found; dc++)
                    found = cells.Contains(Key(r + dr, c + dc));
                if (found) list.Add(p);
            }
            return list;
        }

        // Compass heading (degrees, mod 90) of the crops' rows: the 4x circular mean of the heading to
        // each crop's nearest neighbour; false when too few crops or their neighbours disagree.
        private static bool CropHeading(List<SowPoint> crops, out double heading)
        {
            heading = 0;
            double sc = 0, ss = 0;
            var n = 0;
            for (var i = 0; i < crops.Count; i++)
            {
                if (!Nearest(crops, i, out var dx, out var dz)) continue;
                var a = 4.0 * Math.Atan2(dx, dz);
                sc += Math.Cos(a);
                ss += Math.Sin(a);
                n++;
            }
            if (n < MinCrops || Math.Sqrt(sc * sc + ss * ss) / n < MinCropCoherence) return false;
            heading = Math.Atan2(ss, sc) / 4.0 * 180.0 / Math.PI;
            return true;
        }

        // The vector from crop i to its nearest other crop within CropNeighbourMax.
        private static bool Nearest(List<SowPoint> crops, int i, out double dx, out double dz)
        {
            dx = dz = 0;
            var best = (double)CropNeighbourMax * CropNeighbourMax;
            var found = false;
            for (var j = 0; j < crops.Count; j++)
            {
                if (j == i) continue;
                double ex = crops[j].X - crops[i].X, ez = crops[j].Z - crops[i].Z;
                var d = ex * ex + ez * ez;
                if (d < 1e-6 || d > best) continue;
                best = d;
                dx = ex;
                dz = ez;
                found = true;
            }
            return found;
        }

        // Compass heading (degrees, mod 90) of the parcel's edges: the 4x circular mean of the gradient
        // directions of the parcel's indicator (1 on its cells) smoothed with a Gaussian of
        // ParcelSmooth, weighted by gradient length. The smoothing averages out the game's 1 m
        // world-axis cultivation staircase. False when the parcel is too small or its edges do not
        // agree on one heading mod 90 (a round or blob parcel).
        private static bool ParcelHeading(SowArea parcel, out double heading)
        {
            heading = 0;
            if (parcel.Cells.Count < MinParcelCells) return false;
            var sigma = ParcelSmooth / ParcelSample;
            var k = (int)Math.Ceiling(3 * sigma);
            var kernel = new double[2 * k + 1];
            for (var i = -k; i <= k; i++) kernel[i + k] = Math.Exp(-i * i / (2 * sigma * sigma));
            var pad = k + 1;
            var size = 2 * parcel.Half + 1 + 2 * pad;
            var f = new double[size, size];
            foreach (var c in parcel.Cells) f[c.Row + pad, c.Col + pad] = 1; // Row along +X, Col along +Z
            var t = new double[size, size];
            for (var i = 0; i < size; i++)
            for (var j = k; j < size - k; j++)
            {
                double sum = 0;
                for (var d = -k; d <= k; d++) sum += f[i, j + d] * kernel[d + k];
                t[i, j] = sum;
            }
            var g = new double[size, size];
            for (var i = k; i < size - k; i++)
            for (var j = 0; j < size; j++)
            {
                double sum = 0;
                for (var d = -k; d <= k; d++) sum += t[i + d, j] * kernel[d + k];
                g[i, j] = sum;
            }
            double sc = 0, ss = 0, w = 0;
            for (var i = 1; i < size - 1; i++)
            for (var j = 1; j < size - 1; j++)
            {
                double gx = g[i + 1, j] - g[i - 1, j], gz = g[i, j + 1] - g[i, j - 1];
                var m = Math.Sqrt(gx * gx + gz * gz);
                if (m < 1e-9) continue;
                var a = 4.0 * Math.Atan2(gx, gz);
                sc += m * Math.Cos(a);
                ss += m * Math.Sin(a);
                w += m;
            }
            if (w <= 0 || Math.Sqrt(sc * sc + ss * ss) / w < MinEdgeCoherence) return false;
            heading = Math.Atan2(ss, sc) / 4.0 * 180.0 / Math.PI;
            return true;
        }

        // Move (x, z) to the point of the crops' lattice (rows along angle, steps from their nearest
        // neighbours, phase from their positions) nearest it whose ground fits a field anchor.
        private static void SnapToCrops(List<SowPoint> crops, float angle, Func<float, float, SowGround> ground,
            ref float x, ref float z)
        {
            var a = angle * Math.PI / 180.0;
            double dx = Math.Sin(a), dz = Math.Cos(a); // row heading
            double rx = dz, rz = -dx;                  // right of it
            var along = new List<double>();
            var across = new List<double>();
            var cos20 = Math.Cos(20.0 * Math.PI / 180.0);
            for (var i = 0; i < crops.Count; i++)
            {
                if (!Nearest(crops, i, out var ex, out var ez)) continue;
                var len = Math.Sqrt(ex * ex + ez * ez);
                double pu = Math.Abs(ex * dx + ez * dz), pv = Math.Abs(ex * rx + ez * rz);
                if (pu >= cos20 * len) along.Add(pu);
                else if (pv >= cos20 * len) across.Add(pv);
            }
            if (along.Count == 0 && across.Count == 0) return;
            var su = along.Count > 0 ? Median(along) : Median(across);
            var sv = across.Count > 0 ? Median(across) : su;

            // Lattice origin: the circular mean of every crop's phase along and across the rows.
            var refc = crops[0];
            double cu = 0, su2 = 0, cv = 0, sv2 = 0;
            foreach (var p in crops)
            {
                double ox = p.X - refc.X, oz = p.Z - refc.Z;
                var pu = 2 * Math.PI * (ox * dx + oz * dz) / su;
                var pv = 2 * Math.PI * (ox * rx + oz * rz) / sv;
                cu += Math.Cos(pu);
                su2 += Math.Sin(pu);
                cv += Math.Cos(pv);
                sv2 += Math.Sin(pv);
            }
            var offU = Math.Atan2(su2, cu) / (2 * Math.PI) * su;
            var offV = Math.Atan2(sv2, cv) / (2 * Math.PI) * sv;
            var ox0 = refc.X + offU * dx + offV * rx;
            var oz0 = refc.Z + offU * dz + offV * rz;

            double qx = x - ox0, qz = z - oz0;
            var ku = Math.Round((qx * dx + qz * dz) / su);
            var kv = Math.Round((qx * rx + qz * rz) / sv);
            var best = double.MaxValue;
            float bx = x, bz = z;
            for (var i = -2; i <= 2; i++)
            for (var j = -2; j <= 2; j++)
            {
                var cxp = (float)(ox0 + (ku + i) * su * dx + (kv + j) * sv * rx);
                var czp = (float)(oz0 + (ku + i) * su * dz + (kv + j) * sv * rz);
                double ex = cxp - x, ez = czp - z;
                var d = ex * ex + ez * ez;
                if (d >= best) continue;
                var g = ground(cxp, czp);
                if (!g.Ok || !g.Cultivated || g.NormalY < MinNormalY) continue;
                best = d;
                bx = cxp;
                bz = czp;
            }
            x = bx;
            z = bz;
        }

        private static double Median(List<double> v)
        {
            v.Sort();
            var m = v.Count / 2;
            return v.Count % 2 == 1 ? v[m] : (v[m - 1] + v[m]) / 2;
        }
    }

    internal struct SowPoint
    {
        public float X, Z;

        public SowPoint(float x, float z)
        {
            X = x;
            Z = z;
        }
    }
}

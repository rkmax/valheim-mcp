using System;
using System.Collections.Generic;

namespace ValheimMCP.Tests
{
    internal static class Program
    {
        private static int _failed;
        private const float MinSpacing = 0.85f; // sapling_onion / carrot / turnip

        private static int Main()
        {
            WallRingAroundFloor();
            FlatLookingWallFace();
            AnchorNotCultivated();
            FieldBoundedByRadius();
            RotatedSquareStaysInside();
            CircleStaysInside();
            SpacingClearsMinSpacing();
            ParcelEdgeGivesAngle();
            CropRowsBeatParcelEdge();
            RoundParcelFallsBackToYaw();
            HeadingClosestToYaw();
            LatticeContinuesCropGrid();
            GivenAnchorPassesThrough();
            FenceSplitsField();
            FewSeedsGiveCompactBlock();
            Console.WriteLine(_failed == 0 ? "all checks passed" : _failed + " check(s) failed");
            return _failed == 0 ? 0 : 1;
        }

        // A cultivated floor (radius 6, y 0) inside a raised cultivated wall ring (6..8 m, a 1.5 grade,
        // too steep) with a cultivated plateau (y 3) beyond it.
        private static SowGround WallRing(float x, float z)
        {
            var d = (float)Math.Sqrt(x * x + z * z);
            if (d <= 6f) return Flat(0f, true);
            if (d <= 8f) return new SowGround { Ok = true, Y = (d - 6f) * 1.5f, NormalY = Normal(1.5f), Cultivated = true };
            return Flat(3f, true);
        }

        private static void WallRingAroundFloor()
        {
            Console.WriteLine("field: wall ring around a cultivated floor");
            var spacing = SowLattice.Spacing(MinSpacing);
            var calls = 0;
            var queried = new HashSet<(float, float)>();
            var area = SowLattice.Field(0.3f, -0.2f, 25f, spacing, SowLattice.FieldMaxRadius, (x, z) =>
            {
                calls++;
                queried.Add((x, z));
                return WallRing(x, z);
            });

            // Floor-only lattice: cells of the same lattice whose point lies on the floor.
            var floor = 0;
            var n = (int)Math.Floor(SowLattice.FieldMaxRadius / spacing);
            for (var r = -n; r <= n; r++)
            for (var c = -n; c <= n; c++)
            {
                SowLattice.Point(0.3f, -0.2f, 25f, spacing, r, c, out var x, out var z);
                if (Math.Sqrt(x * x + z * z) <= 6f) floor++;
            }
            Check(floor > 100, "floor-only lattice has " + floor + " cells");
            Check(area.AnchorCultivated, "anchor cell is cultivated");
            Check(area.Cells.Count == floor, "capacity " + area.Cells.Count + " = floor-only lattice count " + floor);
            var maxY = 0f;
            foreach (var cell in area.Cells) maxY = Math.Max(maxY, cell.Ground.Y);
            Check(maxY < 0.01f, "the plateau beyond the wall is not reached (max y " + maxY + ")");
            Check(calls == queried.Count, "one ground query per lattice cell (" + calls + " calls, " +
                                          queried.Count + " cells)");
            Check(Ordered(area.Cells), "cells come in lattice order");
        }

        // The same ring, but the narrow wall face reads flat (a normal sampled on its top): the y step
        // between neighbours still keeps the fill from climbing it.
        private static void FlatLookingWallFace()
        {
            Console.WriteLine("field: wall face that reads flat");
            var spacing = SowLattice.Spacing(MinSpacing);
            var area = SowLattice.Field(0f, 0f, 0f, spacing, SowLattice.FieldMaxRadius, (x, z) =>
            {
                var g = WallRing(x, z);
                g.NormalY = 1f;
                return g;
            });
            var maxY = 0f;
            foreach (var cell in area.Cells) maxY = Math.Max(maxY, cell.Ground.Y);
            // The foot of the face (steps under 0.3 m) may be taken; the 3 m plateau must not be.
            Check(area.Cells.Count > 100 && maxY < 1f,
                area.Cells.Count + " cells, max y " + maxY + ": the plateau is not reached");
        }

        private static void AnchorNotCultivated()
        {
            Console.WriteLine("field: anchor off the cultivated ground");
            var area = SowLattice.Field(0f, 0f, 0f, SowLattice.Spacing(MinSpacing), SowLattice.FieldMaxRadius,
                (x, z) => Flat(0f, x > 2f));
            Check(!area.AnchorCultivated && area.Cells.Count == 0, "not cultivated, no cells");
        }

        private static void FieldBoundedByRadius()
        {
            Console.WriteLine("field: open cultivated plain");
            var spacing = SowLattice.Spacing(MinSpacing);
            var area = SowLattice.Field(10f, 20f, 0f, spacing, SowLattice.FieldMaxRadius, (x, z) => Flat(1f, true));
            var far = 0.0;
            foreach (var cell in area.Cells)
                far = Math.Max(far, Math.Sqrt((cell.X - 10f) * (cell.X - 10f) + (cell.Z - 20f) * (cell.Z - 20f)));
            Check(far <= SowLattice.FieldMaxRadius + 1e-3, "farthest cell " + far.ToString("0.00") + " m <= 25 m");
            Check(area.Cells.Count > 2500, area.Cells.Count + " cells fill the 25 m disc");
        }

        private static void RotatedSquareStaysInside()
        {
            Console.WriteLine("square: rotated lattice stays inside the square");
            var spacing = SowLattice.Spacing(MinSpacing);
            foreach (var size in new[] { 10f, 20f, 30f })
            {
                var straight = SowLattice.Shape("square", 0f, 0f, 0f, spacing, size, (x, z) => Flat(0f, false)).Cells.Count;
                foreach (var angle in new[] { 0f, 17f, 45f, 73f, 90f, 200f, 333f })
                {
                    float cx = 100f, cz = -50f;
                    var cells = SowLattice.Shape("square", cx, cz, angle, spacing, size, (x, z) => Flat(0f, false)).Cells;
                    var a = angle * Math.PI / 180.0;
                    double dx = Math.Sin(a), dz = Math.Cos(a);
                    var worst = 0.0;
                    foreach (var cell in cells)
                    {
                        double ox = cell.X - cx, oz = cell.Z - cz;
                        var along = ox * dx + oz * dz;     // along the heading
                        var across = ox * dz - oz * dx;    // to the right of it
                        worst = Math.Max(worst, Math.Max(Math.Abs(along), Math.Abs(across)));
                    }
                    Check(worst <= size / 2 + 1e-3 && cells.Count == straight,
                        "size " + size + " angle " + angle + ": " + cells.Count + " cells, farthest edge offset " +
                        worst.ToString("0.000") + " <= " + size / 2);
                }
            }
        }

        private static void CircleStaysInside()
        {
            Console.WriteLine("circle: diameter and slope");
            var spacing = SowLattice.Spacing(MinSpacing);
            var all = SowLattice.Shape("circle", 0f, 0f, 30f, spacing, 20f, (x, z) => Flat(0f, false));
            var far = 0.0;
            foreach (var cell in all.Cells) far = Math.Max(far, Math.Sqrt(cell.X * cell.X + cell.Z * cell.Z));
            var square = SowLattice.Shape("square", 0f, 0f, 30f, spacing, 20f, (x, z) => Flat(0f, false)).Cells.Count;
            Check(far <= 10f + 1e-3 && all.Cells.Count < square,
                all.Cells.Count + " cells within 10 m (square of side 20: " + square + ")");
            // East half steep: those cells drop out.
            var half = SowLattice.Shape("circle", 0f, 0f, 30f, spacing, 20f,
                (x, z) => x > 0f ? new SowGround { Ok = true, NormalY = 0.79f } : Flat(0f, false));
            var west = 0;
            foreach (var cell in all.Cells) if (cell.X <= 0f) west++;
            Check(half.Cells.Count == west, "normal y < 0.8 excluded: " + half.Cells.Count + " = " + west);
            var none = SowLattice.Shape("circle", 0f, 0f, 0f, spacing, 20f, (x, z) => new SowGround());
            Check(none.Cells.Count == 0, "no ground, no cells");
        }

        private static void SpacingClearsMinSpacing()
        {
            Console.WriteLine("spacing");
            var spacing = SowLattice.Spacing(MinSpacing);
            Check(Math.Abs(spacing - (MinSpacing + 0.01f)) < 1e-6, "spacing " + spacing + " = minSpacing + 0.01");
            var cells = SowLattice.Shape("square", 3.7f, -8.1f, 37f, spacing, 10f, (x, z) => Flat(0f, false)).Cells;
            var closest = double.MaxValue;
            for (var i = 0; i < cells.Count; i++)
            for (var j = i + 1; j < cells.Count; j++)
            {
                double ex = cells[i].X - cells[j].X, ez = cells[i].Z - cells[j].Z;
                closest = Math.Min(closest, Math.Sqrt(ex * ex + ez * ez));
            }
            Check(closest >= MinSpacing + 0.005, "closest pair " + closest.ToString("0.0000") + " m clears minSpacing " +
                                                 MinSpacing);
        }

        // ---- field default angle ----

        // A cultivated rectangle (length x width) centred on (cx, cz), its length along compass heading
        // `heading`, on flat ground.
        private static Func<float, float, SowGround> Rect(float cx, float cz, float heading, float length, float width)
        {
            var a = heading * Math.PI / 180.0;
            double dx = Math.Sin(a), dz = Math.Cos(a);
            return (x, z) =>
            {
                double ox = x - cx, oz = z - cz;
                var u = ox * dx + oz * dz;
                var v = ox * dz - oz * dx;
                return Flat(0f, Math.Abs(u) <= length / 2 && Math.Abs(v) <= width / 2);
            };
        }

        // Crops on a lattice (heading, spacing) from (ox, oz): rows x cols.
        private static List<SowPoint> CropGrid(float ox, float oz, float heading, float spacing, int rows, int cols)
        {
            var list = new List<SowPoint>();
            for (var r = 0; r < rows; r++)
            for (var c = 0; c < cols; c++)
            {
                SowLattice.Point(ox, oz, heading, spacing, r, c, out var x, out var z);
                list.Add(new SowPoint(x, z));
            }
            return list;
        }

        private static double AngleDiff90(double a, double b)
        {
            var d = ((a - b) % 90.0 + 90.0) % 90.0;
            return Math.Min(d, 90.0 - d);
        }

        private static double AngleDiff(double a, double b)
        {
            return Math.Abs(((a - b) % 360.0 + 540.0) % 360.0 - 180.0);
        }

        private static void ParcelEdgeGivesAngle()
        {
            Console.WriteLine("field angle: rectangular parcel rotated 30 deg");
            foreach (var size in new[] { (16f, 8f), (10f, 9f), (30f, 12f) })
            {
                float x = float.NaN, z = float.NaN, angle = float.NaN;
                var src = SowLattice.FieldDefaults(ref x, ref z, ref angle, 5.3f, -2.6f, 20f, null,
                    Rect(5f, -3f, 30f, size.Item1, size.Item2));
                Check(src == "parcel" && AngleDiff90(angle, 30) <= 2,
                    size.Item1 + " x " + size.Item2 + ": " + src + " angle " + angle.ToString("0.00") + " = 30 mod 90 (within 2)");
            }
            // The game keeps cultivation on a 1 m world-axis grid: the parcel's edges are staircases.
            var exact = Rect(5f, -3f, 30f, 16f, 8f);
            float qx = float.NaN, qz = float.NaN, qa = float.NaN;
            var qsrc = SowLattice.FieldDefaults(ref qx, ref qz, ref qa, 5.3f, -2.6f, 20f, null,
                (x, z) => exact((float)Math.Floor(x) + 0.5f, (float)Math.Floor(z) + 0.5f));
            Check(qsrc == "parcel" && AngleDiff90(qa, 30) <= 2,
                "16 x 8 on the 1 m cultivation grid: " + qsrc + " angle " + qa.ToString("0.00") + " = 30 mod 90 (within 2)");
        }

        private static void CropRowsBeatParcelEdge()
        {
            Console.WriteLine("field angle: crop grid rotated 17 deg on a parcel rotated 30 deg");
            var spacing = SowLattice.Spacing(MinSpacing);
            var crops = CropGrid(2f, -4f, 17f, spacing, 4, 6);
            float x = float.NaN, z = float.NaN, angle = float.NaN;
            var src = SowLattice.FieldDefaults(ref x, ref z, ref angle, 5.3f, -2.6f, 20f, crops, Rect(5f, -3f, 30f, 16f, 8f));
            Check(src == "crops" && AngleDiff90(angle, 17) <= 2,
                src + " angle " + angle.ToString("0.00") + " = 17 mod 90 (within 2), not the parcel's 30");
            // Crops on cultivated ground not connected to the parcel are not its rows.
            var parcel = Rect(5f, -3f, 30f, 16f, 8f);
            Func<float, float, SowGround> twoFields = (gx, gz) =>
                gx > 30f ? Flat(0f, true) : parcel(gx, gz);
            x = z = angle = float.NaN;
            src = SowLattice.FieldDefaults(ref x, ref z, ref angle, 5.3f, -2.6f, 20f, CropGrid(40f, 0f, 17f, spacing, 4, 6),
                twoFields);
            Check(src == "parcel" && AngleDiff90(angle, 30) <= 2,
                "crops on another field ignored: " + src + " angle " + angle.ToString("0.00"));
        }

        private static void RoundParcelFallsBackToYaw()
        {
            Console.WriteLine("field angle: round and blob parcels without crops");
            float x = float.NaN, z = float.NaN, angle = float.NaN;
            var src = SowLattice.FieldDefaults(ref x, ref z, ref angle, 1f, 2f, 123.4f, null,
                (gx, gz) => Flat(0f, gx * gx + gz * gz <= 64f));
            Check(src == "yaw" && Math.Abs(angle - 123.4f) < 1e-3, "disc r 8: " + src + " angle " + angle);
            x = z = angle = float.NaN;
            src = SowLattice.FieldDefaults(ref x, ref z, ref angle, 1f, 2f, 300f, null, (gx, gz) =>
            {
                // An ellipse with a lobe: no straight edges.
                var e = gx * gx / 100f + gz * gz / 36f <= 1f;
                var lobe = (gx - 8f) * (gx - 8f) + (gz - 4f) * (gz - 4f) <= 16f;
                return Flat(0f, e || lobe);
            });
            Check(src == "yaw" && Math.Abs(angle - 300f) < 1e-3, "blob: " + src + " angle " + angle);
            x = z = angle = float.NaN;
            src = SowLattice.FieldDefaults(ref x, ref z, ref angle, 1f, 2f, -45f, null, (gx, gz) => Flat(0f, gx * gx + gz * gz <= 64f));
            Check(src == "yaw" && Math.Abs(angle - 315f) < 1e-3, "yaw -45 normalised: " + angle);
        }

        private static void HeadingClosestToYaw()
        {
            Console.WriteLine("field angle: the heading mod 90 closest to the player yaw");
            foreach (var c in new[] { (20f, 30f), (100f, 120f), (200f, 210f), (290f, 300f), (350f, 30f), (-60f, 300f), (75.1f, 120f) })
            {
                float x = float.NaN, z = float.NaN, angle = float.NaN;
                SowLattice.FieldDefaults(ref x, ref z, ref angle, 5.3f, -2.6f, c.Item1, null, Rect(5f, -3f, 30f, 16f, 8f));
                Check(AngleDiff(angle, c.Item2) <= 2 && angle >= 0f && angle < 360f,
                    "yaw " + c.Item1 + ": angle " + angle.ToString("0.00") + " ~ " + c.Item2);
            }
        }

        private static void LatticeContinuesCropGrid()
        {
            Console.WriteLine("field anchor: the lattice continues the existing crop grid");
            var spacing = SowLattice.Spacing(MinSpacing);
            var ground = Rect(5f, -3f, 30f, 16f, 8f);
            var crops = CropGrid(2.13f, -4.77f, 17f, spacing, 4, 6);
            foreach (var yaw in new[] { 10f, 95f, 250f })
            {
                float x = float.NaN, z = float.NaN, angle = float.NaN;
                SowLattice.FieldDefaults(ref x, ref z, ref angle, 7.41f, -1.03f, yaw, crops, ground);
                var area = SowLattice.Field(x, z, angle, spacing, SowLattice.FieldMaxRadius, ground);
                var worst = 0.0;
                foreach (var crop in crops)
                {
                    var near = double.MaxValue;
                    foreach (var cell in area.Cells)
                        near = Math.Min(near, Math.Sqrt((cell.X - crop.X) * (cell.X - crop.X) + (cell.Z - crop.Z) * (cell.Z - crop.Z)));
                    worst = Math.Max(worst, near);
                }
                var moved = Math.Sqrt((x - 7.41f) * (x - 7.41f) + (z + 1.03f) * (z + 1.03f));
                Check(worst <= 0.05 && moved <= spacing,
                    "yaw " + yaw + ": every crop within " + worst.ToString("0.0000") + " m of a lattice point; anchor moved " +
                    moved.ToString("0.00") + " m");
            }
        }

        private static void GivenAnchorPassesThrough()
        {
            Console.WriteLine("field anchor: given angle and x, z pass through");
            var spacing = SowLattice.Spacing(MinSpacing);
            var ground = Rect(5f, -3f, 30f, 16f, 8f);
            var crops = CropGrid(2.13f, -4.77f, 17f, spacing, 4, 6);
            float x = 6.5f, z = -2.25f, angle = 44.5f;
            var src = SowLattice.FieldDefaults(ref x, ref z, ref angle, 7.41f, -1.03f, 10f, crops, ground);
            Check(src == "given" && x == 6.5f && z == -2.25f && angle == 44.5f, "x, z, angle given: unchanged");
            x = z = float.NaN;
            angle = 44.5f;
            SowLattice.FieldDefaults(ref x, ref z, ref angle, 7.41f, -1.03f, 10f, crops, ground);
            Check(x == 7.41f && z == -1.03f && angle == 44.5f, "angle given: anchor = player, not snapped");
            x = 6.5f;
            z = -2.25f;
            angle = float.NaN;
            src = SowLattice.FieldDefaults(ref x, ref z, ref angle, 7.41f, -1.03f, 10f, crops, ground);
            Check(src == "crops" && x == 6.5f && z == -2.25f && AngleDiff90(angle, 17) <= 2,
                "x, z given: angle from crops (" + angle.ToString("0.00") + "), anchor unchanged");
        }

        // Cultivated flat ground on both sides of a fence along x = 3 (built after cultivating, so the
        // ground under it stays cultivated): the field stays on the anchor's side.
        private static void FenceSplitsField()
        {
            Console.WriteLine("field: fence across cultivated ground");
            var spacing = SowLattice.Spacing(MinSpacing);
            var whole = SowLattice.Field(0f, 0f, 0f, spacing, SowLattice.FieldMaxRadius, (x, z) => Flat(0f, true));
            var area = SowLattice.Field(0f, 0f, 0f, spacing, SowLattice.FieldMaxRadius, (x, z) => Flat(0f, true),
                (a, b) => (a.X - 3f) * (b.X - 3f) < 0f);
            var near = 0;
            foreach (var cell in whole.Cells)
                if (cell.X < 3f) near++;
            var beyond = 0;
            foreach (var cell in area.Cells)
                if (cell.X > 3f) beyond++;
            Check(beyond == 0, "no cell beyond the fence (" + beyond + ")");
            Check(area.Cells.Count == near, "capacity " + area.Cells.Count + " = cells on the anchor's side " + near);
        }

        // Fewer seeds than room on a wide flat field: the first 20 cells of the sow order form a compact
        // block around the anchor, not a row across the field.
        private static void FewSeedsGiveCompactBlock()
        {
            Console.WriteLine("field: few seeds give a compact block");
            var spacing = SowLattice.Spacing(MinSpacing);
            var area = SowLattice.Field(0f, 0f, 30f, spacing, SowLattice.FieldMaxRadius, (x, z) => Flat(0f, true));
            var order = SowLattice.Compact(area);
            Check(order.Count == area.Cells.Count, "the order keeps every cell");
            var picked = order.GetRange(0, 20);
            int r0 = int.MaxValue, r1 = int.MinValue, c0 = int.MaxValue, c1 = int.MinValue;
            var keys = new HashSet<(int, int)>();
            foreach (var cell in picked)
            {
                r0 = Math.Min(r0, cell.Row);
                r1 = Math.Max(r1, cell.Row);
                c0 = Math.Min(c0, cell.Col);
                c1 = Math.Max(c1, cell.Col);
                keys.Add((cell.Row, cell.Col));
            }
            Check(r1 - r0 + 1 <= 5 && c1 - c0 + 1 <= 5, "20 cells fit a 5 x 5 box (" + (r1 - r0 + 1) + " x " +
                                                         (c1 - c0 + 1) + ")");
            Check(keys.Contains((area.Half, area.Half)), "the block contains the anchor cell");
            var isolated = 0;
            foreach (var (r, c) in keys)
                if (!keys.Contains((r + 1, c)) && !keys.Contains((r - 1, c)) && !keys.Contains((r, c + 1)) &&
                    !keys.Contains((r, c - 1)))
                    isolated++;
            Check(isolated == 0, "no picked cell stands apart from the block (" + isolated + ")");
        }

        private static SowGround Flat(float y, bool cultivated)
        {
            return new SowGround { Ok = true, Y = y, NormalY = 1f, Cultivated = cultivated };
        }

        private static float Normal(float grade)
        {
            return (float)(1.0 / Math.Sqrt(1.0 + grade * grade));
        }

        private static bool Ordered(List<SowCell> cells)
        {
            for (var i = 1; i < cells.Count; i++)
            {
                SowCell a = cells[i - 1], b = cells[i];
                if (a.Row > b.Row) return false;
                if (a.Row == b.Row && (a.Row % 2 == 0 ? a.Col >= b.Col : a.Col <= b.Col)) return false;
            }
            return true;
        }

        private static void Check(bool ok, string what)
        {
            Console.WriteLine((ok ? "  ok   " : "  FAIL ") + what);
            if (!ok) _failed++;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>What a <c>plant</c> call asks for, parsed on the HTTP thread.</summary>
    internal sealed class PlantRequest
    {
        public string Piece;
        public string Mode; // "points" | "grid" | "fill" | "field" | "circle" | "square"
        public List<Vector2> Points = new List<Vector2>(); // x, z (points mode)
        public float X, Z, Angle, Radius;                  // grid origin / fill center, row heading, fill radius
        public float Size;                                 // circle diameter / square side
        public int Rows, Cols, Count;                      // 0 = not given
        public float Spacing = float.NaN, RowSpacing = float.NaN;
        public bool DryRun;
        public bool Preview; // with DryRun: ghosts at the ok points (PlanPreview.PreviewSow), cap PreviewMaxTargets
        public int TimeoutMs;
    }

    internal sealed class PlantTarget
    {
        public float X, Z, Y;
        public float Slope = float.NaN; // ground normal's y; NaN until the ground was read
        public int Row = -1, Col = -1;
        public string Result; // null while pending
        public string Detail;
    }

    internal sealed class PlantPlan
    {
        public Piece Piece;
        public string PieceName; // readable off the main thread
        public Plant Plant;
        public ItemDrop.ItemData Tool;
        public float GrowRadius, ColliderRadius, MinSpacing, Spacing, RowSpacing;
        public bool Capped; // preview: the PreviewMaxTargets cap left out points that pass the checks
        public readonly List<PlantTarget> Targets = new List<PlantTarget>();
    }

    /// <summary>
    ///     Layout and pre-checks for the <c>plant</c> tool. Every method MUST run on the
    ///     main thread.
    ///
    ///     A sapling grows only while <c>Plant.HaveGrowSpace</c> finds, inside a sphere of
    ///     <c>m_growRadius</c> around it, no collider other than unhealthy plants. So a new
    ///     plant needs room on both sides: its own sphere must be clear, and it must not sit
    ///     inside a healthy neighbour's sphere (its root collider would stunt that neighbour).
    ///     Two plants of the same kind therefore need <c>growRadius + colliderRadius</c>
    ///     between centres, the collider at its widest over the plant's life (the grown crop
    ///     can be wider than the sapling, and blocks a slower neighbour); <see cref="Check" /> applies the same physics queries the game
    ///     runs, and placement itself still goes through the game's own validation.
    /// </summary>
    internal static class Planting
    {
        public const int MaxTargets = 300;
        public const int PreviewMaxTargets = PlanPreview.MaxGhosts; // plant preview: the whole sow loop, not one call
        public const float FillMaxRadius = 25f; // fill checks every lattice cell in one frame
        private const float SpacingMargin = 0.05f;   // keeps sphere-vs-collider tests off the exact boundary
        private const float NeighbourScanRadius = 4f; // larger than any vanilla plant's growRadius + grown crop

        private static int _spaceMask, _roofMask;

        // Plant.HaveGrowSpace / Plant.HaveRoof masks.
        private static int SpaceMask => _spaceMask != 0
            ? _spaceMask
            : _spaceMask = LayerMask.GetMask("Default", "static_solid", "Default_small", "piece", "piece_nonsolid");

        private static int RoofMask => _roofMask != 0
            ? _roofMask
            : _roofMask = LayerMask.GetMask("Default", "static_solid", "piece");

        /// <summary>Resolve the piece and tool, lay out the targets and pre-check them. Returns an error or null.</summary>
        public static string Resolve(Player p, PlantRequest req, out PlantPlan plan)
        {
            plan = null;
            var tool = FindTool(p, req.Piece, out var prefab);
            if (tool == null)
            {
                var known = KnownPlantPieces(p);
                return known.Count == 0
                    ? "no tool in the inventory places plants (equip or carry a cultivator)"
                    : "unknown plant piece '" + req.Piece + "' (available: " + string.Join(", ", known) + ")";
            }

            var piece = prefab.GetComponent<Piece>();
            var plant = prefab.GetComponent<Plant>();
            plan = new PlantPlan
            {
                Piece = piece, PieceName = prefab.name, Plant = plant, Tool = tool,
                GrowRadius = plant.m_growRadius,
                ColliderRadius = LifeRadiusXZ(prefab, plant)
            };
            plan.MinSpacing = MinSpacing(plan.GrowRadius, plan.ColliderRadius);
            var area = IsAreaMode(req.Mode);
            plan.Spacing = area ? SowLattice.Spacing(plan.MinSpacing) : float.IsNaN(req.Spacing) ? plan.MinSpacing : req.Spacing;
            plan.RowSpacing = area || float.IsNaN(req.RowSpacing) ? plan.Spacing : req.RowSpacing;
            if (req.Mode != "points")
            {
                if (plan.Spacing < plan.MinSpacing || Mathf.Abs(plan.RowSpacing) < plan.MinSpacing)
                    return "spacing " + N(plan.Spacing) + " / rowSpacing " + N(plan.RowSpacing) + " is below the " +
                           N(plan.MinSpacing) + " m '" + req.Piece + "' needs to grow (growRadius " +
                           N(plan.GrowRadius) + " + collider " + N(plan.ColliderRadius) + ")";
            }

            switch (req.Mode)
            {
                case "points": LayoutPoints(plan, req); break;
                case "grid": LayoutGrid(plan, req); break;
                case "fill": LayoutFill(plan, req); break;
                case "field":
                case "circle":
                case "square":
                {
                    var err = LayoutArea(plan, req, p);
                    if (err != null) return err;
                    break;
                }
                default: return "unknown mode " + req.Mode;
            }

            var max = req.Preview ? PreviewMaxTargets : MaxTargets;
            if (plan.Targets.Count > max)
                return "layout has " + plan.Targets.Count + " points; the limit per call is " + max;
            return null;
        }

        /// <summary>
        ///     Why a plant at (x, z) would fail to place or to grow right now, or null when it
        ///     is fine. Sets <paramref name="t" />.Y to the ground height.
        /// </summary>
        public static string Check(PlantPlan plan, PlantTarget t, out string detail)
        {
            detail = null;
            var g = Ground(t.X, t.Z);
            if (!g.Ok) return "no_ground";
            t.Y = g.Y;
            t.Slope = g.NormalY;
            return CheckGrounded(plan, t, out detail);
        }

        /// <summary>
        ///     One ground query (<c>ZoneSystem.GetGroundData</c>, the terrain ray): height, normal and
        ///     whether the spot is cultivated.
        /// </summary>
        public static SowGround Ground(float x, float z)
        {
            var pos = new Vector3(x, 0f, z);
            ZoneSystem.instance.GetGroundData(ref pos, out var normal, out _, out _, out var hmap);
            // The terrain ray mask only holds heightmaps, so no heightmap means no hit.
            if (hmap == null) return new SowGround();
            return new SowGround { Ok = true, Y = pos.y, NormalY = normal.y, Cultivated = hmap.IsCultivated(pos) };
        }

        // Check once t.Y holds the ground height.
        private static string CheckGrounded(PlantPlan plan, PlantTarget t, out string detail)
        {
            detail = null;
            var pos = new Vector3(t.X, t.Y, t.Z);

            var hm = Heightmap.FindHeightmap(pos);
            if (hm == null) return "no_ground";
            if ((plan.Piece.m_cultivatedGroundOnly || plan.Plant.m_needCultivatedGround) && !hm.IsCultivated(pos))
                return "not_cultivated";
            var biome = Heightmap.FindBiome(pos);
            if ((biome & plan.Plant.m_biome) == 0) return "wrong_biome";
            // Plant.UpdateHealth's temperature rules.
            if (!plan.Plant.m_tolerateHeat && biome == Heightmap.Biome.AshLands && !ShieldGenerator.IsInsideShield(pos))
                return "too_hot";
            if (!plan.Plant.m_tolerateCold && (biome == Heightmap.Biome.DeepNorth || biome == Heightmap.Biome.Mountain) &&
                !ShieldGenerator.IsInsideShield(pos))
                return "too_cold";
            if (Location.IsInsideNoBuildLocation(pos)) return "no_build_zone";
            if (!PrivateArea.CheckAccess(pos, 0f, false)) return "private_zone";

            if (Physics.Raycast(pos, Vector3.up, out var roof, 100f, RoofMask))
            {
                detail = Name(roof.collider);
                return "no_sun";
            }

            // The new plant's own HaveGrowSpace.
            foreach (var c in Physics.OverlapSphere(pos, plan.GrowRadius, SpaceMask))
            {
                var other = c.GetComponent<Plant>();
                if (other == null || other.GetStatus() == Plant.Status.Healthy)
                {
                    detail = Name(c);
                    return "no_space";
                }
            }

            if (plan.Plant.m_growRadiusVines > 0f)
            {
                foreach (var c in Physics.OverlapSphere(pos, plan.Plant.m_growRadiusVines, SpaceMask))
                {
                    if (c.GetComponentInParent<Vine>() == null) continue;
                    detail = Name(c);
                    return "no_space";
                }
            }

            // Each neighbour sapling against this plant over both lives. Healthy neighbours: their
            // HaveGrowSpace once this plant's colliders exist, up to its grown size. Any neighbour:
            // this plant's own sphere once the neighbour grows, since the grown crop or tree is no
            // Plant and blocks whatever its state. XZ distance: the colliders rise from the base,
            // so on a slope the 3D centre distance would overstate the gap.
            foreach (var c in Physics.OverlapSphere(pos, NeighbourScanRadius, SpaceMask))
            {
                var other = c.GetComponentInParent<Plant>();
                if (other == null) continue;
                var op = other.transform.position;
                var d = new Vector2(op.x - pos.x, op.z - pos.z).magnitude;
                if (other.GetStatus() == Plant.Status.Healthy && d < other.m_growRadius + plan.ColliderRadius)
                {
                    detail = Name(c);
                    return "crowds_neighbor";
                }
                var prefab = ZNetScene.instance != null
                    ? ZNetScene.instance.GetPrefab(Utils.GetPrefabName(other.gameObject))
                    : null;
                if (prefab != null && d < plan.GrowRadius + LifeRadiusXZ(prefab, other))
                {
                    detail = Name(c) + " once grown";
                    return "no_space";
                }
            }

            return null;
        }

        // ---- layouts ----

        // Rows run along the compass heading `angle` (0 = +Z/north, 90 = +X/east); row r is
        // offset to the right of that heading by r * rowSpacing (negative = to the left).
        private static Vector2 RowDir(float angle)
        {
            var a = angle * Mathf.Deg2Rad;
            return new Vector2(Mathf.Sin(a), Mathf.Cos(a));
        }

        private static Vector2 RightOf(Vector2 dir)
        {
            return new Vector2(dir.y, -dir.x);
        }

        private static void LayoutPoints(PlantPlan plan, PlantRequest req)
        {
            foreach (var pt in req.Points)
            {
                var t = new PlantTarget { X = pt.x, Z = pt.y };
                // Points closer than MinSpacing to an earlier point would stunt each other.
                foreach (var prev in plan.Targets)
                {
                    if (prev.Result != null) continue;
                    if (new Vector2(prev.X - t.X, prev.Z - t.Z).magnitude < plan.MinSpacing)
                    {
                        t.Result = "too_close_to_planned";
                        t.Detail = N(prev.X) + "," + N(prev.Z);
                        break;
                    }
                }
                plan.Targets.Add(t);
            }
        }

        private static void LayoutGrid(PlantPlan plan, PlantRequest req)
        {
            var rows = req.Rows;
            var cols = req.Cols > 0 ? req.Cols : (req.Count + rows - 1) / rows;
            var limit = req.Count > 0 ? Math.Min(req.Count, rows * cols) : rows * cols;
            var dir = RowDir(req.Angle);
            var right = RightOf(dir);
            var origin = new Vector2(req.X, req.Z);
            // Fill row by row so a partial count leaves whole rows plus one short row.
            for (var r = 0; r < rows && plan.Targets.Count < limit; r++)
            for (var c = 0; c < cols && plan.Targets.Count < limit; c++)
            {
                var pt = origin + dir * (c * plan.Spacing) + right * (r * plan.RowSpacing);
                plan.Targets.Add(new PlantTarget { X = pt.x, Z = pt.y, Row = r, Col = c });
            }
            Serpentine(plan.Targets);
        }

        // Lattice aligned to `angle`, centred on (x, z), clipped to `radius`; keeps the first
        // `count` cells that pass Check, filling whole rows from the left-most row.
        private static void LayoutFill(PlantPlan plan, PlantRequest req)
        {
            var dir = RowDir(req.Angle);
            var right = RightOf(dir);
            var center = new Vector2(req.X, req.Z);
            var rowStep = Mathf.Abs(plan.RowSpacing);
            var half = Mathf.FloorToInt(req.Radius / Mathf.Min(plan.Spacing, rowStep));
            var picked = new List<PlantTarget>();
            for (var r = -half; r <= half && picked.Count < req.Count; r++)
            for (var c = -half; c <= half && picked.Count < req.Count; c++)
            {
                var offset = dir * (c * plan.Spacing) + right * (r * rowStep);
                if (offset.magnitude > req.Radius) continue;
                var pt = center + offset;
                var t = new PlantTarget { X = pt.x, Z = pt.y, Row = r + half, Col = c + half };
                if (Check(plan, t, out _) != null) continue;
                picked.Add(t);
            }
            Serpentine(picked);
            plan.Targets.AddRange(picked);
        }

        public static bool IsAreaMode(string mode)
        {
            return mode == "field" || mode == "circle" || mode == "square";
        }

        // Fill in an area request's missing anchor (player position) and angle: player yaw, or for a
        // field the parcel's rows and, with crops on it and no anchor given, an anchor on their grid
        // (SowLattice.FieldDefaults).
        public static void DefaultAnchor(Player p, string shape, ref float x, ref float z, ref float angle)
        {
            var pos = p.transform.position;
            if (shape == "field")
            {
                var given = !float.IsNaN(x) && !float.IsNaN(z);
                var crops = float.IsNaN(angle) ? FieldCrops(given ? x : pos.x, given ? z : pos.z) : null;
                SowLattice.FieldDefaults(ref x, ref z, ref angle, pos.x, pos.z, p.transform.eulerAngles.y, crops, Ground,
                    Divided);
                return;
            }
            if (float.IsNaN(x) || float.IsNaN(z))
            {
                x = pos.x;
                z = pos.z;
            }
            if (float.IsNaN(angle)) angle = p.transform.eulerAngles.y;
        }

        // Crops within FieldMaxRadius of (x, z): growing plants that need cultivated ground and pickables
        // on cultivated ground (grown crops). Networked objects only, so preview ghosts are left out.
        private static List<SowPoint> FieldCrops(float x, float z)
        {
            var crops = new List<SowPoint>();
            var r2 = SowLattice.FieldMaxRadius * SowLattice.FieldMaxRadius;
            foreach (var plant in UnityEngine.Object.FindObjectsByType<Plant>(FindObjectsSortMode.None))
            {
                var pos = plant.transform.position;
                if ((pos.x - x) * (pos.x - x) + (pos.z - z) * (pos.z - z) > r2 || !Networked(plant)) continue;
                var piece = plant.GetComponent<Piece>();
                if (!plant.m_needCultivatedGround && !(piece != null && piece.m_cultivatedGroundOnly)) continue;
                crops.Add(new SowPoint(pos.x, pos.z));
            }
            foreach (var pick in UnityEngine.Object.FindObjectsByType<Pickable>(FindObjectsSortMode.None))
            {
                var pos = pick.transform.position;
                if ((pos.x - x) * (pos.x - x) + (pos.z - z) * (pos.z - z) > r2 || !Networked(pick)) continue;
                if (!Ground(pos.x, pos.z).Cultivated) continue;
                crops.Add(new SowPoint(pos.x, pos.z));
            }
            return crops;
        }

        private static bool Networked(Component c)
        {
            var nv = c.GetComponent<ZNetView>();
            return nv != null && nv.IsValid();
        }

        // The field / circle / square lattice (SowLattice) at the plan's spacing.
        public static SowArea Area(string shape, float x, float z, float angle, float size, float spacing)
        {
            return shape == "field"
                ? SowLattice.Field(x, z, angle, spacing, SowLattice.FieldMaxRadius, Ground, Divided)
                : SowLattice.Shape(shape, x, z, angle, spacing, size, Ground);
        }

        private const float DividerFloor = 0.1f;      // m above the lower cell's ground: rugs and paths lie below
        private const float DividerTop = 2f;          // m above the higher cell's ground
        private const float DividerHalfWidth = 0.05f;
        private static readonly Collider[] DividerHits = new Collider[64];
        private static int _dividerMask;

        private static int DividerMask => _dividerMask != 0
            ? _dividerMask
            : _dividerMask = LayerMask.GetMask("piece", "piece_nonsolid");

        // A construction (fence, wall, beam) between two neighbouring field cells: a solid piece collider,
        // plants and grown crops aside, inside the thin box joining their points from DividerFloor to
        // DividerTop above the ground.
        public static bool Divided(SowCell a, SowCell b)
        {
            var flat = new Vector3(b.X - a.X, 0f, b.Z - a.Z);
            var len = flat.magnitude;
            if (len < 1e-4f) return false;
            var bottom = Mathf.Min(a.Ground.Y, b.Ground.Y) + DividerFloor;
            var top = Mathf.Max(a.Ground.Y, b.Ground.Y) + DividerTop;
            var center = new Vector3((a.X + b.X) / 2f, (bottom + top) / 2f, (a.Z + b.Z) / 2f);
            var half = new Vector3(DividerHalfWidth, (top - bottom) / 2f, len / 2f);
            var n = Physics.OverlapBoxNonAlloc(center, half, DividerHits, Quaternion.LookRotation(flat), DividerMask,
                QueryTriggerInteraction.Ignore);
            for (var i = 0; i < n; i++)
            {
                var c = DividerHits[i];
                if (c.GetComponentInParent<Plant>() != null || c.GetComponentInParent<Pickable>() != null) continue;
                return true;
            }
            return false;
        }

        // The first min(count or MaxTargets, seeds) cells that pass Check along the spiral out of the
        // anchor (SowLattice.Compact), so fewer seeds than room give a compact block around it, walked in
        // serpentine rows; cells already planted fail no_space and are left out, so the same anchor
        // continues the block outward. A preview takes min(count or seeds, seeds, PreviewMaxTargets):
        // what the whole sow loop would plant.
        private static string LayoutArea(PlantPlan plan, PlantRequest req, Player p)
        {
            DefaultAnchor(p, req.Mode, ref req.X, ref req.Z, ref req.Angle);
            var area = Area(req.Mode, req.X, req.Z, req.Angle, req.Size, plan.Spacing);
            if (req.Mode == "field" && !area.AnchorCultivated) return "not_on_cultivated";
            var seeds = SeedsLeft(p, plan.Piece);
            var wanted = req.Preview
                ? Math.Min(req.Count > 0 ? req.Count : seeds, seeds)
                : Math.Min(req.Count > 0 ? req.Count : MaxTargets, seeds);
            var limit = req.Preview ? Math.Min(wanted, PreviewMaxTargets) : wanted;
            foreach (var cell in SowLattice.Compact(area))
            {
                var full = plan.Targets.Count >= limit;
                if (full && !(limit < wanted)) break;
                var t = new PlantTarget
                {
                    X = cell.X, Z = cell.Z, Y = cell.Ground.Y, Slope = cell.Ground.NormalY, Row = cell.Row,
                    Col = cell.Col
                };
                if (CheckGrounded(plan, t, out _) != null) continue;
                if (full)
                {
                    plan.Capped = true; // one more point would pass: the preview cap cut the layout
                    break;
                }
                plan.Targets.Add(t);
            }
            Serpentine(plan.Targets);
            return null;
        }

        // Reverse every other row so the walk goes back and forth instead of returning to the start.
        private static void Serpentine(List<PlantTarget> targets)
        {
            targets.Sort((a, b) =>
            {
                if (a.Row != b.Row) return a.Row.CompareTo(b.Row);
                return a.Row % 2 == 0 ? a.Col.CompareTo(b.Col) : b.Col.CompareTo(a.Col);
            });
        }

        // ---- pieces and tools ----

        // The equipped tool when it can place the piece, else the first inventory tool that can.
        private static ItemDrop.ItemData FindTool(Player p, string pieceName, out GameObject prefab)
        {
            prefab = null;
            ItemDrop.ItemData found = null;
            foreach (var item in p.GetInventory().GetAllItems())
            {
                var go = FindPlantPrefab(item, pieceName);
                if (go == null) continue;
                if (found == null || p.IsItemEquiped(item))
                {
                    found = item;
                    prefab = go;
                }
            }
            return found;
        }

        private static GameObject FindPlantPrefab(ItemDrop.ItemData item, string pieceName)
        {
            var table = item.m_shared.m_buildPieces;
            if (table == null) return null;
            foreach (var go in table.m_pieces)
            {
                if (go != null && go.name == pieceName && go.GetComponent<Plant>() != null &&
                    go.GetComponent<Piece>() != null)
                    return go;
            }
            return null;
        }

        private static List<string> KnownPlantPieces(Player p)
        {
            var names = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var item in p.GetInventory().GetAllItems())
            {
                var table = item.m_shared.m_buildPieces;
                if (table == null) continue;
                foreach (var go in table.m_pieces)
                {
                    if (go != null && go.GetComponent<Plant>() != null) names.Add(go.name);
                }
            }
            return new List<string>(names);
        }

        // Horizontal reach of every prefab collider a neighbour's HaveGrowSpace overlap can
        // hit (any collider on a space-mask layer, triggers included, since OverlapSphere
        // reports triggers by default). Prefab colliders are not in the scene, so bounds are
        // computed from their shape parameters instead of Collider.bounds.
        private static float ColliderRadiusXZ(GameObject prefab)
        {
            var s = prefab.transform.localScale;
            var scale = Mathf.Max(Mathf.Abs(s.x), Mathf.Abs(s.z));
            var radius = 0f;
            foreach (var c in prefab.GetComponentsInChildren<Collider>(true))
            {
                if (((1 << c.gameObject.layer) & SpaceMask) == 0) continue;
                var lp = c.transform == prefab.transform
                    ? Vector3.zero
                    : prefab.transform.InverseTransformPoint(c.transform.position);
                float r = new Vector2(lp.x, lp.z).magnitude;
                switch (c)
                {
                    case SphereCollider sc:
                        r += new Vector2(sc.center.x, sc.center.z).magnitude + sc.radius;
                        break;
                    case CapsuleCollider cc:
                        r += new Vector2(cc.center.x, cc.center.z).magnitude +
                            (cc.direction == 1 ? cc.radius : cc.height * 0.5f);
                        break;
                    case BoxCollider bc:
                        r += new Vector2(Mathf.Abs(bc.center.x) + bc.size.x * 0.5f,
                            Mathf.Abs(bc.center.z) + bc.size.z * 0.5f).magnitude;
                        break;
                    case MeshCollider mc when mc.sharedMesh != null:
                        var b = mc.sharedMesh.bounds;
                        r += new Vector2(Mathf.Abs(b.center.x) + b.extents.x, Mathf.Abs(b.center.z) + b.extents.z)
                            .magnitude;
                        break;
                    default:
                        r += 0.1f;
                        break;
                }
                radius = Mathf.Max(radius, r * scale);
            }
            return radius;
        }

        private static readonly Dictionary<string, float> LifeRadii = new Dictionary<string, float>();

        // The widest a plant's colliders reach over its life: the sapling's, or its grown crop's,
        // which Plant.Grow scales by up to m_maxScale. A sapling whose neighbour grew first into a
        // wider crop loses its room and is destroyed at its own grow time (m_destroyIfCantGrow).
        // Grown trees are left out: this horizontal reach ignores height, and their canopy meshes
        // reach 10 m or more, far above the ground sphere HaveGrowSpace tests.
        private static float LifeRadiusXZ(GameObject prefab, Plant plant)
        {
            if (LifeRadii.TryGetValue(prefab.name, out var r)) return r;
            r = ColliderRadiusXZ(prefab);
            if (plant.m_grownPrefabs != null)
                foreach (var grown in plant.m_grownPrefabs)
                    if (grown != null && grown.GetComponent<TreeBase>() == null)
                        r = Mathf.Max(r, ColliderRadiusXZ(grown) * Mathf.Max(1f, plant.m_maxScale));
            LifeRadii[prefab.name] = r;
            return r;
        }

        private static float MinSpacing(float growRadius, float colliderRadius)
        {
            return Mathf.Ceil((growRadius + colliderRadius + SpacingMargin) * 100f) / 100f;
        }

        private static string Name(Collider c)
        {
            var root = c.transform.root.gameObject.name;
            var i = root.IndexOf("(Clone)", StringComparison.Ordinal);
            return i >= 0 ? root.Substring(0, i) : root;
        }

        // ---- JSON ----

        public static string PlanJson(PlantPlan plan, bool dryRun, string stopped, long elapsedMs, Player p)
        {
            int planted = 0, skipped = 0, pending = 0;
            var states = new ResultState.Counts();
            foreach (var t in plan.Targets)
            {
                states.Add(ResultState.Row(ResultState.Plant, t.Result ?? "not_attempted").State);
                if (t.Result == "planted") planted++;
                else if (t.Result == null || t.Result == "ok") pending++;
                else skipped++;
            }

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"dryRun\":").Append(dryRun ? "true" : "false")
                .Append(",\"piece\":").Append(Json.Str(plan.PieceName))
                .Append(",\"growRadius\":").Append(N(plan.GrowRadius))
                .Append(",\"colliderRadius\":").Append(N(plan.ColliderRadius))
                .Append(",\"minSpacing\":").Append(N(plan.MinSpacing))
                .Append(",\"spacing\":").Append(N(plan.Spacing))
                .Append(",\"rowSpacing\":").Append(N(plan.RowSpacing))
                .Append(",\"requested\":").Append(plan.Targets.Count.ToString(CultureInfo.InvariantCulture));
            if (dryRun)
                sb.Append(",\"okPoints\":").Append(pending.ToString(CultureInfo.InvariantCulture));
            else
                sb.Append(",\"planted\":").Append(planted.ToString(CultureInfo.InvariantCulture))
                    .Append(",\"notAttempted\":").Append(pending.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"skipped\":").Append(skipped.ToString(CultureInfo.InvariantCulture));
            sb.Append(states.Json());
            if (stopped != null) sb.Append(",\"stopped\":").Append(Json.Str(stopped));
            sb.Append(ResultState.StopJson(ResultState.Plant, stopped));
            if (p != null)
            {
                sb.Append(",\"seedsLeft\":").Append(SeedsLeft(p, plan.Piece).ToString(CultureInfo.InvariantCulture));
                sb.Append(",\"toolDurability\":")
                    .Append(plan.Tool.m_shared.m_useDurability ? N(plan.Tool.m_durability) : "null");
            }
            sb.Append(",\"elapsedMs\":").Append(elapsedMs.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"results\":[");
            for (var i = 0; i < plan.Targets.Count; i++)
            {
                var t = plan.Targets[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"x\":").Append(N(t.X)).Append(",\"z\":").Append(N(t.Z))
                    .Append(",\"y\":").Append(float.IsNaN(t.Slope) ? "null" : N(t.Y))
                    .Append(",\"slope\":").Append(N(t.Slope));
                if (t.Row >= 0)
                    sb.Append(",\"row\":").Append(t.Row.ToString(CultureInfo.InvariantCulture))
                        .Append(",\"col\":").Append(t.Col.ToString(CultureInfo.InvariantCulture));
                sb.Append(",\"result\":").Append(Json.Str(t.Result ?? "not_attempted"))
                    .Append(ResultState.RowJson(ResultState.Plant, t.Result ?? "not_attempted",
                        t.Result == "too_close_to_planned" ? plan.MinSpacing : float.NaN));
                if (t.Detail != null) sb.Append(",\"detail\":").Append(Json.Str(t.Detail));
                sb.Append('}');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        // Fewest placements the inventory can pay for across the piece's requirements.
        private static int SeedsLeft(Player p, Piece piece)
        {
            var inv = p.GetInventory();
            var left = int.MaxValue;
            foreach (var req in piece.m_resources)
            {
                if (req.m_resItem == null || req.m_amount <= 0) continue;
                left = Math.Min(left, inv.CountItems(req.m_resItem.m_itemData.m_shared.m_name) / req.m_amount);
            }
            return left == int.MaxValue ? 0 : left;
        }

        /// <summary>Main-thread dry run: resolve and pre-check without moving or placing.</summary>
        public static string DryRun(PlantRequest req)
        {
            return DryRun(req, out _);
        }

        /// <summary>The dry run, with its checked plan (null on error).</summary>
        public static string DryRun(PlantRequest req, out PlantPlan checkedPlan)
        {
            checkedPlan = null;
            var p = Player.m_localPlayer;
            if (p == null) return Json.Error("not in game");
            var err = Resolve(p, req, out var plan);
            if (err != null) return Json.Error(err);
            foreach (var t in plan.Targets)
            {
                if (t.Result != null) continue;
                t.Result = Check(plan, t, out t.Detail) ?? "ok";
            }
            checkedPlan = plan;
            return PlanJson(plan, true, null, 0, p);
        }

        // ---- plant_capacity ----

        /// <summary>
        ///     Main thread: for every plant piece of <paramref name="kind" /> (crops = needs cultivated
        ///     ground) a carried tool offers and whose seed the player carries, how many lattice points of
        ///     the area pass Check. No planting, no movement.
        /// </summary>
        public static string Capacity(string kind, string shape, float size, float x, float z, float angle)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var p = Player.m_localPlayer;
            if (p == null) return Json.Error("not_in_game");
            if (KnownPlantPieces(p).Count == 0) return Json.Error("no_cultivator");
            DefaultAnchor(p, shape, ref x, ref z, ref angle);
            if (shape == "field")
            {
                var g = Ground(x, z);
                if (!g.Ok || !g.Cultivated) return Json.Error("not_on_cultivated");
            }

            var inv = p.GetInventory();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var rows = new List<KeyValuePair<string, string>>(); // name, row JSON
            var areas = new Dictionary<float, SowArea>();        // pieces with the same spacing share the lattice
            foreach (var item in inv.GetAllItems())
            {
                var table = item.m_shared.m_buildPieces;
                if (table == null) continue;
                foreach (var go in table.m_pieces)
                {
                    if (go == null || !seen.Add(go.name)) continue;
                    var piece = go.GetComponent<Piece>();
                    var plant = go.GetComponent<Plant>();
                    if (piece == null || plant == null) continue;
                    var crop = piece.m_cultivatedGroundOnly || plant.m_needCultivatedGround;
                    if (crop != (kind == "crops")) continue;
                    var cost = SeedRequirement(piece);
                    if (cost == null) continue;
                    var seedName = cost.m_resItem.m_itemData.m_shared.m_name;
                    var seeds = inv.CountItems(seedName);
                    if (seeds <= 0) continue;

                    var plan = new PlantPlan
                    {
                        Piece = piece, PieceName = go.name, Plant = plant, Tool = item,
                        GrowRadius = plant.m_growRadius, ColliderRadius = LifeRadiusXZ(go, plant)
                    };
                    plan.MinSpacing = MinSpacing(plan.GrowRadius, plan.ColliderRadius);
                    plan.Spacing = plan.RowSpacing = SowLattice.Spacing(plan.MinSpacing);
                    if (!areas.TryGetValue(plan.Spacing, out var area))
                        areas[plan.Spacing] = area = Area(shape, x, z, angle, size, plan.Spacing);
                    var capacity = 0;
                    foreach (var cell in area.Cells)
                    {
                        var t = new PlantTarget { X = cell.X, Z = cell.Z, Y = cell.Ground.Y, Slope = cell.Ground.NormalY };
                        if (CheckGrounded(plan, t, out _) == null) capacity++;
                    }

                    var name = Localization.instance != null ? Localization.instance.Localize(seedName) : seedName;
                    // What the grown plant gives when picked: Kale and Seed Kale cost the same seed and differ only here.
                    var yieldJson = "";
                    var grown = plant.m_grownPrefabs != null && plant.m_grownPrefabs.Length > 0 ? plant.m_grownPrefabs[0] : null;
                    var pickable = grown != null ? grown.GetComponent<Pickable>() : null;
                    var yieldDrop = pickable != null && pickable.m_itemPrefab != null ? pickable.m_itemPrefab.GetComponent<ItemDrop>() : null;
                    if (yieldDrop != null)
                    {
                        var yieldName = yieldDrop.m_itemData.m_shared.m_name;
                        if (Localization.instance != null) yieldName = Localization.instance.Localize(yieldName);
                        yieldJson = ",\"yieldItem\":" + Json.Str(yieldDrop.gameObject.name) + ",\"yieldName\":" + Json.Str(yieldName);
                    }
                    rows.Add(new KeyValuePair<string, string>(name,
                        "{\"piece\":" + Json.Str(go.name) +
                        ",\"seedItem\":" + Json.Str(cost.m_resItem.gameObject.name) +
                        ",\"name\":" + Json.Str(name) + yieldJson +
                        ",\"seeds\":" + seeds.ToString(CultureInfo.InvariantCulture) +
                        ",\"capacity\":" + capacity.ToString(CultureInfo.InvariantCulture) +
                        ",\"spacing\":" + N(plan.Spacing) + "}"));
                }
            }
            rows.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"kind\":").Append(Json.Str(kind))
                .Append(",\"shape\":").Append(Json.Str(shape))
                .Append(",\"size\":").Append(N(size))
                .Append(",\"center\":{\"x\":").Append(N(x)).Append(",\"z\":").Append(N(z)).Append('}')
                .Append(",\"angle\":").Append(N(angle))
                .Append(",\"elapsedMs\":").Append(clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture))
                .Append(",\"rows\":[");
            for (var i = 0; i < rows.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(rows[i].Value);
            }
            sb.Append("]}");
            return sb.ToString();
        }

        // The item a placement costs (the seed): the first requirement with an amount.
        private static Piece.Requirement SeedRequirement(Piece piece)
        {
            foreach (var req in piece.m_resources)
            {
                if (req.m_resItem != null && req.m_amount > 0) return req;
            }
            return null;
        }

        public static string N(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return "null";
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    ///     The <c>plant</c> job. Each target is placed through the game's own build path:
    ///     the job points the placement ray at the target (prefix on
    ///     <c>Player.PieceRayTest</c>, keeping the reach rule) and presses Attack for one
    ///     frame inside <c>Player.UpdatePlacement</c> (postfix on <c>ZInput.GetButtonDown</c>,
    ///     scoped to that method). The game then runs its normal placement: validation,
    ///     seed cost, stamina, tool durability, farming skill and placement delay.
    /// </summary>
    internal static partial class Actions
    {
        public const int PlantDefaultMsPerTarget = 8000;
        private const float PlantWalkStopDistance = 2f; // walk until this close (XZ) to an out-of-reach target
        private const float PlantMinStandOff = 1.1f;    // closer and the player blocks the ghost (BlockedbyPlayer)
        private const float PlantReachMargin = 0.5f;    // stay this far inside m_maxPlaceDistance
        private const float GhostSnapTolerance = 0.25f; // ghost must land this close (XZ) to the target
        private const int ClickConsumeTimeoutMs = 2000; // Attack never read → input blocked by UI
        private const int PlaceConfirmTimeoutMs = 1500;
        private const int MaxPlaceAttempts = 2;
        private const int StaminaWaitMs = 20000;
        private const int MaxConsecutiveUnreachable = 3;

        private static readonly AccessTools.FieldRef<Player, Player.PlacementStatus> PlacementStatusRef =
            AccessTools.FieldRefAccess<Player, Player.PlacementStatus>("m_placementStatus");
        private static readonly AccessTools.FieldRef<Player, GameObject> PlacementGhostRef =
            AccessTools.FieldRefAccess<Player, GameObject>("m_placementGhost");
        private static readonly AccessTools.FieldRef<Player, float> LastToolUseTimeRef =
            AccessTools.FieldRefAccess<Player, float>("m_lastToolUseTime");
        private static readonly AccessTools.FieldRef<Player, int> PlaceRayMaskRef =
            AccessTools.FieldRefAccess<Player, int>("m_placeRayMask");
        private static readonly AccessTools.FieldRef<Player, int> PlaceWaterRayMaskRef =
            AccessTools.FieldRefAccess<Player, int>("m_placeWaterRayMask");
        private static readonly AccessTools.FieldRef<Player, int> ManualSnapPointRef =
            AccessTools.FieldRefAccess<Player, int>("m_manualSnapPoint");

        // The game's own snap search radius (FindClosestSnapPoints in UpdatePlacementGhost): a
        // targetSnap ray hit this close to the target snap point is taken as aimed at it.
        private const float SnapTargetRayTolerance = 0.5f;

        private enum PlantStep { Resolve, Equip, Next, Walk, Aim, AwaitGhost, Confirm, Rest }

        private sealed class PlantJob : Job
        {
            public override MoveJob NestedWalk => Walk;
            public override bool WatchesInput => true;
            public override bool UsesPlacementHooks => true;
            public PlantRequest Request;
            public PlantPlan Plan;
            public string Error;
            public Player Player;
            public int TimeoutMs;
            public PlantStep Step = PlantStep.Resolve;
            public int Index;
            public MoveJob Walk;
            public long StepSinceMs;
            public int AimFrame;
            public float ToolUseBefore;
            public int Attempts;
            public int Unreachable;
        }

        // Main-thread placement hooks, guarded by Gate.
        private static bool _hasAim;
        private static Vector3 _aim;
        private static Vector3 _aimDir = Vector3.down; // direction the placement ray travels onto _aim
        private static bool _pendingClick, _clickConsumed;
        private static bool _inUpdatePlacement; // main thread only
        private static bool _noSnap; // under Gate: a build job asked to place without snapping
        private static float _yaw = float.NaN; // under Gate: free ghost yaw for a build job; NaN = the game's steps
        private static int _anchorSnap = -1;   // under Gate: the ghost snap point pinned to the aim point; -1 = auto
        private static bool _hasSnapTarget;    // under Gate: _aim is an existing piece's snap point
        private static Vector3 _snapTargetCenter; // under Gate: that piece's position (second ray direction)
        private static Piece _snapTargetPiece;    // under Gate: that piece, the placement hit when no ray reaches the snap point
        private static bool _inPlacementGhost; // main thread only
        private static bool _ghostYawSet, _ghostAnchorSet; // main thread only: what the prefix overrode
        private static int _savedPlaceRotation, _savedManualSnapPoint;
        private static float _savedPlaceRotationDegrees;

        /// <summary>HTTP-thread side: run the planting job and block until it stops.</summary>
        public static string Plant(PlantRequest req)
        {
            var job = new PlantJob { Request = req, TimeoutMs = req.TimeoutMs };
            if (!Begin(job)) return Json.Error("busy");
            if (!Await(job, job.TimeoutMs)) return Json.Error("timed out waiting for the game to tick");
            if (job.Plan == null || (job.Error != null && job.Index == 0))
                return Json.Error(job.Error ?? (job.Stopped == "not_in_game" ? "not in game" : job.Stopped));
            // The job is finished, so its plan is no longer written; seeds and durability are
            // read on the main thread.
            var stopped = job.Error != null ? "error: " + job.Error : job.Stopped;
            var elapsed = job.Clock.ElapsedMilliseconds;
            if (!MainThreadDispatcher.RunBlocking(
                    () => Planting.PlanJson(job.Plan, false, stopped, elapsed, Player.m_localPlayer), 5000,
                    out var body, out var err))
                body = Planting.PlanJson(job.Plan, false, stopped, elapsed, null);
            else if (err != null) return Json.Error(err.Message);
            return body;
        }

        // Caller holds Gate.
        private static void TickPlant(PlantJob job)
        {
            var p = Player.m_localPlayer;
            if (p == null || (job.Player != null && job.Player != p))
            {
                Finish(job, "not_in_game");
                return;
            }
            job.Player = p;
            if (p.IsDead())
            {
                Finish(job, "dead");
                return;
            }
            var now = job.Clock.ElapsedMilliseconds;
            if (now > job.TimeoutMs)
            {
                Finish(job, "timeout");
                return;
            }

            switch (job.Step)
            {
                case PlantStep.Resolve:
                {
                    job.Error = Planting.Resolve(p, job.Request, out job.Plan);
                    if (job.Error != null)
                    {
                        Finish(job, "error");
                        return;
                    }
                    if (!p.IsItemEquiped(job.Plan.Tool)) p.EquipItem(job.Plan.Tool);
                    Enter(job, PlantStep.Equip);
                    return;
                }
                case PlantStep.Equip:
                {
                    if (!p.IsItemEquiped(job.Plan.Tool) || !p.InPlaceMode())
                    {
                        if (now - job.StepSinceMs > 3000) FinishWithError(job, "could not equip the planting tool");
                        return;
                    }
                    if (!p.SetSelectedPiece(job.Plan.Piece))
                    {
                        FinishWithError(job, "'" + job.Plan.Piece.gameObject.name + "' is not unlocked for this character");
                        return;
                    }
                    Enter(job, PlantStep.Next);
                    return;
                }
                case PlantStep.Next:
                {
                    if (job.Index >= job.Plan.Targets.Count)
                    {
                        Finish(job, "completed");
                        return;
                    }
                    var t = job.Plan.Targets[job.Index];
                    if (t.Result != null)
                    {
                        job.Index++;
                        return;
                    }
                    var reason = Planting.Check(job.Plan, t, out t.Detail);
                    if (reason != null)
                    {
                        Skip(job, reason);
                        return;
                    }
                    var target = new Vector3(t.X, t.Y, t.Z);
                    var reach = Reach(p, target);
                    if (reach == 0)
                    {
                        Enter(job, PlantStep.Aim);
                        return;
                    }
                    // Too far: walk toward the target. Too close: step back out of the ghost.
                    var pos = p.transform.position;
                    Vector3 walkTo;
                    float stop;
                    if (reach > 0)
                    {
                        walkTo = target;
                        stop = PlantWalkStopDistance;
                    }
                    else
                    {
                        var away = new Vector3(pos.x - t.X, 0f, pos.z - t.Z);
                        if (away.sqrMagnitude < 1e-4f) away = -p.transform.forward;
                        walkTo = target + away.normalized * PlantWalkStopDistance;
                        stop = 0.3f;
                    }
                    job.Walk = new MoveJob
                    {
                        Target = new Vector3(walkTo.x, 0f, walkTo.z), StopDistance = stop, Run = false,
                        TimeoutMs = 15000, Distance = float.NaN
                    };
                    Enter(job, PlantStep.Walk);
                    return;
                }
                case PlantStep.Walk:
                {
                    TickMove(job.Walk);
                    var stopped = job.Walk.Stopped;
                    if (stopped == null) return;
                    job.Walk = null;
                    if (stopped == "dead" || stopped == "not_in_game")
                    {
                        Finish(job, stopped);
                        return;
                    }
                    var t = job.Plan.Targets[job.Index];
                    if (Reach(p, new Vector3(t.X, t.Y, t.Z)) == 0)
                    {
                        Enter(job, PlantStep.Aim);
                        return;
                    }
                    t.Detail = "walk " + stopped;
                    Skip(job, "unreachable");
                    if (++job.Unreachable >= MaxConsecutiveUnreachable) Finish(job, "stuck");
                    return;
                }
                case PlantStep.Rest:
                {
                    if (p.GetStamina() >= p.GetMaxStamina() * 0.5f)
                        Enter(job, PlantStep.Aim);
                    else if (now - job.StepSinceMs > StaminaWaitMs)
                        Finish(job, "no_stamina");
                    return;
                }
                case PlantStep.Aim:
                {
                    var tool = job.Plan.Tool;
                    if (!p.IsItemEquiped(tool) || !p.InPlaceMode())
                    {
                        FinishWithError(job, "the planting tool was unequipped");
                        return;
                    }
                    if (tool.m_shared.m_useDurability && tool.m_durability <= 0f)
                    {
                        Finish(job, "tool_broken");
                        return;
                    }
                    if (!p.NoCostCheat() && !p.HaveRequirements(job.Plan.Piece, Player.RequirementMode.CanBuild))
                    {
                        Finish(job, "out_of_seeds");
                        return;
                    }
                    if (!p.HaveStamina(tool.m_shared.m_attack.m_attackStamina))
                    {
                        Enter(job, PlantStep.Rest);
                        return;
                    }
                    if (p.GetSelectedPiece() == null ||
                        p.GetSelectedPiece().gameObject.name != job.Plan.Piece.gameObject.name)
                        p.SetSelectedPiece(job.Plan.Piece);

                    var t = job.Plan.Targets[job.Index];
                    var target = new Vector3(t.X, t.Y, t.Z);
                    _aim = target;
                    _hasAim = true;
                    LookToward(p, target, true);
                    job.AimFrame = Time.frameCount;
                    Enter(job, PlantStep.AwaitGhost);
                    return;
                }
                case PlantStep.AwaitGhost:
                {
                    // LateUpdate refreshes the ghost from the aimed ray; give it a full frame,
                    // and wait out the game's placement delay so the click is not swallowed.
                    if (Time.frameCount < job.AimFrame + 2) return;
                    if (Time.time - LastToolUseTimeRef(p) <= p.m_placeDelay + 0.05f) return;

                    var t = job.Plan.Targets[job.Index];
                    var status = PlacementStatusRef(p);
                    if (status != Player.PlacementStatus.Valid)
                    {
                        Skip(job, StatusName(status));
                        return;
                    }
                    var ghost = PlacementGhostRef(p);
                    if (ghost == null)
                    {
                        Skip(job, "no_ghost");
                        return;
                    }
                    var gp = ghost.transform.position;
                    if (new Vector2(gp.x - t.X, gp.z - t.Z).magnitude > GhostSnapTolerance)
                    {
                        t.Detail = Planting.N(gp.x) + "," + Planting.N(gp.z);
                        Skip(job, "snapped_away");
                        return;
                    }
                    job.ToolUseBefore = LastToolUseTimeRef(p);
                    job.Attempts++;
                    _pendingClick = true;
                    _clickConsumed = false;
                    Enter(job, PlantStep.Confirm);
                    return;
                }
                case PlantStep.Confirm:
                {
                    var t = job.Plan.Targets[job.Index];
                    if (LastToolUseTimeRef(p) > job.ToolUseBefore)
                    {
                        t.Result = "planted";
                        job.Index++;
                        job.Attempts = 0;
                        job.Unreachable = 0;
                        Enter(job, PlantStep.Next);
                        return;
                    }
                    var waited = now - job.StepSinceMs;
                    if (!_clickConsumed)
                    {
                        // UpdatePlacement only reads Attack while the player takes input
                        // (no console, inventory, map, chat or piece menu open).
                        if (waited > ClickConsumeTimeoutMs) Finish(job, "input_blocked");
                        return;
                    }
                    if (waited <= PlaceConfirmTimeoutMs) return;
                    if (job.Attempts < MaxPlaceAttempts)
                    {
                        Enter(job, PlantStep.AwaitGhost);
                        return;
                    }
                    Skip(job, "not_placed");
                    t.Detail = StatusName(PlacementStatusRef(p));
                    return;
                }
            }
        }

        private static void Enter(PlantJob job, PlantStep step)
        {
            job.Step = step;
            job.StepSinceMs = job.Clock.ElapsedMilliseconds;
        }

        // Record a per-target failure and move on to the next target.
        private static void Skip(PlantJob job, string result)
        {
            job.Plan.Targets[job.Index].Result = result;
            job.Index++;
            job.Attempts = 0;
            Enter(job, PlantStep.Next);
        }

        private static void FinishWithError(PlantJob job, string error)
        {
            job.Error = error;
            Finish(job, "error");
        }

        // 0 = placeable from here, 1 = too far, -1 = too close (the player would block the ghost).
        private static int Reach(Player p, Vector3 target)
        {
            var pos = p.transform.position;
            var flat = new Vector2(pos.x - target.x, pos.z - target.z).magnitude;
            if (flat < PlantMinStandOff) return -1;
            var eye = p.m_eye != null ? p.m_eye.position : pos;
            return Vector3.Distance(eye, target) < p.m_maxPlaceDistance - PlantReachMargin ? 0 : 1;
        }

        private static string StatusName(Player.PlacementStatus s)
        {
            switch (s)
            {
                case Player.PlacementStatus.NeedCultivated: return "not_cultivated";
                case Player.PlacementStatus.MoreSpace: return "no_space";
                case Player.PlacementStatus.BlockedbyPlayer: return "blocked_by_player";
                case Player.PlacementStatus.PrivateZone: return "private_zone";
                case Player.PlacementStatus.NoBuildZone: return "no_build_zone";
                case Player.PlacementStatus.WrongBiome: return "wrong_biome";
                case Player.PlacementStatus.NoRayHits: return "out_of_reach";
                case Player.PlacementStatus.ExtensionMissingStation: return "missing_station";
                case Player.PlacementStatus.NeedDirt: return "needs_dirt";
                case Player.PlacementStatus.NotInDungeon: return "not_in_dungeon";
                case Player.PlacementStatus.NoTeleportArea: return "no_teleport_area";
                default: return "invalid_placement:" + s;
            }
        }

        private static void ClearPlantHooks()
        {
            _hasAim = false;
            _noSnap = false;
            _yaw = float.NaN;
            _anchorSnap = -1;
            _hasSnapTarget = false;
            _snapTargetPiece = null;
            _aimDir = Vector3.down;
            _pendingClick = false;
            _clickConsumed = false;
        }

        // While a plant job aims, the placement ray comes straight down onto the target
        // instead of out of the camera (a build job may aim it horizontally instead, _aimDir),
        // from 1.5 m before the target for 3 m. Same masks, same collider filter and the same reach
        // limit as the original, so everything downstream (UpdatePlacementGhost's checks and
        // TryPlacePiece) sees an ordinary hit.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Player), "PieceRayTest")]
        private static bool Player_PieceRayTest_Prefix(Player __instance, ref bool __result, out Vector3 point,
            out Vector3 normal, out Piece piece, out Heightmap heightmap, out Collider waterSurface, bool water)
        {
            point = Vector3.zero;
            normal = Vector3.zero;
            piece = null;
            heightmap = null;
            waterSurface = null;
            Vector3 aim, dir, center;
            bool snapTarget;
            Piece snapPiece;
            lock (Gate)
            {
                if (!_hasAim || __instance != Player.m_localPlayer) return true;
                aim = _aim;
                dir = _aimDir;
                snapTarget = _hasSnapTarget;
                center = _snapTargetCenter;
                snapPiece = _snapTargetPiece;
            }

            __result = false;
            var rayHit = PlacementRay(aim, dir, snapTarget, center, PlaceRayMask(__instance, water), null, out var hit);
            // targetSnap with no ray within the snap radius of the snap point (it is enclosed by other
            // pieces, so every ray hits one ~1 m away): the game's own snapping would end the ghost on
            // the snap point, so the point itself is the hit, on the target piece, normal up.
            if (!rayHit && !(snapTarget && snapPiece != null)) return false;

            // targetSnap: the hit lies within the game's snap radius of the snap point; report the
            // snap point itself, as the game's snapping would move the ghost there.
            var at = snapTarget ? aim : hit.point;
            var reach = __instance.m_maxPlaceDistance;
            var ghost = PlacementGhostRef(__instance);
            var ghostPiece = ghost != null ? ghost.GetComponent<Piece>() : null;
            if (ghostPiece != null) reach += ghostPiece.m_extraPlacementDistance;
            if (Vector3.Distance(__instance.m_eye.position, at) >= reach) return false;

            point = at;
            if (!rayHit)
            {
                normal = Vector3.up;
                piece = snapPiece;
                __result = true;
                return false;
            }
            normal = hit.normal;
            piece = hit.collider.GetComponentInParent<Piece>();
            heightmap = hit.collider.GetComponent<Heightmap>();
            waterSurface = hit.collider.gameObject.layer == LayerMask.NameToLayer("Water") ? hit.collider : null;
            __result = true;
            return false;
        }

        /// <summary>The placement ray mask UpdatePlacementGhost uses for a piece (water: m_placeWaterRayMask).</summary>
        internal static int PlaceRayMask(Player p, bool water)
        {
            return water ? PlaceWaterRayMaskRef(p) : PlaceRayMaskRef(p);
        }

        /// <summary>
        ///     The build job's placement ray (the PieceRayTest prefix): along <paramref name="dir" /> from
        ///     1.5 m before the aim point for 3 m, or the targetSnap rays. <paramref name="exclude" />
        ///     (optional): that object's colliders are passed through, as if it were not built. False: no
        ///     usable hit (none, or a rigidbody first).
        /// </summary>
        internal static bool PlacementRay(Vector3 aim, Vector3 dir, bool snapTarget, Vector3 center, int mask,
            GameObject exclude, out RaycastHit hit)
        {
            if (snapTarget) return SnapTargetRay(aim, dir, center, mask, exclude, out hit);
            return FirstHit(aim - dir * 1.5f, dir, 3f, mask, exclude, out hit) && hit.collider && !hit.collider.attachedRigidbody;
        }

        /// <summary>
        ///     The hit along the build job's straight placement ray (from 1.5 m before the aim point for
        ///     3 m) nearest the aim point, passing through <paramref name="exclude" /> (optional) and
        ///     skipping rigidbodies. False: no such hit.
        /// </summary>
        internal static bool NearestPlacementHit(Vector3 aim, Vector3 dir, int mask, GameObject exclude, out RaycastHit best)
        {
            best = default;
            var bestD = float.MaxValue;
            var n = Physics.RaycastNonAlloc(aim - dir * 1.5f, dir, RayHits, 3f, mask);
            for (var i = 0; i < n; i++)
            {
                var h = RayHits[i];
                if (h.collider == null || h.collider.attachedRigidbody) continue;
                if (exclude != null && h.collider.transform.IsChildOf(exclude.transform)) continue;
                var d = Vector3.Distance(h.point, aim);
                if (d >= bestD) continue;
                best = h;
                bestD = d;
            }
            return bestD < float.MaxValue;
        }

        private static readonly RaycastHit[] RayHits = new RaycastHit[64];

        // Physics.Raycast, or with exclude the nearest hit on anything else.
        private static bool FirstHit(Vector3 from, Vector3 dir, float length, int mask, GameObject exclude, out RaycastHit hit)
        {
            if (exclude == null) return Physics.Raycast(from, dir, out hit, length, mask);
            hit = default;
            var found = false;
            var n = Physics.RaycastNonAlloc(from, dir, RayHits, length, mask);
            for (var i = 0; i < n; i++)
            {
                var h = RayHits[i];
                if (h.collider == null || h.collider.transform.IsChildOf(exclude.transform)) continue;
                if (found && h.distance >= hit.distance) continue;
                hit = h;
                found = true;
            }
            return found;
        }

        // targetSnap: the job's ray (down or along face) onto the snap point, else a horizontal ray
        // toward the target piece's position, which reaches a snap point on its side; the hit nearer
        // the snap point wins, and only within SnapTargetRayTolerance of it.
        private static bool SnapTargetRay(Vector3 aim, Vector3 dir, Vector3 center, int mask, GameObject exclude, out RaycastHit best)
        {
            best = default;
            var bestD = float.MaxValue;
            var side = center - aim;
            side.y = 0f;
            var dirs = side.sqrMagnitude > 1e-4f ? new[] { dir, side.normalized } : new[] { dir };
            foreach (var d in dirs)
            {
                if (!FirstHit(aim - d * 1.5f, d, 3f, mask, exclude, out var hit) ||
                    !hit.collider || hit.collider.attachedRigidbody)
                    continue;
                var off = Vector3.Distance(hit.point, aim);
                if (off > SnapTargetRayTolerance || off >= bestD) continue;
                best = hit;
                bestD = off;
            }
            return bestD < float.MaxValue;
        }

        // build yaw / anchorSnap: while a build job aims, UpdatePlacementGhost (LateUpdate's ghost and
        // TryPlacePiece's re-run before PlacePiece reads the ghost transform) computes its rotation
        // Quaternion.Euler(0, m_placeRotationDegrees * m_placeRotation, 0) from yaw * 1, and pins snap
        // point m_manualSnapPoint to the ray hit, so every check after it (snapping, overlap, clipping,
        // ward, no-build) runs on that rotation and position. The player's values are restored after.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Player), "UpdatePlacementGhost")]
        private static void Player_UpdatePlacementGhost_Prefix(Player __instance)
        {
            _ghostYawSet = _ghostAnchorSet = false;
            _inPlacementGhost = __instance == Player.m_localPlayer;
            if (!_inPlacementGhost) return;
            float yaw;
            int anchor;
            lock (Gate)
            {
                if (!_hasAim) return;
                yaw = _yaw;
                anchor = _anchorSnap;
            }
            if (!float.IsNaN(yaw))
            {
                _savedPlaceRotation = PlaceRotationRef(__instance);
                _savedPlaceRotationDegrees = PlaceRotationDegreesRef(__instance);
                PlaceRotationRef(__instance) = 1;
                PlaceRotationDegreesRef(__instance) = yaw;
                _ghostYawSet = true;
            }
            if (anchor >= 0)
            {
                _savedManualSnapPoint = ManualSnapPointRef(__instance);
                ManualSnapPointRef(__instance) = anchor;
                _ghostAnchorSet = true;
            }
        }

        [HarmonyFinalizer]
        [HarmonyPatch(typeof(Player), "UpdatePlacementGhost")]
        private static void Player_UpdatePlacementGhost_Finalizer(Player __instance)
        {
            _inPlacementGhost = false;
            if (_ghostYawSet)
            {
                PlaceRotationRef(__instance) = _savedPlaceRotation;
                PlaceRotationDegreesRef(__instance) = _savedPlaceRotationDegrees;
            }
            if (_ghostAnchorSet) ManualSnapPointRef(__instance) = _savedManualSnapPoint;
            _ghostYawSet = _ghostAnchorSet = false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Player), "UpdatePlacement")]
        private static void Player_UpdatePlacement_Prefix(Player __instance)
        {
            _inUpdatePlacement = __instance == Player.m_localPlayer;
        }

        [HarmonyFinalizer]
        [HarmonyPatch(typeof(Player), "UpdatePlacement")]
        private static void Player_UpdatePlacement_Finalizer()
        {
            _inUpdatePlacement = false;
        }

        // build noSnap: AltPlace reads as held inside UpdatePlacementGhost (LateUpdate's ghost and the
        // re-run in TryPlacePiece), the game's own "place without snapping" key, only while a build job aims.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(ZInput), nameof(ZInput.GetButton))]
        private static void ZInput_GetButton_Postfix(string name, ref bool __result)
        {
            if (__result || !_inPlacementGhost || name != "AltPlace") return;
            lock (Gate)
            {
                if (!_hasAim || !_noSnap) return;
            }
            __result = true;
        }

        // One synthetic Attack press, visible only to the place-click read in UpdatePlacement.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(ZInput), nameof(ZInput.GetButtonDown))]
        private static void ZInput_GetButtonDown_Postfix(string name, ref bool __result)
        {
            if (!_inUpdatePlacement || name != "Attack") return;
            lock (Gate)
            {
                if (!_pendingClick) return;
                _pendingClick = false;
                _clickConsumed = true;
            }
            __result = true;
        }
    }
}

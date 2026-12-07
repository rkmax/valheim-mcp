using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     <c>inspect_pieces</c>, <c>predict_support</c> and <c>predict_removal</c>: read-only views of the
    ///     game's structural support. Placed pieces report what the hammer highlight shows (<c>WearNTear.GetSupport</c>,
    ///     <c>GetSupportColorValue</c>, <c>Highlight</c>'s color) and their snap points in
    ///     <c>Piece.GetSnapPoints</c> order, the order <c>build</c>'s anchorSnap/targetSnap index.
    ///     The prediction is a fresh pass of <c>WearNTear.UpdateSupport</c> (no cached supports) for a
    ///     piece that does not exist: its collider boxes come from the prefab in <c>ZNetScene</c>
    ///     transformed to the requested pose, nothing is instantiated, no ZDO is touched. Its arithmetic is
    ///     <see cref="SupportCascade.Pass" />, which <c>supportedBy</c> and the removal cascade share.
    ///     MUST be called on the main thread.
    /// </summary>
    internal static class PieceInspect
    {
        public const float DefaultRadius = 20f;
        public const float MaxRadius = 50f;
        public const int DefaultLimit = 50;
        public const int MaxLimit = 200;

        // predict_removal bounds: the simulated pieces are the placed pieces within RemovalRadius of a
        // removed one, nearest first, at most RemovalMaxPieces; a piece whose support drops within
        // RemovalEdgeMargin of the farthest simulated distance (the radius, or the last kept piece when
        // the cap cut the pool) may hold pieces outside it, so the result is truncated.
        public const float RemovalRadius = 40f;
        public const int RemovalMaxPieces = 2000;
        public const int RemovalMaxIds = 50;
        public const int RemovalMaxRounds = 1000;
        private const float RemovalEdgeMargin = 8f;

        // WearNTear.s_tempColliders is a Collider[128]: OverlapBoxNonAlloc never returns more.
        private const int OverlapBufferSize = 128;

        private static readonly MethodInfo GetSupportMethod = AccessTools.Method(typeof(WearNTear), "GetSupport");
        private static readonly MethodInfo GetSupportColorValueMethod = AccessTools.Method(typeof(WearNTear), "GetSupportColorValue");
        private static readonly MethodInfo GetMaterialPropertiesMethod = AccessTools.Method(typeof(WearNTear), "GetMaterialProperties");
        private static readonly MethodInfo GetComMethod = AccessTools.Method(typeof(WearNTear), "GetCOM");
        private static readonly MethodInfo FindSupportPointMethod = AccessTools.Method(typeof(WearNTear), "FindSupportPoint");
        private static readonly FieldInfo BoundsField = AccessTools.Field(typeof(WearNTear), "m_bounds");
        private static readonly Type EngineBoundType = AccessTools.Inner(typeof(WearNTear), "BoundData");
        private static readonly FieldInfo BoundPosField = AccessTools.Field(EngineBoundType, "m_pos");
        private static readonly FieldInfo BoundRotField = AccessTools.Field(EngineBoundType, "m_rot");
        private static readonly FieldInfo BoundSizeField = AccessTools.Field(EngineBoundType, "m_size");

        private static readonly Collider[] OverlapBuffer = new Collider[OverlapBufferSize];
        private static int _rayMask;
        private static int _terrainLayer = -1;

        /// <summary>One neighbour that UpdateSupport would weigh.</summary>
        internal sealed class SupportNeighbour
        {
            public WearNTear Piece;
            public float Support;      // its GetSupport()
            public float Distance;     // the "d + 0.1" the losses are multiplied by
            public float Value;        // best support it hands over (horizontal or angled path)
            public Vector3? Point;     // FindSupportPoint result when at or below the COM (+0.05)
        }

        /// <summary>What a prediction found, for callers that need more than the number.</summary>
        internal sealed class SupportPrediction
        {
            public string Error;       // null on success
            public string Material;
            public float MaxSupport, MinSupport, HorizontalLoss, VerticalLoss;
            public bool NoSupportWear; // false: the game never breaks this piece for lack of support
            public string Source;      // terrain | static | neighbours | bridge | none
            public string StaticName;  // the non-piece collider that grounded it (source static)
            public bool OutsideActiveArea;
            public readonly List<SupportNeighbour> Neighbours = new List<SupportNeighbour>();
            public WearNTear BridgeA, BridgeB;
            public bool WouldStand;
            // The pass itself: geometry, the neighbour table its contacts index, and what it gave.
            public readonly SupportGeometry Geometry = new SupportGeometry();
            public readonly List<WearNTear> Pieces = new List<WearNTear>();
            public readonly List<Vector3?> ContactPoints = new List<Vector3?>(); // per contact, when Below
            public float[] ContactValues;
            public int BridgeL = -1, BridgeM = -1;
        }

        // ---- predict_support ----

        /// <summary>Predicted support of <paramref name="prefab" /> placed at pos/rot, or NaN on error.</summary>
        internal static float PredictSupport(string prefab, Vector3 pos, Quaternion rot)
        {
            return PredictSupport(prefab, pos, rot, null, out _);
        }

        /// <summary>
        ///     Mirrors one uncached pass of <c>WearNTear.UpdateSupport</c> for a piece that is not placed.
        ///     <paramref name="exclude" /> (optional) is a placed piece whose colliders are ignored, as the
        ///     game ignores the piece's own colliders; use it to re-predict a piece where it stands.
        ///     Returns the support, or NaN with <c>info.Error</c> set.
        /// </summary>
        internal static float PredictSupport(string prefab, Vector3 pos, Quaternion rot, GameObject exclude,
            out SupportPrediction info)
        {
            info = new SupportPrediction();
            var err = PrefabOf(prefab, out var go, out var wnt);
            if (err != null) return Fail(info, err);
            return PassAt(info, wnt, Bounds(go, wnt, pos, rot), pos, rot, exclude);
        }

        /// <summary>
        ///     One uncached pass for a placed piece where it stands, over the boxes the engine overlaps for
        ///     it (<see cref="InstanceBounds" />), not its prefab's: an instance can differ from its prefab
        ///     (<c>ItemDrop.MakePiece</c> destroys the item's Rigidbody, so its collider starts to count).
        /// </summary>
        internal static float PlacedSupport(WearNTear w, out SupportPrediction info)
        {
            info = new SupportPrediction();
            var t = w.transform;
            return PassAt(info, w, InstanceBounds(w), t.position, t.rotation, w.gameObject);
        }

        private static float PassAt(SupportPrediction info, WearNTear wnt, List<BoundData> bounds, Vector3 pos, Quaternion rot,
            GameObject exclude)
        {
            var local = new Dictionary<WearNTear, int>();
            var pieces = info.Pieces;
            Gather(wnt, bounds, pos, rot, exclude, info, other =>
            {
                if (!local.TryGetValue(other, out var k))
                {
                    k = pieces.Count;
                    local.Add(other, k);
                    pieces.Add(other);
                }
                return k;
            });

            var supports = new float[pieces.Count];
            for (var k = 0; k < pieces.Count; k++) supports[k] = SupportOf(pieces[k]);
            var g = info.Geometry;
            info.ContactValues = new float[g.Contacts.Count];
            var support = SupportCascade.Pass(g, supports, info.ContactValues, out info.BridgeL, out info.BridgeM);

            for (var i = 0; i < g.Contacts.Count; i++)
            {
                var c = g.Contacts[i];
                var other = pieces[c.Piece];
                var value = info.ContactValues[i];
                var below = info.ContactPoints[i];
                var nb = info.Neighbours.Find(x => x.Piece == other);
                if (nb == null)
                    info.Neighbours.Add(new SupportNeighbour { Piece = other, Support = supports[c.Piece], Distance = c.Distance, Value = value, Point = below });
                else if (value > nb.Value)
                {
                    nb.Distance = c.Distance;
                    nb.Value = value;
                    if (below.HasValue) nb.Point = below;
                }
                else if (!nb.Point.HasValue && below.HasValue) nb.Point = below;
            }
            if (info.Source == null)
            {
                if (info.BridgeL >= 0)
                {
                    info.Source = "bridge";
                    info.BridgeA = pieces[g.Contacts[info.BridgeL].Piece];
                    info.BridgeB = pieces[g.Contacts[info.BridgeM].Piece];
                }
                else info.Source = support > 0f ? "neighbours" : "none";
            }
            return Finish(info, support);
        }

        private static string PrefabOf(string prefab, out GameObject go, out WearNTear wnt)
        {
            go = null;
            wnt = null;
            var scene = ZNetScene.instance;
            if (scene == null) return "not in game";
            go = scene.GetPrefab(prefab);
            if (go == null) return "unknown prefab '" + prefab + "'";
            wnt = go.GetComponent<WearNTear>();
            if (wnt == null) return prefab + " has no WearNTear: it takes no structural support";
            return null;
        }

        /// <summary>
        ///     The geometry of one uncached <c>WearNTear.UpdateSupport</c> pass for <paramref name="wnt" />
        ///     at pos/rot overlapping <paramref name="bounds" />: the material constants, ground, and every
        ///     contact in the game's visit order, each neighbour named by <paramref name="indexOf" />. The support arithmetic is
        ///     <see cref="SupportCascade.Pass" />. Fills <c>info</c>'s geometry, contact points, material,
        ///     source (terrain | static, else null) and static name.
        /// </summary>
        private static void Gather(WearNTear wnt, List<BoundData> bounds, Vector3 pos, Quaternion rot, GameObject exclude,
            SupportPrediction info, Func<WearNTear, int> indexOf)
        {
            var g = info.Geometry;
            MaterialProperties(wnt, out info.MaxSupport, out info.MinSupport, out info.HorizontalLoss, out info.VerticalLoss);
            g.MaxSupport = info.MaxSupport;
            g.MinSupport = info.MinSupport;
            g.HorizontalLoss = info.HorizontalLoss;
            g.VerticalLoss = info.VerticalLoss;
            info.Material = wnt.m_materialType.ToString();
            info.NoSupportWear = wnt.m_noSupportWear;
            // UpdateWear writes max support instead of running UpdateSupport outside the active area.
            info.OutsideActiveArea = ZNetScene.instance.OutsideActiveArea(pos);

            var ownColliders = exclude != null ? new HashSet<Collider>(exclude.GetComponentsInChildren<Collider>(true)) : null;
            if (_rayMask == 0) _rayMask = LayerMask.GetMask("piece", "Default", "static_solid", "Default_small", "terrain");
            if (_terrainLayer < 0) _terrainLayer = LayerMask.NameToLayer("terrain");

            var com = pos + rot * wnt.m_comOffset; // GetCOM
            var points = new List<Vector3>();
            var pointContacts = new List<int>();
            var ground = false;

            foreach (var bound in bounds)
            {
                var n = Physics.OverlapBoxNonAlloc(bound.Pos, bound.Size, OverlapBuffer, bound.Rot, _rayMask);
                for (var k = 0; k < n; k++)
                {
                    var c = OverlapBuffer[k];
                    if (c.attachedRigidbody != null || c.isTrigger || (ownColliders != null && ownColliders.Contains(c))) continue;
                    if (c.gameObject.layer == _terrainLayer)
                    {
                        ground = true;
                        continue;
                    }
                    var other = c.GetComponentInParent<WearNTear>();
                    if (other == null)
                    {
                        // WearNTear.UpdateSupport: a solid collider with no WearNTear gives max support at once
                        info.Source = "static";
                        info.StaticName = c.gameObject.name;
                        g.Grounded = true;
                        return;
                    }
                    if (!other.m_supports) continue;
                    var otherCom = (Vector3)GetComMethod.Invoke(other, null);
                    var d = Vector3.Distance(com, otherCom) + 0.1f;
                    var dPos = Vector3.Distance(com, other.transform.position) + 0.1f;
                    if (dPos < d && !wnt.m_forceCorrectCOMCalculation) d = dPos;
                    var contact = new SupportContact { Piece = indexOf(other), Distance = d };
                    var point = (Vector3)FindSupportPointMethod.Invoke(null, new object[] { com, other, c });
                    Vector3? below = null;
                    if (point.y < com.y + 0.05f)
                    {
                        var dir = (point - com).normalized;
                        if (dir.y < 0f)
                        {
                            var t = Mathf.Acos(1f - Mathf.Abs(dir.y)) / (Mathf.PI / 2f);
                            contact.AngledLoss = Mathf.Lerp(info.HorizontalLoss, info.VerticalLoss, t);
                        }
                        contact.Below = true;
                        points.Add(point);
                        pointContacts.Add(g.Contacts.Count);
                        below = point;
                    }
                    g.Contacts.Add(contact);
                    info.ContactPoints.Add(below);
                }
            }

            if (ground)
            {
                info.Source = "terrain";
                g.Grounded = true;
                return;
            }
            // Two support points at least 100 degrees apart around the COM (seen from above)
            // carry the average of their vertical values: the game's bridge rule.
            for (var l = 0; l < points.Count - 1; l++)
            {
                var a = points[l] - com;
                a.y = 0f;
                for (var m = l + 1; m < points.Count; m++)
                {
                    var b = points[m] - com;
                    b.y = 0f;
                    if (Vector3.Angle(a, b) >= 100f)
                    {
                        g.Opposite.Add(pointContacts[l]);
                        g.Opposite.Add(pointContacts[m]);
                    }
                }
            }
        }

        private static float Finish(SupportPrediction info, float support)
        {
            info.WouldStand = !info.NoSupportWear || support >= info.MinSupport;
            return support;
        }

        private static float Fail(SupportPrediction info, string error)
        {
            info.Error = error;
            return float.NaN;
        }

        private struct BoundData
        {
            public Vector3 Pos;
            public Quaternion Rot;
            public Vector3 Size;
        }

        // WearNTear.SetupColliders for an instance of the prefab at pos/rot, computed from the
        // prefab's own hierarchy. Box colliders use the game's transform math (it includes them
        // even when disabled or inactive); any other collider uses Collider.bounds, the world AABB,
        // which is empty for a disabled or inactive collider, so those are skipped. Active state is
        // what Awake leaves on a full-health piece: m_new on, m_worn/m_broken off (SetHealthVisual).
        private static List<BoundData> Bounds(GameObject prefab, WearNTear wnt, Vector3 pos, Quaternion rot)
        {
            var list = new List<BoundData>();
            var root = prefab.transform;
            var toWorld = Matrix4x4.TRS(pos, rot, root.localScale) * root.worldToLocalMatrix;
            var dRot = rot * Quaternion.Inverse(root.rotation);
            foreach (var c in prefab.GetComponentsInChildren<Collider>(true))
            {
                if (c.isTrigger || HasRigidbody(c.transform, root)) continue;
                var tr = c.transform;
                var m = toWorld * tr.localToWorldMatrix;
                BoundData b;
                if (c is BoxCollider box)
                {
                    b.Rot = dRot * tr.rotation;
                    b.Pos = m.MultiplyPoint3x4(box.center);
                    var ls = tr.lossyScale;
                    b.Size = new Vector3(ls.x * box.size.x, ls.y * box.size.y, ls.z * box.size.z);
                }
                else
                {
                    if (!c.enabled || !ActiveAfterAwake(tr, root, wnt)) continue;
                    if (!WorldAabb(c, m, out var aabb)) continue;
                    b.Rot = Quaternion.identity;
                    b.Pos = aabb.center;
                    b.Size = aabb.size;
                }
                b.Size.x += 0.3f;
                b.Size.y += 0.3f;
                b.Size.z += 0.3f;
                b.Size *= 0.5f;
                list.Add(b);
            }
            return list;
        }

        // The boxes WearNTear.UpdateSupport overlaps for a placed piece: its m_bounds, which
        // WearNTear.SetupColliders fills from the instance's colliders on its first pass and keeps; before
        // that pass (another peer owns it, or it loaded under 30 s ago) the same computation now.
        private static List<BoundData> InstanceBounds(WearNTear w)
        {
            var list = new List<BoundData>();
            if (BoundsField.GetValue(w) is System.Collections.IList cached)
            {
                foreach (var o in cached)
                    list.Add(new BoundData
                    {
                        Pos = (Vector3)BoundPosField.GetValue(o), Rot = (Quaternion)BoundRotField.GetValue(o),
                        Size = (Vector3)BoundSizeField.GetValue(o)
                    });
                return list;
            }
            foreach (var c in w.GetComponentsInChildren<Collider>(true))
            {
                // WearNTear.SetupColliders: no triggers, nothing on a Rigidbody
                if (c.isTrigger || c.attachedRigidbody != null) continue;
                BoundData b;
                if (c is BoxCollider box)
                {
                    var tr = box.transform;
                    b.Rot = tr.rotation;
                    b.Pos = tr.position + tr.TransformVector(box.center);
                    var ls = tr.lossyScale;
                    b.Size = new Vector3(ls.x * box.size.x, ls.y * box.size.y, ls.z * box.size.z);
                }
                else
                {
                    var aabb = c.bounds;
                    b.Rot = Quaternion.identity;
                    b.Pos = aabb.center;
                    b.Size = aabb.size;
                }
                b.Size.x += 0.3f;
                b.Size.y += 0.3f;
                b.Size.z += 0.3f;
                b.Size *= 0.5f;
                list.Add(b);
            }
            return list;
        }

        private static bool HasRigidbody(Transform t, Transform root)
        {
            for (; t != null; t = t == root ? null : t.parent)
                if (t.GetComponent<Rigidbody>() != null) return true;
            return false;
        }

        private static bool ActiveAfterAwake(Transform t, Transform root, WearNTear wnt)
        {
            var visuals = wnt.m_worn != null || wnt.m_broken != null || wnt.m_new != null;
            for (; t != null; t = t == root ? null : t.parent)
            {
                var g = t.gameObject;
                bool active;
                if (visuals && g == wnt.m_new) active = true;
                else if (visuals && (g == wnt.m_worn || g == wnt.m_broken)) active = false;
                else active = g.activeSelf;
                if (!active) return false;
            }
            return true;
        }

        // The world AABB PhysX reports as Collider.bounds: sphere and capsule exactly, meshes as the
        // local mesh bounds transformed (what PhysX does for triangle and non-tight convex meshes).
        private static bool WorldAabb(Collider c, Matrix4x4 m, out Bounds aabb)
        {
            aabb = default;
            var s = c.transform.lossyScale;
            var abs = new Vector3(Mathf.Abs(s.x), Mathf.Abs(s.y), Mathf.Abs(s.z));
            switch (c)
            {
                case SphereCollider sph:
                {
                    var r = sph.radius * Mathf.Max(abs.x, Mathf.Max(abs.y, abs.z));
                    aabb = new Bounds(m.MultiplyPoint3x4(sph.center), Vector3.one * (2f * r));
                    return true;
                }
                case CapsuleCollider cap:
                {
                    var axis = cap.direction == 0 ? Vector3.right : cap.direction == 1 ? Vector3.up : Vector3.forward;
                    var axisScale = cap.direction == 0 ? abs.x : cap.direction == 1 ? abs.y : abs.z;
                    var radScale = cap.direction == 0 ? Mathf.Max(abs.y, abs.z) : cap.direction == 1 ? Mathf.Max(abs.x, abs.z) : Mathf.Max(abs.x, abs.y);
                    var r = cap.radius * radScale;
                    var half = Mathf.Max(cap.height * axisScale * 0.5f - r, 0f);
                    var center = m.MultiplyPoint3x4(cap.center);
                    var dir = m.MultiplyVector(axis).normalized * half;
                    aabb = new Bounds(center + dir, Vector3.one * (2f * r));
                    aabb.Encapsulate(new Bounds(center - dir, Vector3.one * (2f * r)));
                    return true;
                }
                case MeshCollider mc when mc.sharedMesh != null:
                {
                    var lb = mc.sharedMesh.bounds;
                    aabb = new Bounds(m.MultiplyPoint3x4(lb.center), Vector3.zero);
                    for (var i = 0; i < 8; i++)
                    {
                        var corner = lb.center + Vector3.Scale(lb.extents,
                            new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
                        aabb.Encapsulate(m.MultiplyPoint3x4(corner));
                    }
                    return true;
                }
                default:
                    return false;
            }
        }

        // ---- reads of placed pieces ----

        private static float SupportOf(WearNTear w)
        {
            return (float)GetSupportMethod.Invoke(w, null);
        }

        private static void MaterialProperties(WearNTear w, out float max, out float min, out float hLoss, out float vLoss)
        {
            var a = new object[] { 0f, 0f, 0f, 0f };
            GetMaterialPropertiesMethod.Invoke(w, a);
            max = (float)a[0];
            min = (float)a[1];
            hLoss = (float)a[2];
            vLoss = (float)a[3];
        }

        // WearNTear.Highlight's color for a support color value (-1 = full support).
        // The DeepNorth heavy-snow blink to blue is not reproduced.
        private static Color HighlightColor(float v)
        {
            var color = new Color(0.6f, 0.8f, 1f);
            if (v >= 0f)
            {
                color = Color.Lerp(new Color(1f, 0f, 0f), new Color(0f, 1f, 0f), v);
                Color.RGBToHSV(color, out var h, out _, out _);
                color = Color.HSVToRGB(h, Mathf.Lerp(1f, 0.5f, v), Mathf.Lerp(1.2f, 0.9f, v));
            }
            return color;
        }

        // The game's gradient is continuous (red -> green); the tier names its hue: blue at full
        // support, then red < 15 deg, orange < 45, yellow < 75, green above.
        private static string Tier(float v, Color c)
        {
            if (v < 0f) return "blue";
            Color.RGBToHSV(c, out var h, out _, out _);
            var deg = h * 360f;
            return deg < 15f ? "red" : deg < 45f ? "orange" : deg < 75f ? "yellow" : "green";
        }

        private static string Hex(Color c)
        {
            return "#" + ColorUtility.ToHtmlStringRGB(c).ToLowerInvariant();
        }

        // ---- inspect_pieces ----

        public static string Inspect(float? x, float? y, float? z, float radius, string nameFilter, int limit)
        {
            var p = Player.m_localPlayer;
            if (p == null) return Json.Error("not in game");
            var pp = p.transform.position;
            var center = new Vector3(x ?? pp.x, y ?? pp.y, z ?? pp.z);
            var pieces = new List<Piece>();
            Piece.GetAllPiecesInRadius(center, radius, pieces);
            var found = new List<KeyValuePair<float, Piece>>();
            foreach (var pc in pieces)
            {
                if (pc == null) continue;
                if (IdOf(pc) == null) continue;
                if (nameFilter != null && Utils.GetPrefabName(pc.gameObject).IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                found.Add(new KeyValuePair<float, Piece>(Vector3.Distance(center, pc.transform.position), pc));
            }
            found.Sort((a, b) => a.Key.CompareTo(b.Key));

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"center\":").Append(Containers.Vec(center))
                .Append(",\"radius\":").Append(Containers.N(radius))
                .Append(",\"count\":").Append(Containers.N(Math.Min(found.Count, limit)))
                .Append(",\"truncated\":").Append(found.Count > limit ? "true" : "false")
                .Append(",\"pieces\":[");
            var snaps = new List<Transform>();
            for (var i = 0; i < found.Count && i < limit; i++)
            {
                if (i > 0) sb.Append(',');
                var pc = found[i].Value;
                AppendPiece(sb, pc, found[i].Key, snaps);
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private static void AppendPiece(StringBuilder sb, Piece pc, float dist, List<Transform> snaps)
        {
            var t = pc.transform;
            var q = t.rotation;
            sb.Append("{\"id\":").Append(Json.Str(IdOf(pc)))
                .Append(",\"prefab\":").Append(Json.Str(Utils.GetPrefabName(pc.gameObject)))
                .Append(",\"distance\":").Append(Containers.N(dist))
                .Append(",\"position\":").Append(Exact(t.position))
                .Append(",\"yaw\":").Append(F(q.eulerAngles.y))
                .Append(",\"rotation\":{\"x\":").Append(F(q.x)).Append(",\"y\":").Append(F(q.y))
                .Append(",\"z\":").Append(F(q.z)).Append(",\"w\":").Append(F(q.w)).Append('}');
            var w = pc.GetComponent<WearNTear>();
            if (w != null)
            {
                MaterialProperties(w, out var max, out var min, out _, out _);
                var v = (float)GetSupportColorValueMethod.Invoke(w, null);
                var color = HighlightColor(v);
                sb.Append(",\"material\":").Append(Json.Str(w.m_materialType.ToString()))
                    .Append(",\"support\":").Append(Containers.N(SupportOf(w)))
                    .Append(",\"maxSupport\":").Append(Containers.N(max))
                    .Append(",\"minSupport\":").Append(Containers.N(min))
                    .Append(",\"supportColor\":{\"tier\":").Append(Json.Str(Tier(v, color)))
                    .Append(",\"value\":").Append(Containers.N(v))
                    .Append(",\"rgb\":").Append(Json.Str(Hex(color))).Append('}')
                    .Append(",\"supports\":").Append(w.m_supports ? "true" : "false")
                    .Append(",\"noSupportWear\":").Append(w.m_noSupportWear ? "true" : "false")
                    .Append(",\"supportedBy\":").Append(SupportedByJson(w))
                    .Append(",\"health\":").Append(Containers.N(w.GetHealthPercentage() * w.m_health))
                    .Append(",\"maxHealth\":").Append(Containers.N(w.m_health));
            }
            snaps.Clear();
            pc.GetSnapPoints(snaps);
            sb.Append(",\"snapPoints\":[");
            for (var s = 0; s < snaps.Count; s++)
            {
                if (s > 0) sb.Append(',');
                sb.Append("{\"index\":").Append(Containers.N(s))
                    .Append(",\"name\":").Append(Json.Str(snaps[s].name))
                    .Append(",\"position\":").Append(Exact(snaps[s].position)).Append('}');
            }
            sb.Append("]}");
        }

        // Positions to 4 decimals (0.1 mm): Containers.N's 3 decimals lose the precision targetSnap needs.
        private static string F(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return "null";
            return v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
        }

        private static string Exact(Vector3 v)
        {
            return "{\"x\":" + F(v.x) + ",\"y\":" + F(v.y) + ",\"z\":" + F(v.z) + "}";
        }

        // ---- predict_support tool ----

        public static string Predict(string prefab, Vector3 pos, float yaw, string excludeId)
        {
            var p = Player.m_localPlayer;
            if (p == null) return Json.Error("not in game");
            GameObject exclude = null;
            if (excludeId != null)
            {
                var err = Interaction.Resolve<WearNTear>(p, excludeId, null, out exclude);
                if (err != null) return err;
            }
            var rot = Quaternion.Euler(0f, yaw, 0f);
            var support = PredictSupport(prefab, pos, rot, exclude, out var info);
            if (info.Error != null) return Json.Error(info.Error);

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"piece\":").Append(Json.Str(prefab))
                .Append(",\"position\":").Append(Exact(pos))
                .Append(",\"yaw\":").Append(F(yaw))
                .Append(",\"material\":").Append(Json.Str(info.Material))
                .Append(",\"support\":").Append(Containers.N(support))
                .Append(",\"maxSupport\":").Append(Containers.N(info.MaxSupport))
                .Append(",\"minSupport\":").Append(Containers.N(info.MinSupport))
                .Append(",\"wouldStand\":").Append(info.WouldStand ? "true" : "false")
                .Append(",\"noSupportWear\":").Append(info.NoSupportWear ? "true" : "false")
                .Append(",\"source\":").Append(Json.Str(info.Source));
            var v = support >= info.MaxSupport
                ? -1f
                : Mathf.Clamp01((support - info.MinSupport) / (info.MaxSupport * 0.5f - info.MinSupport)); // GetSupportColorValue
            sb.Append(",\"supportColor\":{\"tier\":").Append(Json.Str(Tier(v, HighlightColor(v))))
                .Append(",\"value\":").Append(Containers.N(v)).Append('}');
            if (info.StaticName != null) sb.Append(",\"static\":").Append(Json.Str(info.StaticName));
            if (info.OutsideActiveArea) sb.Append(",\"outsideActiveArea\":true");
            if (info.BridgeA != null)
                sb.Append(",\"bridge\":[").Append(Json.Str(IdOf(info.BridgeA))).Append(',')
                    .Append(Json.Str(IdOf(info.BridgeB))).Append(']');
            sb.Append(",\"neighbours\":[");
            for (var i = 0; i < info.Neighbours.Count; i++)
            {
                var nb = info.Neighbours[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":").Append(Json.Str(IdOf(nb.Piece)))
                    .Append(",\"prefab\":").Append(Json.Str(Utils.GetPrefabName(nb.Piece.gameObject)))
                    .Append(",\"position\":").Append(Exact(nb.Piece.transform.position))
                    .Append(",\"support\":").Append(Containers.N(nb.Support))
                    .Append(",\"distance\":").Append(Containers.N(nb.Distance))
                    .Append(",\"gives\":").Append(Containers.N(Mathf.Min(nb.Value, info.MaxSupport)))
                    .Append(",\"below\":").Append(nb.Point.HasValue ? "true" : "false");
                if (nb.Point.HasValue) sb.Append(",\"supportPoint\":").Append(Exact(nb.Point.Value));
                sb.Append('}');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        // ---- supportedBy ----

        // The neighbours a fresh pass of the piece where it stands takes its support from, against the
        // live support of its neighbours: ["ground"] for terrain or a non-piece collider, [] when nothing
        // gives it support, null when the game runs no support pass for it (SupportCascade.RunsSupportPass:
        // a disabled WearNTear such as an item lying in the world, noSupportWear false, or outside the
        // active area) or when the pass finds nothing while the game holds it up (a reason the rule
        // does not model).
        private static string SupportedByJson(WearNTear w)
        {
            var t = w.transform;
            if (!SupportCascade.RunsSupportPass(w.enabled, w.m_noSupportWear, ZNetScene.instance.OutsideActiveArea(t.position)))
                return "null";
            var support = PlacedSupport(w, out var info);
            var taken = new List<int>();
            SupportCascade.TakenFrom(info.Geometry, support, info.ContactValues, info.BridgeL, info.BridgeM, taken);
            // WearNTear.HaveSupport: m_support >= GetMinSupport(); the game holds it, so [] would be false
            if (taken.Count == 0 && SupportOf(w) >= info.MinSupport) return "null";
            var sb = new StringBuilder("[");
            for (var i = 0; i < taken.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(Json.Str(taken[i] == SupportCascade.Ground ? "ground" : IdOf(info.Pieces[taken[i]])));
            }
            return sb.Append(']').ToString();
        }

        // ---- predict_removal ----

        /// <summary>
        ///     <c>predict_removal</c>: which pieces would fall if the pieces <c>ids</c> were removed, by
        ///     repeating the pass <c>predict_support</c> uses (<see cref="SupportCascade.Run" />) over the
        ///     placed pieces around them until nothing changes. Reads only; nothing is removed.
        ///     MUST be called on the main thread.
        /// </summary>
        public static string PredictRemoval(Dictionary<string, object> args)
        {
            var p = Player.m_localPlayer;
            var scene = ZNetScene.instance;
            if (p == null || scene == null) return Json.Error("not in game");
            if (args == null || !(args.TryGetValue("ids", out var io) && io is List<object> ids) || ids.Count == 0)
                return Json.Error("'ids' must be a non-empty array of piece ids (from inspect_pieces)");
            if (ids.Count > RemovalMaxIds) return Json.Error("at most " + RemovalMaxIds + " ids");
            var removed = new List<WearNTear>();
            foreach (var o in ids)
            {
                if (!(o is string id) || id.Length == 0) return Json.Error("'ids' must hold piece id strings (from inspect_pieces)");
                var err = Interaction.Resolve<WearNTear>(p, id, null, out var go);
                if (err != null) return err;
                var rw = go.GetComponent<WearNTear>();
                if (rw == null) return Json.Error(id + " is not a building piece (no WearNTear)");
                if (!removed.Contains(rw)) removed.Add(rw);
            }

            var dist = new Dictionary<WearNTear, float>();
            var near = new List<Piece>();
            foreach (var rw in removed)
            {
                near.Clear();
                Piece.GetAllPiecesInRadius(rw.transform.position, RemovalRadius, near);
                foreach (var pc in near)
                {
                    var w = pc != null ? pc.GetComponent<WearNTear>() : null;
                    if (w == null) continue;
                    var d = Vector3.Distance(pc.transform.position, rw.transform.position);
                    if (!dist.TryGetValue(w, out var old) || d < old) dist[w] = d;
                }
            }
            foreach (var rw in removed) dist[rw] = 0f;
            var pool = new List<KeyValuePair<WearNTear, float>>(dist);
            pool.Sort((a, b) => a.Value.CompareTo(b.Value));
            var cut = pool.Count > RemovalMaxPieces;
            if (cut) pool.RemoveRange(RemovalMaxPieces, pool.Count - RemovalMaxPieces);

            var nodes = new List<WearNTear>();
            var index = new Dictionary<WearNTear, int>();
            Func<WearNTear, int> indexOf = w =>
            {
                if (!index.TryGetValue(w, out var k))
                {
                    k = nodes.Count;
                    index.Add(w, k);
                    nodes.Add(w);
                }
                return k;
            };
            foreach (var kv in pool) indexOf(kv.Key);
            var poolCount = nodes.Count;
            var removedSet = new HashSet<WearNTear>(removed);
            var geometry = new List<SupportGeometry>();
            for (var i = 0; i < poolCount; i++)
            {
                var w = nodes[i];
                var t = w.transform;
                if (removedSet.Contains(w) || !SupportCascade.RunsSupportPass(w.enabled, w.m_noSupportWear, scene.OutsideActiveArea(t.position)))
                {
                    geometry.Add(null);
                    continue;
                }
                var info = new SupportPrediction();
                Gather(w, InstanceBounds(w), t.position, t.rotation, w.gameObject, info, indexOf);
                geometry.Add(info.Geometry);
            }
            // Neighbours outside the pool keep their live support.
            while (geometry.Count < nodes.Count) geometry.Add(null);

            // WearNTear.UpdateWear: ApplyDamage only when the piece can be removed and NoBuildingFall is off
            var noFall = ZoneSystem.instance.GetGlobalKey(GlobalKeys.NoBuildingFall);
            var start = new float[nodes.Count];
            var isRemoved = new bool[nodes.Count];
            var canFall = new bool[nodes.Count];
            for (var i = 0; i < nodes.Count; i++)
            {
                var w = nodes[i];
                start[i] = SupportOf(w);
                isRemoved[i] = removedSet.Contains(w);
                var pc = w.GetComponent<Piece>();
                canFall[i] = !noFall && geometry[i] != null && (pc == null || pc.CanBeRemoved());
            }
            // A piece whose pass over live neighbours disagrees with its live support is held at it, and
            // only pieces the removal reached (against the same pins with nothing removed) are listed or
            // mark truncation.
            var res = SupportCascade.Predict(geometry, start, isRemoved, canFall, RemovalMaxRounds, poolCount);
            var poolDistance = new float[poolCount];
            for (var i = 0; i < poolCount; i++) poolDistance[i] = pool[i].Value;
            var truncated = SupportCascade.Truncated(res, poolDistance, cut, RemovalRadius, RemovalEdgeMargin);

            var fallen = new List<int>();
            for (var i = 0; i < poolCount; i++)
                if (res.Round[i] > 0 && res.Reached[i]) fallen.Add(i);
            fallen.Sort((a, b) => res.Round[a] != res.Round[b] ? res.Round[a].CompareTo(res.Round[b]) : pool[a].Value.CompareTo(pool[b].Value));

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"removed\":[");
            for (var i = 0; i < removed.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(Json.Str(IdOf(removed[i])));
            }
            sb.Append("],\"wouldFall\":[");
            for (var j = 0; j < fallen.Count; j++)
            {
                var i = fallen[j];
                var w = nodes[i];
                if (j > 0) sb.Append(',');
                sb.Append("{\"id\":").Append(Json.Str(IdOf(w)))
                    .Append(",\"prefab\":").Append(Json.Str(Utils.GetPrefabName(w.gameObject)))
                    .Append(",\"position\":").Append(Exact(w.transform.position))
                    .Append(",\"support\":").Append(Containers.N(res.FellAt[i]))
                    .Append(",\"minSupport\":").Append(Containers.N(geometry[i].MinSupport))
                    .Append(",\"round\":").Append(Containers.N(res.Round[i])).Append('}');
            }
            sb.Append("],\"count\":").Append(Containers.N(fallen.Count))
                .Append(",\"truncated\":").Append(truncated ? "true" : "false")
                .Append(",\"pinned\":").Append(Containers.N(res.PinnedCount)).Append('}');
            return sb.ToString();
        }

        private static string IdOf(Component w)
        {
            var nv = w.GetComponent<ZNetView>();
            var zdo = nv != null ? nv.GetZDO() : null;
            return zdo != null ? Containers.Id(zdo) : null;
        }
    }
}

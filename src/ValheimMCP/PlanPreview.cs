using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ValheimMCP
{
    /// <summary>
    ///     <c>preview_plan</c> and <c>clear_preview</c>: show a plan (docs/plan-schema.md) as inert,
    ///     local-only ghosts at each piece's pose, the way the game makes its placement ghost
    ///     (<c>Player.SetupPlacementGhost</c>), stripped before any of their scripts run
    ///     (<see cref="InertCopy" />: no effect areas, terrain ops, lights, sounds, and a ghost workbench
    ///     never registers as a crafting station); particles are hidden, every collider is disabled and
    ///     every transform goes to the "ghost" layer (which <see cref="Piece.GetAllPiecesInRadius" /> and
    ///     the piece ray masks skip). All ghosts live under one scene root, so a world logout (scene
    ///     unload) destroys them with the scene. <c>plant</c> with <c>preview</c> shows its sow ghosts
    ///     (<see cref="PreviewSow" />) in the same single slot.
    /// </summary>
    internal static class PlanPreview
    {
        public const int MaxGhosts = 2000;
        private const int PreviewTimeoutMs = 120000; // posing and spawning, at most (Blueprint.SliceMs a frame)
        private const int MainThreadMs = 10000;
        private const int MaxListed = 200;   // unresolved entries listed in the result

        public static readonly Color DefaultReady = new Color(0.4f, 0.8f, 1f);
        public static readonly Color DefaultUnsupported = new Color(1f, 0.65f, 0.2f);

        private static readonly object BuildLock = new object();

        // Main thread only.
        private static GameObject _root;
        private static string _planName;
        private static string _kind; // what the root shows: "plan" (preview_plan) | "sow" (plant preview)
        private static readonly Dictionary<Material, Material> GhostMaterials = new Dictionary<Material, Material>();
        private static int _ghostLayer = -1;

        private sealed class Item
        {
            public string Id, Prefab;
            public Vector3 Pos;
            public Quaternion Rot;
        }

        private sealed class Pose
        {
            public bool Ok;
            public Vector3 Pos;
            public Quaternion Rot;
            public Blueprint.Resolved Resolved; // Ok: aim, target and pose, for Blueprint.FindPlaced
            public string Reason, Detail;
        }

        private sealed class Prepared
        {
            public string Error;
            public readonly List<Item> Items = new List<Item>();
            public int SkippedDone, SkippedStanding, Total;
            public readonly List<string> Unresolved = new List<string>();
            public int UnresolvedCount;
        }

        private sealed class SpawnCounts
        {
            public int Ready, Unsupported, Unknown, Failed;
            public bool Lost; // the root went away (logout) mid-preview
        }

        // ---- preview_plan ----

        /// <summary>HTTP-thread side. <paramref name="ready" />/<paramref name="unsupported" /> null: no tint (vanilla ghost look).</summary>
        public static string Preview(string name, Dictionary<string, object> inline, bool onlyRemaining, Color? ready, Color? unsupported)
        {
            var err = Blueprint.LoadPlan(name, inline, out var plan);
            if (err != null) return Json.Error(err);
            var state = Blueprint.LoadState(plan);

            if (!System.Threading.Monitor.TryEnter(BuildLock)) return Json.Error("a preview is already being built");
            try
            {
                // Both phases run a slice per frame (Blueprint.RunSliced), so a large plan never stalls one.
                var clock = Stopwatch.StartNew();
                var prep = new Prepared { Total = plan.Pieces.Count };
                var stop = Blueprint.RunSliced(PrepareWork(plan, state, onlyRemaining, prep), clock, PreviewTimeoutMs, null, out var detail);
                if (stop != null) return Json.Error(SlicedError(stop, detail, "posing the plan"));
                if (prep.Error != null) return Json.Error(prep.Error);

                var shown = Math.Min(prep.Items.Count, MaxGhosts);
                var counts = new SpawnCounts();
                stop = Blueprint.RunSliced(SpawnWork(prep.Items, shown, true, ready, unsupported, counts), clock, PreviewTimeoutMs, null, out detail);
                if (stop != null) return Json.Error(SlicedError(stop, detail, "spawning ghosts") + "; clear_preview removes what was shown");
                if (counts.Lost) return Json.Error("the preview was destroyed while it was being built (world unloaded?)");

                var sb = new StringBuilder();
                sb.Append("{\"ok\":true,\"plan\":").Append(Json.Str(plan.Name));
                sb.Append(",\"total\":").Append(prep.Total);
                sb.Append(",\"shown\":").Append(shown - counts.Failed);
                sb.Append(",\"ready\":").Append(counts.Ready);
                sb.Append(",\"unsupported\":").Append(counts.Unsupported);
                sb.Append(",\"unknownSupport\":").Append(counts.Unknown);
                if (counts.Failed > 0) sb.Append(",\"spawnFailed\":").Append(counts.Failed);
                sb.Append(",\"skipped\":{\"done\":").Append(prep.SkippedDone).Append(",\"standing\":").Append(prep.SkippedStanding).Append('}');
                sb.Append(",\"capped\":").Append(prep.Items.Count > MaxGhosts ? "true" : "false");
                if (prep.Items.Count > MaxGhosts) sb.Append(",\"notShown\":").Append(prep.Items.Count - MaxGhosts);
                sb.Append(",\"unresolvedCount\":").Append(prep.UnresolvedCount);
                sb.Append(",\"unresolved\":[").Append(string.Join(",", prep.Unresolved)).Append("]}");
                return sb.ToString();
            }
            finally
            {
                System.Threading.Monitor.Exit(BuildLock);
            }
        }

        private static string SlicedError(string stop, string detail, string what)
        {
            if (stop == "timeout") return what + " took longer than " + PreviewTimeoutMs / 1000 + " s";
            return detail ?? stop;
        }

        // Main thread, a few pieces per frame: validate, drop the old preview, resolve every pose.
        private static IEnumerator PrepareWork(Blueprint.Plan plan, Blueprint.State state, bool onlyRemaining, Prepared prep)
        {
            try
            {
                var verr = Blueprint.Validate(plan);
                if (verr != null)
                {
                    prep.Error = verr;
                    yield break;
                }
                ClearNow();

                var poses = new Dictionary<string, Pose>(StringComparer.Ordinal);
                var index = Blueprint.IndexFor(plan, state);
                yield return null;
                var snaps = Blueprint.SnapCacheFor(index);
                if (snaps != null)
                    foreach (var unit in snaps.Fill())
                        yield return unit;
                foreach (var pc in plan.Pieces)
                {
                    if (onlyRemaining && state.Done.ContainsKey(pc.Id))
                    {
                        prep.SkippedDone++;
                        continue;
                    }
                    if (Player.m_localPlayer == null || ZNetScene.instance == null)
                    {
                        prep.Error = "not in game";
                        yield break;
                    }
                    var pose = PoseOf(pc, plan, state, index, snaps, poses, new HashSet<string>(StringComparer.Ordinal));
                    yield return null;
                    if (!pose.Ok)
                    {
                        prep.UnresolvedCount++;
                        if (prep.Unresolved.Count < MaxListed)
                            prep.Unresolved.Add("{\"id\":" + Json.Str(pc.Id) + ",\"piece\":" + Json.Str(pc.Prefab) + ",\"reason\":" + Json.Str(pose.Reason) +
                                                (pose.Detail != null ? ",\"detail\":" + Json.Str(pose.Detail) : "") + "}");
                        continue;
                    }
                    if (onlyRemaining && Blueprint.FindPlaced(pose.Resolved, index, snaps) != null)
                    {
                        prep.SkippedStanding++;
                        continue;
                    }
                    prep.Items.Add(new Item { Id = pc.Id, Prefab = pc.Prefab, Pos = pose.Pos, Rot = pose.Rot });
                }
                if (prep.Items.Count > 0)
                {
                    _root = new GameObject("ValheimMCP_PlanPreview");
                    _root.AddComponent<RootGuard>();
                    _planName = plan.Name;
                    _kind = "plan";
                }
            }
            finally { Blueprint.ReleaseProbes(); }
        }

        // Blueprint.Resolve (docs/plan-schema.md, "Pose"); a targetSnapRef to a piece that is not done
        // yet resolves against that piece's own planned pose and its prefab's snap point instead.
        private static Pose PoseOf(Blueprint.PlanPiece pc, Blueprint.Plan plan, Blueprint.State state,
            Blueprint.PieceIndex index, Blueprint.SnapCache snaps, Dictionary<string, Pose> memo, HashSet<string> visiting)
        {
            if (memo.TryGetValue(pc.Id, out var known)) return known;
            var pose = new Pose();
            var r = Blueprint.Resolve(pc, state, index);
            if (r.Blocker == null)
            {
                Blueprint.Pose(r, snaps);
                pose.Ok = true;
                pose.Pos = r.Pos;
                pose.Rot = r.Rot;
                pose.Resolved = r;
            }
            else if (r.Blocker == "waiting_for")
            {
                var target = plan.ById[pc.TargetRef];
                if (!visiting.Add(pc.Id))
                {
                    pose.Reason = "ref_cycle";
                    pose.Detail = pc.TargetRef;
                    return pose; // not memoized: the outer call settles it
                }
                var tp = PoseOf(target, plan, state, index, snaps, memo, visiting);
                visiting.Remove(pc.Id);
                var tlocals = Blueprint.SnapLocals(ZNetScene.instance.GetPrefab(target.Prefab));
                if (!tp.Ok)
                {
                    pose.Reason = "target_unresolved";
                    pose.Detail = pc.TargetRef + ": " + tp.Reason;
                }
                else if (pc.TargetIndex >= tlocals.Count)
                {
                    pose.Reason = "bad_target_snap";
                    pose.Detail = target.Prefab + " has " + tlocals.Count + " snap points";
                }
                else
                {
                    var planned = new Blueprint.Resolved
                        { Piece = pc, Rot = r.Rot, Aim = tp.Pos + tp.Rot * tlocals[pc.TargetIndex], TargetPiece = tp.Pos };
                    planned.Pos = Blueprint.PivotOf(planned, null, snaps);
                    pose.Ok = true;
                    pose.Rot = r.Rot;
                    pose.Pos = planned.Pos;
                    pose.Resolved = planned;
                }
            }
            else
            {
                pose.Reason = r.Blocker;
                pose.Detail = r.BlockerDetail;
            }
            memo[pc.Id] = pose;
            return pose;
        }

        // Main thread, a few ghosts per frame: the first count items, tinted by predicted support
        // (support false: every ghost tinted ready and counted ready).
        private static IEnumerator SpawnWork(List<Item> items, int count, bool support, Color? ready, Color? unsupported, SpawnCounts counts)
        {
            for (var i = 0; i < count; i++)
            {
                if (_root == null)
                {
                    counts.Lost = true;
                    yield break;
                }
                var it = items[i];
                PieceInspect.SupportPrediction info = null;
                if (support) PieceInspect.PredictSupport(it.Prefab, it.Pos, it.Rot, null, out info);
                Color? tint;
                if (!support)
                {
                    tint = ready;
                    counts.Ready++;
                }
                else if (info.Error != null)
                {
                    tint = ready;
                    counts.Unknown++;
                }
                else if (info.WouldStand)
                {
                    tint = ready;
                    counts.Ready++;
                }
                else
                {
                    tint = unsupported;
                    counts.Unsupported++;
                }
                if (SpawnGhost(it, tint) == null) counts.Failed++;
                yield return null;
            }
        }

        // Player.SetupPlacementGhost, for a ghost that is never placed and never updated.
        private static GameObject SpawnGhost(Item it, Color? tint)
        {
            var prefab = ZNetScene.instance != null ? ZNetScene.instance.GetPrefab(it.Prefab) : null;
            if (prefab == null) return null;
            var g = InertCopy(prefab, it.Pos, it.Rot, _root.transform);
            // Types from Unity modules this project does not reference, matched by name.
            foreach (var c in g.GetComponentsInChildren<Component>(true))
                if (c != null && c.GetType().Name == "ParticleSystem") c.gameObject.SetActive(false);
            // Vanilla disables the colliders outside its place ray mask; a preview needs none.
            foreach (var c in g.GetComponentsInChildren<Collider>(true)) c.enabled = false;

            if (_ghostLayer < 0) _ghostLayer = LayerMask.NameToLayer("ghost");
            foreach (var t in g.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = _ghostLayer;
            var ghostOnly = g.transform.Find("_GhostOnly");
            if (ghostOnly != null) ghostOnly.gameObject.SetActive(true);
            g.transform.localScale = prefab.transform.localScale;
            GhostMaterialsOf<MeshRenderer>(g);
            GhostMaterialsOf<SkinnedMeshRenderer>(g);

            // Piece.SetInvalidPlacementHeightlight, with the preview's colour.
            if (tint.HasValue && MaterialMan.instance != null)
            {
                MaterialMan.instance.SetValue(g, ShaderProps._Color, tint.Value);
                MaterialMan.instance.SetValue(g, ShaderProps._EmissionColor, tint.Value * 0.5f);
            }
            return g;
        }

        private static GameObject _inertHolder; // main thread only: inactive parent of copies being made

        /// <summary>
        ///     An inert copy of a piece prefab, the preview ghosts and <see cref="Blueprint" />'s collider
        ///     probes alike. It is instantiated under an inactive holder, so none of its scripts has run
        ///     (no Awake, no OnEnable), and before it is activated: what registers itself with the world or
        ///     acts on it is destroyed (EffectArea, which registers heat, no-monster and burning areas in
        ///     Awake; TerrainModifier, WispSpawner, Demister, GuidePoint, LightLod, LightFlicker,
        ///     ParticleSystemForceField), audio sources are turned off, and every behaviour but
        ///     <see cref="Piece" />, <see cref="ZNetView" /> and <see cref="ItemDrop" /> is disabled, so
        ///     OnEnable and Start never run (CraftingStation, which registers as a station, Fireplace,
        ///     Smelter, ZSFX, Windmill, MagicaCloth...). It is then activated with
        ///     <see cref="ZNetView.m_forceDisableInit" /> and <see cref="TerrainOp.m_forceDisableTerrainOps" />
        ///     set, as <c>Player.SetupPlacementGhost</c> does, so the ZNetView removes itself without a ZDO
        ///     and terrain ops never apply; an item piece is made a piece (<c>ItemDrop.MakePiece</c>, which
        ///     moves its collider to the piece layer); every behaviour but <see cref="Piece" /> is then
        ///     disabled, and joints, rigidbodies and lights go, as in the game. EffectArea's Awake turns its
        ///     collider into a trigger; that is done here too, so the colliders are the game ghost's.
        ///     Colliders and layers are left to the caller. Main thread.
        /// </summary>
        internal static GameObject InertCopy(GameObject prefab, Vector3 pos, Quaternion rot, Transform parent)
        {
            if (_inertHolder == null)
            {
                _inertHolder = new GameObject("ValheimMCP_InertHolder");
                _inertHolder.SetActive(false);
            }
            var g = Object.Instantiate(prefab, pos, rot, _inertHolder.transform);
            g.name = prefab.name;
            foreach (var c in g.GetComponentsInChildren<EffectArea>(true))
            {
                var col = c.GetComponent<Collider>();
                if (col != null) col.isTrigger = true;
                Object.DestroyImmediate(c);
            }
            foreach (var c in g.GetComponentsInChildren<TerrainModifier>(true)) Object.DestroyImmediate(c);
            foreach (var c in g.GetComponentsInChildren<WispSpawner>(true)) Object.DestroyImmediate(c);
            foreach (var c in g.GetComponentsInChildren<Demister>(true)) Object.DestroyImmediate(c);
            foreach (var c in g.GetComponentsInChildren<GuidePoint>(true)) Object.DestroyImmediate(c);
            foreach (var c in g.GetComponentsInChildren<LightFlicker>(true)) Object.DestroyImmediate(c);
            foreach (var c in g.GetComponentsInChildren<LightLod>(true)) Object.DestroyImmediate(c);
            // Types from Unity modules this project does not reference, matched by name.
            foreach (var c in g.GetComponentsInChildren<Component>(true))
            {
                if (c == null) continue;
                switch (c.GetType().Name)
                {
                    case "ParticleSystemForceField": Object.DestroyImmediate(c); break;
                    case "AudioSource": ((Behaviour)c).enabled = false; break;
                }
            }
            // ZNetView and ItemDrop stay enabled into activation: their Awake (the ZNetView removing
            // itself, the item's body and piece references for MakePiece) must run as in the game.
            foreach (var mb in g.GetComponentsInChildren<MonoBehaviour>(true))
                if (mb != null && !(mb is Piece) && !(mb is ZNetView) && !(mb is ItemDrop)) mb.enabled = false;

            ZNetView.m_forceDisableInit = true;
            TerrainOp.m_forceDisableTerrainOps = true;
            try
            {
                g.transform.SetParent(parent, true);
                // Inside the flags, as SetupPlacementGhost calls it.
                var item = g.GetComponent<ItemDrop>();
                if (item != null) item.MakePiece();
            }
            finally
            {
                ZNetView.m_forceDisableInit = false;
                TerrainOp.m_forceDisableTerrainOps = false;
            }
            foreach (var mb in g.GetComponentsInChildren<MonoBehaviour>(true)) // MakePiece enables the WearNTear
                if (mb != null && !(mb is Piece)) mb.enabled = false;
            foreach (var c in g.GetComponentsInChildren<Joint>(true)) Object.Destroy(c);
            foreach (var c in g.GetComponentsInChildren<Rigidbody>(true)) Object.Destroy(c);
            foreach (var c in g.GetComponentsInChildren<Light>(true)) Object.Destroy(c);
            return g;
        }

        // Player.CleanupGhostMaterials, sharing one ghost copy per source material across ghosts.
        private static void GhostMaterialsOf<T>(GameObject g) where T : Renderer
        {
            foreach (var r in g.GetComponentsInChildren<T>(true))
            {
                if (r.sharedMaterial == null) continue;
                var mats = r.sharedMaterials;
                for (var j = 0; j < mats.Length; j++)
                {
                    var src = mats[j];
                    if (src == null) continue;
                    if (!GhostMaterials.TryGetValue(src, out var copy))
                    {
                        copy = new Material(src);
                        copy.SetFloat("_ValueNoise", 0f);
                        copy.SetFloat("_TriplanarLocalPos", 1f);
                        GhostMaterials[src] = copy;
                    }
                    mats[j] = copy;
                }
                r.sharedMaterials = mats;
                r.shadowCastingMode = ShadowCastingMode.Off;
            }
        }

        /// <summary>
        ///     'color': a colour for every ghost, or {ready?, unsupported?}. A colour is "#RRGGBB" or a Unity
        ///     colour name; "none" leaves the vanilla ghost look. Error or null.
        /// </summary>
        public static string ParseColors(object arg, out Color? ready, out Color? unsupported)
        {
            ready = DefaultReady;
            unsupported = DefaultUnsupported;
            if (arg == null) return null;
            if (arg is string all)
            {
                if (!ParseColor(all, out var c)) return "bad color '" + all + "' (#RRGGBB, a colour name or none)";
                ready = unsupported = c;
                return null;
            }
            if (!(arg is Dictionary<string, object> d)) return "'color' must be a colour string or {ready?, unsupported?}";
            foreach (var kv in d)
            {
                if (!(kv.Value is string s) || !ParseColor(s, out var c))
                    return "bad color." + kv.Key + " (#RRGGBB, a colour name or none)";
                if (kv.Key == "ready") ready = c;
                else if (kv.Key == "unsupported") unsupported = c;
                else return "unknown color key '" + kv.Key + "' (ready, unsupported)";
            }
            return null;
        }

        private static bool ParseColor(string s, out Color? color)
        {
            color = null;
            if (string.Equals(s, "none", StringComparison.OrdinalIgnoreCase)) return true;
            if (!ColorUtility.TryParseHtmlString(s, out var c)) return false;
            color = c;
            return true;
        }

        // ---- plant preview ----

        /// <summary>
        ///     HTTP-thread side of <c>plant</c> with <c>preview</c>: drops the shown preview (plan or sow),
        ///     runs the dry run and spawns a ghost of the piece at each point whose verdict is ok, a slice
        ///     per frame. Returns the dry-run body plus <c>preview:{shown, capped}</c>, or the dry run's
        ///     error.
        /// </summary>
        public static string PreviewSow(PlantRequest req)
        {
            if (!System.Threading.Monitor.TryEnter(BuildLock)) return Json.Error("a preview is already being built");
            try
            {
                var clock = Stopwatch.StartNew();
                var items = new List<Item>();
                var capped = false;
                if (!MainThreadDispatcher.RunBlocking(() =>
                    {
                        ClearNow();
                        var dry = Planting.DryRun(req, out var plan);
                        if (plan == null) return dry;
                        capped = plan.Capped;
                        foreach (var t in plan.Targets)
                            if (t.Result == "ok" && items.Count < MaxGhosts)
                                items.Add(new Item { Prefab = plan.PieceName, Pos = new Vector3(t.X, t.Y, t.Z), Rot = Quaternion.identity });
                        if (items.Count > 0)
                        {
                            _root = new GameObject("ValheimMCP_SowPreview");
                            _root.AddComponent<RootGuard>();
                            _kind = "sow";
                        }
                        return dry;
                    }, MainThreadMs, out var body, out var ex))
                    return Json.Error("the game did not tick (paused or quit)");
                if (ex != null) return Json.Error(ex.Message);
                if (!body.StartsWith("{\"ok\":true")) return body;

                var counts = new SpawnCounts();
                var stop = Blueprint.RunSliced(SpawnWork(items, items.Count, false, DefaultReady, DefaultReady, counts), clock,
                    PreviewTimeoutMs, null, out var detail);
                if (stop != null) return Json.Error(SlicedError(stop, detail, "spawning ghosts") + "; clear_preview removes what was shown");
                if (counts.Lost) return Json.Error("the preview was destroyed while it was being built (world unloaded?)");
                return body.Substring(0, body.Length - 1) + ",\"preview\":{\"shown\":" + (items.Count - counts.Failed) +
                       ",\"capped\":" + (capped ? "true" : "false") + "}}";
            }
            finally
            {
                System.Threading.Monitor.Exit(BuildLock);
            }
        }

        // ---- clear_preview ----

        /// <summary><paramref name="kind" /> "plan" | "sow": clear only a preview of that kind; null: whatever is shown.</summary>
        public static string Clear(string kind)
        {
            if (!MainThreadDispatcher.RunBlocking(() =>
                {
                    var shown = _root != null ? _kind : null;
                    var plan = shown == "plan" ? _planName : null;
                    var n = kind == null || kind == shown ? ClearNow() : 0;
                    return "{\"ok\":true,\"cleared\":" + n + (plan != null ? ",\"plan\":" + Json.Str(plan) : "") +
                           ",\"kind\":" + (shown != null ? Json.Str(shown) : "null") + "}";
                }, MainThreadMs, out var body, out var ex))
                return Json.Error("the game did not tick (paused or quit)");
            return ex != null ? Json.Error(ex.Message) : body;
        }

        // Main thread. Returns how many ghosts were destroyed.
        private static int ClearNow()
        {
            var n = 0;
            if (_root != null)
            {
                n = _root.transform.childCount;
                Object.Destroy(_root);
            }
            _root = null;
            _planName = null;
            _kind = null;
            FreeMaterials();
            return n;
        }

        private static void FreeMaterials()
        {
            foreach (var m in GhostMaterials.Values)
                if (m != null) Object.Destroy(m);
            GhostMaterials.Clear();
        }

        // On the preview root: a world logout destroys the root with its scene; the ghost material
        // copies are assets that outlive it, so free them here. A root that ClearNow already replaced
        // (its destroy lands at the end of the frame) leaves the new preview's copies alone.
        private sealed class RootGuard : MonoBehaviour
        {
            private void OnDestroy()
            {
                if (_root != gameObject && !ReferenceEquals(_root, null)) return;
                _root = null;
                _planName = null;
                _kind = null;
                FreeMaterials();
            }
        }
    }
}

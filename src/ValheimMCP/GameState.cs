using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     Read-only JSON snapshots of the local player's state and surroundings,
    ///     built directly from the game objects (no console commands involved).
    ///     Every method here MUST be called on the main thread (via
    ///     <see cref="MainThreadDispatcher" />). Every result is either
    ///     <c>{"ok":true,...}</c> or <c>{"ok":false,"error":"not in game"}</c>.
    /// </summary>
    internal static class GameState
    {
        public const float NearbyDefaultRadius = 30f;
        public const float NearbyMaxRadius = 300f;
        private const int NearbyMaxResults = 200;

        /// <summary>Entity kinds understood by <see cref="GetNearby" />, in classification priority order.</summary>
        public static readonly string[] NearbyKinds =
            { "characters", "pickables", "trees", "logs", "items", "tombstones", "pieces", "destructibles" };

        // ZNetScene.m_instances (every live networked object) is the cheapest complete
        // enumeration of what's loaded around the player, but it is a private field, so
        // it is reached reflectively. If the game ever renames it we fall back to a
        // scene scan (FindObjectsByType) — slower, but these are on-demand calls.
        private static readonly FieldInfo InstancesField =
            typeof(ZNetScene).GetField("m_instances", BindingFlags.Instance | BindingFlags.NonPublic);

        private const string NotInGame = "not in game";

        private static readonly FieldInfo LastGroundNormal =
            typeof(Character).GetField("m_lastGroundNormal", BindingFlags.Instance | BindingFlags.NonPublic);

        // ---- get_player ----

        public static string GetPlayer()
        {
            var p = Player.m_localPlayer;
            if (p == null) return Json.Error(NotInGame);

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true");
            sb.Append(",\"name\":").Append(Json.Str(p.GetPlayerName()));
            sb.Append(",\"position\":").Append(Vec(p.transform.position));
            sb.Append(",\"yaw\":").Append(N(p.transform.eulerAngles.y));
            sb.Append(",\"biome\":").Append(Json.Str(p.GetCurrentBiome().ToString()));
            sb.Append(",\"health\":").Append(N(p.GetHealth()));
            sb.Append(",\"maxHealth\":").Append(N(p.GetMaxHealth()));
            sb.Append(",\"stamina\":").Append(N(p.GetStamina()));
            sb.Append(",\"maxStamina\":").Append(N(p.GetMaxStamina()));
            sb.Append(",\"eitr\":").Append(N(p.GetEitr()));
            sb.Append(",\"maxEitr\":").Append(N(p.GetMaxEitr()));
            sb.Append(",\"carryWeight\":").Append(N(p.GetInventory().GetTotalWeight()));
            sb.Append(",\"maxCarryWeight\":").Append(N(p.GetMaxCarryWeight()));
            sb.Append(",\"inWater\":").Append(B(p.InWater()));
            sb.Append(",\"isDead\":").Append(B(p.IsDead()));
            sb.Append(",\"isEncumbered\":").Append(B(p.IsEncumbered()));
            sb.Append(",\"isSleeping\":").Append(B(p.IsSleeping()));
            sb.Append(",\"inInterior\":").Append(B(p.InInterior()));
            // Character.GetVelocity: the rigidbody's velocity on the owner (the local player).
            sb.Append(",\"velocity\":").Append(Vec(p.GetVelocity()));
            // Character.IsOnGround: a ground contact within the last 0.2 s, or a sleeping body.
            var onGround = p.IsOnGround();
            sb.Append(",\"onGround\":").Append(B(onGround));
            // Character.m_lastGroundNormal is the normal of the last ground contact
            // (Character.UpdateGroundContact); Character.ApplySlide measures the slope as
            // Acos(Clamp01(normal.y)) in degrees. It keeps its last value in the air, hence null there.
            sb.Append(",\"groundSlopeDeg\":").Append(onGround && LastGroundNormal?.GetValue(p) is Vector3 gn
                ? N(Mathf.Clamp(Mathf.Acos(Mathf.Clamp01(gn.y)) * Mathf.Rad2Deg, 0f, 90f))
                : "null");

            sb.Append(",\"statusEffects\":[");
            var first = true;
            var seman = p.GetSEMan();
            if (seman != null)
                foreach (var se in seman.GetStatusEffects())
                {
                    if (se == null) continue;
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append("{\"name\":").Append(Json.Str(se.name))
                        .Append(",\"displayName\":").Append(Json.Str(se.m_name))
                        .Append(",\"remainingTime\":").Append(se.m_ttl > 0f ? N(se.GetRemaningTime()) : "null")
                        .Append('}');
                }
            sb.Append(']');

            sb.Append(",\"foods\":[");
            first = true;
            foreach (var f in p.GetFoods())
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"name\":").Append(Json.Str(f.m_name))
                    .Append(",\"prefab\":").Append(Json.Str(f.m_item?.m_dropPrefab?.name))
                    .Append(",\"remainingTime\":").Append(N(f.m_time))
                    .Append(",\"health\":").Append(N(f.m_health))
                    .Append(",\"stamina\":").Append(N(f.m_stamina))
                    .Append(",\"eitr\":").Append(N(f.m_eitr))
                    .Append('}');
            }
            sb.Append(']');

            sb.Append(",\"skills\":[");
            first = true;
            var skills = p.GetSkills();
            if (skills != null)
                foreach (var s in skills.GetSkillList())
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append("{\"name\":").Append(Json.Str(s.m_info.m_skill.ToString()))
                        .Append(",\"level\":").Append(N(s.m_level))
                        .Append(",\"progress\":").Append(N(s.GetLevelPercentage())).Append('}');
                }
            sb.Append(']');

            // Humanoid's per-slot fields are protected; the inventory's equipped items
            // plus each item's type is the public equivalent.
            sb.Append(",\"equipped\":[");
            first = true;
            foreach (var item in p.GetInventory().GetEquippedItems())
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"slot\":").Append(Json.Str(item.m_shared.m_itemType.ToString()))
                    .Append(",\"name\":").Append(Json.Str(item.m_shared.m_name))
                    .Append(",\"prefab\":").Append(Json.Str(item.m_dropPrefab?.name))
                    .Append('}');
            }
            sb.Append(']');
            p.GetGuardianPowerHUD(out var gp, out var gpCooldown);
            sb.Append(",\"guardianPower\":").Append(gp == null
                ? "null"
                : "{\"name\":" + Json.Str(gp.name) + ",\"cooldown\":" + N(gpCooldown) + "}");
            sb.Append('}');
            return sb.ToString();
        }

        // ---- get_inventory ----

        public static string GetInventory()
        {
            var p = Player.m_localPlayer;
            if (p == null) return Json.Error(NotInGame);

            var inv = p.GetInventory();
            // ItemData.m_gridPos is a Vector2i from assembly_utils (not referenced by this
            // project), so recover each item's grid cell through the public GetItemAt.
            var width = inv.GetWidth();
            var height = inv.GetHeight();
            var cells = new Dictionary<ItemDrop.ItemData, KeyValuePair<int, int>>();
            for (var y = 0; y < height; y++)
                for (var x = 0; x < width; x++)
                {
                    var at = inv.GetItemAt(x, y);
                    if (at != null && !cells.ContainsKey(at)) cells[at] = new KeyValuePair<int, int>(x, y);
                }

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"items\":[");
            var first = true;
            foreach (var item in inv.GetAllItems())
            {
                if (!first) sb.Append(',');
                first = false;
                var useDurability = item.m_shared.m_useDurability;
                var hasCell = cells.TryGetValue(item, out var cell);
                sb.Append("{\"prefab\":").Append(Json.Str(item.m_dropPrefab?.name))
                    .Append(",\"name\":").Append(Json.Str(item.m_shared.m_name))
                    .Append(",\"type\":").Append(Json.Str(item.m_shared.m_itemType.ToString()))
                    .Append(",\"stack\":").Append(N(item.m_stack))
                    .Append(",\"maxStack\":").Append(N(item.m_shared.m_maxStackSize))
                    .Append(",\"quality\":").Append(N(item.m_quality))
                    .Append(",\"durability\":").Append(useDurability ? N(item.m_durability) : "null")
                    .Append(",\"maxDurability\":").Append(useDurability ? N(item.GetMaxDurability()) : "null")
                    .Append(",\"weight\":").Append(N(item.GetWeight()))
                    .Append(",\"gridX\":").Append(hasCell ? N(cell.Key) : "null")
                    .Append(",\"gridY\":").Append(hasCell ? N(cell.Value) : "null")
                    .Append(",\"equipped\":").Append(B(item.m_equipped))
                    .Append('}');
            }
            sb.Append(']');
            sb.Append(",\"slotsUsed\":").Append(N(inv.NrOfItems()));
            sb.Append(",\"slotsTotal\":").Append(N(width * height));
            sb.Append(",\"totalWeight\":").Append(N(inv.GetTotalWeight()));
            sb.Append(",\"maxCarryWeight\":").Append(N(p.GetMaxCarryWeight()));
            sb.Append('}');
            return sb.ToString();
        }

        // ---- get_world ----

        public static string GetWorld()
        {
            var env = EnvMan.instance;
            if (Player.m_localPlayer == null || env == null) return Json.Error(NotInGame);

            var cur = env.GetCurrentEnvironment();
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true");
            sb.Append(",\"day\":").Append(N(env.GetDay()));
            sb.Append(",\"dayFraction\":").Append(N(env.GetDayFraction()));
            sb.Append(",\"isDay\":").Append(B(EnvMan.IsDay()));
            sb.Append(",\"isNight\":").Append(B(EnvMan.IsNight()));
            sb.Append(",\"environment\":").Append(Json.Str(cur?.m_name));
            // EnvSetup.m_isWet marks the rain/thunder weathers (the ones that soak the
            // player); there is no separate "raining" flag in the game.
            sb.Append(",\"isWet\":").Append(cur != null ? B(cur.m_isWet) : "null");
            sb.Append(",\"isFreezing\":").Append(cur != null ? B(cur.m_isFreezing) : "null");
            sb.Append(",\"isCold\":").Append(cur != null ? B(cur.m_isCold) : "null");
            sb.Append(",\"windDir\":").Append(Vec(env.GetWindDir()));
            sb.Append(",\"windIntensity\":").Append(N(env.GetWindIntensity()));
            sb.Append('}');
            return sb.ToString();
        }

        // ---- get_nearby ----

        /// <summary>
        ///     Entities within <paramref name="radius" /> of the player, nearest first,
        ///     capped at <see cref="NearbyMaxResults" />. Each live networked object is
        ///     classified once, in <see cref="NearbyKinds" /> order, and emitted only if
        ///     its kind is in <paramref name="kinds" />.
        /// </summary>
        public static string GetNearby(float radius, HashSet<string> kinds, string nameFilter)
        {
            var p = Player.m_localPlayer;
            if (p == null) return Json.Error(NotInGame);

            var origin = p.transform.position;
            var scene = ZNetScene.instance;
            var hits = new List<NearbyHit>();
            foreach (var nview in EnumerateNetViews())
            {
                if (nview == null) continue;
                var zdo = nview.GetZDO();
                if (zdo == null) continue;
                var go = nview.gameObject;
                var pos = go.transform.position;
                var dist = Vector3.Distance(origin, pos);
                if (dist > radius) continue;

                // ZNetView.GetPrefabName() is private; the ZDO's prefab hash resolved
                // through ZNetScene is the same name. Fall back to the instance name.
                var prefab = scene != null ? scene.GetPrefab(zdo.GetPrefab()) : null;
                var name = prefab != null ? prefab.name : go.name;
                if (nameFilter != null && name.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;

                var sb = new StringBuilder();
                string kind;
                if (kinds.Contains("characters") && go.GetComponent<Character>() is Character c)
                {
                    if (c == p) continue;
                    kind = "characters";
                    var ai = c.GetBaseAI();
                    sb.Append(",\"faction\":").Append(Json.Str(c.GetFaction().ToString()))
                        .Append(",\"level\":").Append(N(c.GetLevel()))
                        .Append(",\"health\":").Append(N(c.GetHealth()))
                        .Append(",\"maxHealth\":").Append(N(c.GetMaxHealth()))
                        .Append(",\"isPlayer\":").Append(B(c.IsPlayer()))
                        .Append(",\"isTamed\":").Append(B(c.IsTamed()))
                        .Append(",\"isBoss\":").Append(B(c.IsBoss()))
                        .Append(",\"isAlerted\":").Append(ai != null ? B(ai.IsAlerted()) : "null");
                }
                else if (kinds.Contains("pickables") && go.GetComponent<Pickable>() is Pickable pk)
                {
                    kind = "pickables";
                    // Pickable.m_picked is private but mirrors the ZDO "picked" flag.
                    sb.Append(",\"picked\":").Append(B(zdo.GetBool(ZDOVars.s_picked, pk.m_defaultPicked)))
                        .Append(",\"item\":").Append(Json.Str(pk.m_itemPrefab?.name))
                        .Append(",\"amount\":").Append(N(pk.m_amount));
                }
                else if (kinds.Contains("trees") && go.GetComponent<TreeBase>() is TreeBase tb)
                {
                    kind = "trees";
                    sb.Append(",\"health\":").Append(N(zdo.GetFloat(ZDOVars.s_health, tb.m_health)))
                        .Append(",\"maxHealth\":").Append(N(tb.m_health))
                        .Append(",\"minToolTier\":").Append(N(tb.m_minToolTier));
                }
                else if (kinds.Contains("logs") && go.GetComponent<TreeLog>() is TreeLog tl)
                {
                    kind = "logs";
                    sb.Append(",\"health\":").Append(N(zdo.GetFloat(ZDOVars.s_health, tl.m_health)))
                        .Append(",\"maxHealth\":").Append(N(tl.m_health))
                        .Append(",\"minToolTier\":").Append(N(tl.m_minToolTier));
                }
                else if (kinds.Contains("items") && go.GetComponent<ItemDrop>() is ItemDrop drop)
                {
                    kind = "items";
                    var d = drop.m_itemData;
                    sb.Append(",\"item\":").Append(Json.Str(d.m_shared.m_name))
                        .Append(",\"stack\":").Append(N(d.m_stack))
                        .Append(",\"quality\":").Append(N(d.m_quality));
                }
                else if (kinds.Contains("tombstones") && go.GetComponent<TombStone>() is TombStone ts)
                {
                    // A death's tombstone has a Container but no Piece; interact on its id is
                    // TombStone.Interact, which takes everything when it fits (the owner only).
                    kind = "tombstones";
                    var tsInv = go.GetComponent<Container>()?.GetInventory();
                    sb.Append(",\"owner\":").Append(Json.Str(ts.GetOwnerName()))
                        .Append(",\"yours\":").Append(B(zdo.GetLong(ZDOVars.s_owner, 0L) ==
                                                         Game.instance.GetPlayerProfile().GetPlayerID()))
                        .Append(",\"items\":").Append(tsInv != null ? N(tsInv.NrOfItems()) : "null");
                }
                else if (kinds.Contains("pieces") && go.GetComponent<Piece>() is Piece piece)
                {
                    kind = "pieces";
                    sb.Append(",\"piece\":").Append(Json.Str(piece.m_name))
                        .Append(",\"category\":").Append(Json.Str(piece.m_category.ToString()));
                    if (go.GetComponent<Plant>() is Plant plant)
                        sb.Append(",\"plantStatus\":").Append(Json.Str(plant.GetStatus().ToString()))
                            .Append(",\"growRadius\":").Append(N(plant.m_growRadius));
                }
                else if (kinds.Contains("destructibles") && go.GetComponent<Destructible>() is Destructible ds)
                {
                    kind = "destructibles";
                    sb.Append(",\"type\":\"Destructible\"")
                        .Append(",\"health\":").Append(N(zdo.GetFloat(ZDOVars.s_health, ds.m_health)))
                        .Append(",\"maxHealth\":").Append(N(ds.m_health))
                        .Append(",\"minToolTier\":").Append(N(ds.m_minToolTier));
                }
                else if (kinds.Contains("destructibles") && go.GetComponent<MineRock5>() is MineRock5 mr5)
                {
                    // Health is tracked per fragment area (a packed ZDO string), not exposed here.
                    kind = "destructibles";
                    sb.Append(",\"type\":\"MineRock5\"")
                        .Append(",\"displayName\":").Append(Json.Str(mr5.m_name))
                        .Append(",\"minToolTier\":").Append(N(mr5.m_minToolTier));
                }
                else if (kinds.Contains("destructibles") && go.GetComponent<MineRock>() is MineRock mr)
                {
                    kind = "destructibles";
                    sb.Append(",\"type\":\"MineRock\"")
                        .Append(",\"displayName\":").Append(Json.Str(mr.m_name))
                        .Append(",\"minToolTier\":").Append(N(mr.m_minToolTier));
                }
                else
                {
                    continue;
                }

                var entity = new StringBuilder();
                entity.Append("{\"kind\":").Append(Json.Str(kind))
                    .Append(",\"id\":").Append(Json.Str(Containers.Id(zdo)))
                    .Append(",\"name\":").Append(Json.Str(name))
                    .Append(",\"distance\":").Append(N(dist))
                    .Append(",\"position\":").Append(Vec(pos))
                    .Append(sb);
                hits.Add(new NearbyHit { Distance = dist, Json = entity.ToString(), Go = go, Zdo = zdo });
            }

            hits.Sort((a, b) => a.Distance.CompareTo(b.Distance));
            var truncated = hits.Count > NearbyMaxResults;
            var count = truncated ? NearbyMaxResults : hits.Count;

            var out_ = new StringBuilder();
            out_.Append("{\"ok\":true,\"radius\":").Append(N(radius));
            if (ZNet.instance != null)
            {
                var sd = ZNet.instance.GetSyncedSimulationDistance();
                var refPos = ZNet.instance.GetReferencePosition();
                out_.Append(",\"loadedRadius\":").Append(N(NearbyLoadCore.LoadedRadius(origin.x, origin.z,
                    refPos.x, refPos.z, sd.NearSimulationDistance, sd.IsClassic, radius)));
            }

            out_.Append(",\"origin\":").Append(Vec(origin))
                .Append(",\"count\":").Append(N(count))
                .Append(",\"truncated\":").Append(B(truncated))
                .Append(",\"entities\":[");
            for (var i = 0; i < count; i++)
            {
                if (i > 0) out_.Append(',');
                // Hover text, piece health and station state only for the entries returned.
                var h = hits[i];
                out_.Append(h.Json);
                if (h.Go != null)
                {
                    out_.Append(NearbyState.PieceHealth(h.Go)).Append(NearbyState.Station(h.Go, h.Zdo));
                    var hover = NearbyState.Hover(h.Go);
                    if (hover != null) out_.Append(",\"hover\":").Append(Json.Str(hover));
                }
                out_.Append('}');
            }
            out_.Append("]}");
            return out_.ToString();
        }

        private sealed class NearbyHit
        {
            public float Distance;
            public string Json;
            public GameObject Go;
            public ZDO Zdo;
        }

        private static IEnumerable<ZNetView> EnumerateNetViews()
        {
            var scene = ZNetScene.instance;
            if (scene != null && InstancesField?.GetValue(scene) is Dictionary<ZDO, ZNetView> instances)
                return instances.Values;
            return UnityEngine.Object.FindObjectsByType<ZNetView>(FindObjectsSortMode.None);
        }

        // ---- JSON value helpers (numbers are culture-invariant; non-finite → null) ----

        private static string N(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return "null";
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static string N(int v)
        {
            return v.ToString(CultureInfo.InvariantCulture);
        }

        private static string B(bool v)
        {
            return v ? "true" : "false";
        }

        private static string Vec(Vector3 v)
        {
            return "{\"x\":" + N(v.x) + ",\"y\":" + N(v.y) + ",\"z\":" + N(v.z) + "}";
        }
    }
}

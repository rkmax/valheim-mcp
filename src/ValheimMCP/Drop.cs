using System.Globalization;
using System.Reflection;
using System.Text;
using BepInEx.Bootstrap;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     Dropping an inventory item at a chosen point, or next to a creature to feed it. The point is
    ///     armed in the separate PreciseDrop mod (rkmax.precisedrop), a soft dependency looked up through
    ///     the BepInEx chainloader and called by reflection (<c>PreciseDrop.DropApi</c>); the drop itself
    ///     is the game's <c>Humanoid.DropItem</c>, which PreciseDrop redirects once, to that point. This
    ///     plugin loads and runs without it and the tool answers with an error. MUST be called on the
    ///     main thread.
    /// </summary>
    internal static class Drop
    {
        private const string PreciseDropGuid = "rkmax.precisedrop";
        private const string NotInstalled = "the PreciseDrop mod (" + PreciseDropGuid + ") is not installed";

        // Fraction of the creature's eat range at which food is put down, on the player's side.
        private const float FeedRangeFraction = 0.6f;
        private const float DefaultConsumeRange = 2f;

        private static MethodInfo _armAt;
        private static MethodInfo _disarm;

        // Point is (x, z) or the creature `targetId` ("<userID>:<id>" from get_nearby); NaN x/z when unset.
        public static string DropItem(string query, int amount, float x, float z, string targetId)
        {
            var p = Player.m_localPlayer;
            if (p == null) return Json.Error("not_in_game");
            if (!Bind()) return Json.Error(NotInstalled);

            var inv = p.GetInventory();
            ItemDrop.ItemData item = null;
            foreach (var it in inv.GetAllItems())
                if (Consume.Matches(it, query))
                {
                    item = it;
                    break;
                }
            if (item == null) return Json.Error("no item matching '" + query + "' in the inventory");
            if (item.m_shared.m_questItem) return Json.Error(Consume.PrefabName(item) + " cannot be dropped");
            var n = Mathf.Min(amount, item.m_stack);

            Character target = null;
            var refY = p.transform.position.y;
            if (targetId != null)
            {
                var err = FindCreature(targetId, out target);
                if (err != null) return Json.Error(err);
                // Put the food between the creature and the player, well inside the creature's eat range.
                var tpos = target.transform.position;
                var range = target.GetComponent<MonsterAI>()?.m_consumeRange ?? DefaultConsumeRange;
                var away = p.transform.position - tpos;
                away.y = 0f;
                away = away.sqrMagnitude > 0.0001f ? away.normalized : Vector3.forward;
                x = tpos.x + away.x * range * FeedRangeFraction;
                z = tpos.z + away.z * range * FeedRangeFraction;
                refY = tpos.y;
            }
            else if (float.IsNaN(x) || float.IsNaN(z))
                return Json.Error("drop_item needs x and z, or a target id");

            var point = new Vector3(x, GroundY(x, z, refY), z);

            var armErr = (string)_armAt.Invoke(null, new object[] { point.x, point.y, point.z });
            if (armErr != null) return Json.Error(armErr);

            var before = inv.CountItems(item.m_shared.m_name);
            if (!p.DropItem(inv, item, n) || inv.CountItems(item.m_shared.m_name) >= before)
            {
                _disarm.Invoke(null, null); // the armed point is otherwise kept for the player's next drop
                return Json.Error("the game did not drop " + Consume.PrefabName(item));
            }

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"dropped\":").Append(Json.Str(Consume.PrefabName(item)))
                .Append(",\"amount\":").Append(n.ToString(CultureInfo.InvariantCulture))
                .Append(",\"position\":{\"x\":").Append(N(point.x)).Append(",\"y\":").Append(N(point.y))
                .Append(",\"z\":").Append(N(point.z)).Append('}');
            if (target != null) sb.Append(",\"target\":").Append(TargetJson(target, item));
            return sb.Append('}').ToString();
        }

        // Whether the creature takes this item (MonsterAI.m_consumeItems) and is hungry
        // (Tameable.IsHungry); willEat is both, with a creature that is not tameable always counting as hungry.
        private static string TargetJson(Character c, ItemDrop.ItemData item)
        {
            var ai = c.GetComponent<MonsterAI>();
            var eats = false;
            if (ai != null && ai.m_consumeItems != null)
                foreach (var ci in ai.m_consumeItems)
                    if (ci.m_itemData.m_shared.m_name == item.m_shared.m_name)
                        eats = true;
            var tame = c.GetComponent<Tameable>();
            var hungry = tame != null ? tame.IsHungry() : (bool?)null;
            return "{\"id\":" + Json.Str(c.GetZDOID().ToString()) +
                   ",\"name\":" + Json.Str(Utils.GetPrefabName(c.gameObject)) +
                   ",\"eatsItem\":" + (eats ? "true" : "false") +
                   ",\"hungry\":" + (hungry.HasValue ? (hungry.Value ? "true" : "false") : "null") +
                   ",\"willEat\":" + (eats && hungry != false ? "true" : "false") + "}";
        }

        private static string FindCreature(string id, out Character c)
        {
            c = null;
            var parts = id.Split(':');
            if (parts.Length != 2 ||
                !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var userId) ||
                !uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var uid))
                return "target must look like '<userID>:<id>', as in get_nearby";
            var zdo = ZDOMan.instance != null ? ZDOMan.instance.GetZDO(new ZDOID(userId, uid)) : null;
            c = zdo != null && ZNetScene.instance != null
                ? ZNetScene.instance.FindInstance(zdo)?.GetComponent<Character>()
                : null;
            return c == null ? "no creature with that id loaded" : null;
        }

        // Downward raycast from just above refY (floors and pieces count), else the terrain height.
        private static float GroundY(float x, float z, float refY)
        {
            var mask = LayerMask.GetMask("Default", "static_solid", "Default_small", "piece", "terrain");
            if (Physics.Raycast(new Vector3(x, refY + 3f, z), Vector3.down, out var hit, 10f, mask,
                    QueryTriggerInteraction.Ignore))
                return hit.point.y + 0.1f;
            return ZoneSystem.instance.GetGroundHeight(new Vector3(x, 0f, z), out var g) ? g + 0.1f : refY;
        }

        private static string N(float v)
        {
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }

        // Finds DropApi once the PreciseDrop plugin is loaded; false while it is absent.
        private static bool Bind()
        {
            if (_armAt != null) return true;
            if (!Chainloader.PluginInfos.TryGetValue(PreciseDropGuid, out var info) || info.Instance == null)
                return false;
            var api = info.Instance.GetType().Assembly.GetType("PreciseDrop.DropApi");
            var arm = api?.GetMethod("ArmAt", new[] { typeof(float), typeof(float), typeof(float) });
            var disarm = api?.GetMethod("Disarm", System.Type.EmptyTypes);
            if (arm == null || disarm == null)
            {
                Plugin.Log.LogWarning("PreciseDrop is loaded but its DropApi does not match; drop_item is off.");
                return false;
            }
            _armAt = arm;
            _disarm = disarm;
            return true;
        }
    }
}

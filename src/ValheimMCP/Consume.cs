using System;
using System.Globalization;
using System.Text;

namespace ValheimMCP
{
    /// <summary>
    ///     Eating food and drinking meads from the local player's inventory. The item goes through
    ///     <c>Humanoid.UseItem</c> as from the inventory screen, so the game applies its own rules
    ///     (three food slots, a food is eaten again only after half its time, a mead's status effect
    ///     must not already be active) and plays the eat animation. MUST be called on the main thread.
    /// </summary>
    internal static class Consume
    {
        public static string ConsumeItem(string query)
        {
            var p = Player.m_localPlayer;
            if (p == null) return Json.Error("not_in_game");

            var inv = p.GetInventory();
            ItemDrop.ItemData item = null;
            foreach (var it in inv.GetAllItems())
                if (Matches(it, query))
                {
                    item = it;
                    break;
                }
            if (item == null) return Json.Error("no item matching '" + query + "' in the inventory");
            if (item.m_shared.m_itemType != ItemDrop.ItemData.ItemType.Consumable)
                return Json.Error(PrefabName(item) + " is not a consumable");

            var blocked = WhyNot(p, item);
            if (blocked != null) return Json.Error(blocked);

            var before = inv.CountItems(item.m_shared.m_name);
            p.UseItem(inv, item, true);
            var left = inv.CountItems(item.m_shared.m_name);
            if (left >= before) return Json.Error("the game did not consume " + PrefabName(item));

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"consumed\":").Append(Json.Str(PrefabName(item)))
                .Append(",\"name\":").Append(Json.Str(item.m_shared.m_name))
                .Append(",\"left\":").Append(N(left))
                .Append(",\"foods\":[");
            var first = true;
            foreach (var f in p.GetFoods())
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"prefab\":").Append(Json.Str(PrefabName(f.m_item)))
                    .Append(",\"remainingTime\":").Append(N(f.m_time))
                    .Append(",\"health\":").Append(N(f.m_health))
                    .Append(",\"stamina\":").Append(N(f.m_stamina))
                    .Append(",\"eitr\":").Append(N(f.m_eitr))
                    .Append('}');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        // Mirrors Player.CanEat and the status-effect check of Player.CanConsumeItem, worded with
        // how long until the item can be used.
        private static string WhyNot(Player p, ItemDrop.ItemData item)
        {
            var shared = item.m_shared;
            if (shared.m_food > 0f)
            {
                var foods = p.GetFoods();
                Player.Food soonest = null;
                foreach (var f in foods)
                {
                    if (f.m_item.m_shared.m_name == shared.m_name && !f.CanEatAgain())
                        return PrefabName(item) + " is still active; it can be eaten again in " +
                               N(EatAgainIn(f)) + " s";
                    if (soonest == null || EatAgainIn(f) < EatAgainIn(soonest)) soonest = f;
                }
                var anyFree = foods.Count < 3;
                foreach (var f in foods)
                    if (f.CanEatAgain()) anyFree = true;
                if (!anyFree)
                    return "the three food slots are full; " + PrefabName(soonest.m_item) +
                           " can be replaced in " + N(EatAgainIn(soonest)) + " s";
            }
            if (shared.m_consumeStatusEffect != null)
            {
                var se = shared.m_consumeStatusEffect;
                var seman = p.GetSEMan();
                if (seman.HaveStatusEffect(se.NameHash()) ||
                    seman.HaveStatusEffectCategory(se.m_category))
                    return "an effect of the same kind as " + PrefabName(item) + " is already active";
            }
            return null;
        }

        private static float EatAgainIn(Player.Food f)
        {
            return Math.Max(0f, f.m_time - f.m_item.m_shared.m_foodBurnTime / 2f);
        }

        // Prefab id (MushroomOmelette), name token ($item_mushroomomelette) or shown name
        // (Mushroom Omelette), ignoring case.
        internal static bool Matches(ItemDrop.ItemData item, string query)
        {
            if (string.Equals(PrefabName(item), query, StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(item.m_shared.m_name, query, StringComparison.OrdinalIgnoreCase)) return true;
            var shown = Localization.instance != null ? Localization.instance.Localize(item.m_shared.m_name) : null;
            return shown != null && string.Equals(shown, query, StringComparison.OrdinalIgnoreCase);
        }

        internal static string PrefabName(ItemDrop.ItemData item)
        {
            return item.m_dropPrefab != null ? item.m_dropPrefab.name : item.m_shared.m_name;
        }

        private static string N(float v)
        {
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static string N(int v)
        {
            return v.ToString(CultureInfo.InvariantCulture);
        }
    }
}

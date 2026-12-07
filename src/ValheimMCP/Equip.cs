using System.Text;

namespace ValheimMCP
{
    /// <summary>
    ///     equip_item / unequip_item: toggle an inventory item the way right-clicking it in the
    ///     inventory screen does, <c>Humanoid.UseItem(inventory, item, fromInventoryGui: true)</c>
    ///     -> <c>Player.ToggleEquipped</c>: items without an equip time switch at once through
    ///     <c>EquipItem</c> / <c>UnequipItem</c> (which unequip whatever held the slot), armour with
    ///     an equip time is queued as the same timed action the player sees. MUST be called on the
    ///     main thread.
    /// </summary>
    internal static class Equip
    {
        public static string Toggle(string query, bool equip)
        {
            var p = Player.m_localPlayer;
            if (p == null) return Json.Error("not_in_game");

            var inv = p.GetInventory();
            ItemDrop.ItemData item = null;
            foreach (var it in inv.GetAllItems())
            {
                if (!Consume.Matches(it, query)) continue;
                // Prefer a copy in the wanted state's opposite: the one the call changes.
                if (item == null || (p.IsItemEquiped(it) != equip && p.IsItemEquiped(item) == equip)) item = it;
            }
            if (item == null) return Json.Error("no item matching '" + query + "' in the inventory");
            if (!item.IsEquipable()) return Json.Error(Consume.PrefabName(item) + " cannot be equipped");

            if (p.IsItemEquiped(item) == equip && !p.IsEquipActionQueued(item))
                return Body(p, item, true);

            // EquipItem's silent refusals, worded.
            if (p.InAttack() || p.InDodge()) return Json.Error("the player is attacking or dodging; try again");
            if (equip)
            {
                if (p.IsSwimming() && !p.IsOnGround()) return Json.Error("cannot equip while swimming");
                if (item.m_shared.m_useDurability && item.m_durability <= 0f)
                    return Json.Error(Consume.PrefabName(item) + " is broken; repair it first");
            }

            p.UseItem(inv, item, true);
            if (p.IsItemEquiped(item) != equip && !p.IsEquipActionQueued(item))
                return Json.Error("the game did not " + (equip ? "equip " : "unequip ") + Consume.PrefabName(item));
            return Body(p, item, false);
        }

        private static string Body(Player p, ItemDrop.ItemData item, bool already)
        {
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"item\":").Append(Json.Str(Consume.PrefabName(item)))
                .Append(",\"name\":").Append(Json.Str(item.m_shared.m_name))
                .Append(",\"slot\":").Append(Json.Str(item.m_shared.m_itemType.ToString()))
                .Append(",\"already\":").Append(already ? "true" : "false")
                .Append(",\"equipped\":").Append(p.IsItemEquiped(item) ? "true" : "false")
                // Timed armour swaps finish after equipDuration seconds unless interrupted.
                .Append(",\"pending\":").Append(p.IsEquipActionQueued(item) ? "true" : "false")
                .Append(",\"equipDuration\":").Append(Containers.N(item.m_shared.m_equipDuration))
                .Append(",\"equippedItems\":[");
            var first = true;
            foreach (var e in p.GetInventory().GetEquippedItems())
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"slot\":").Append(Json.Str(e.m_shared.m_itemType.ToString()))
                    .Append(",\"prefab\":").Append(Json.Str(Consume.PrefabName(e))).Append('}');
            }
            sb.Append("]}");
            return sb.ToString();
        }
    }
}

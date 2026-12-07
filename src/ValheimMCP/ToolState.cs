using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     <c>get_tools</c>: the uses left on every carried item that spends durability on a use, by the
    ///     engine's own drain rules (assembly_valheim):
    ///     <list type="bullet">
    ///         <item>
    ///             Attacks drain in <c>Attack.OnAttackTrigger</c>, by the attack's <c>m_attackType</c>:
    ///             Horizontal/Vertical (<c>DoMeleeAttack</c>) drain <c>m_useDurabilityDrain</c> only when the
    ///             swing hit something; Area (<c>DoAreaAttack</c>) drains a flat 1 only when it hit. Both cast
    ///             against <c>m_attackMaskTerrain</c> when the attack's <c>m_hitTerrain</c> is set, else
    ///             <c>m_attackMask</c>, so terrain counts as a hit only for attacks with that flag. Projectile (<c>ProjectileAttackTriggered</c>) drains <c>m_useDurabilityDrain</c> per
    ///             shot; None (<c>DoNonAttack</c>) drains <c>m_useDurabilityDrain</c> per use; TriggerProjectile
    ///             has no case there and drains nothing. Each drain is scaled by <c>Game.m_durabilityRate</c>.
    ///         </item>
    ///         <item>
    ///             A build tool (<c>m_buildPieces</c> set) puts the player in place mode
    ///             (<c>Humanoid.SetupEquipment</c> -> <c>Player.SetPlaceMode</c>), where
    ///             <c>Player.PlayerAttackInput</c> returns before attacking, so it has no attack uses. In
    ///             <c>Player.UpdatePlacement</c> a successful placement and a successful removal with the
    ///             Remove button drain <c>Player.GetPlaceDurability</c> * <c>Game.m_durabilityRate</c>; a
    ///             removal with the tool's remove piece selected calls <c>RemovePiece</c> without draining; a repair
    ///             (<c>Player.Repair</c>) drains <c>m_useDurabilityDrain</c> * <c>Game.m_durabilityRate</c>.
    ///         </item>
    ///     </list>
    ///     MUST be called on the main thread.
    /// </summary>
    internal static class ToolState
    {
        // Player.GetPlaceDurability is private: m_useDurabilityDrain reduced by the placement skill.
        private static readonly MethodInfo PlayerGetPlaceDurability = AccessTools.Method(typeof(Player), "GetPlaceDurability");

        private sealed class Use
        {
            public float PerUse;
            public string Note;
        }

        public static string Read(Dictionary<string, object> args)
        {
            var p = Player.m_localPlayer;
            if (p == null) return Json.Error("not in game");

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"tools\":[");
            var first = true;
            string lowPrefab = null, lowKind = null;
            var lowLeft = -1;
            foreach (var item in p.GetInventory().GetAllItems())
            {
                var shared = item.m_shared;
                if (!shared.m_useDurability) continue;
                Use attack = null, secondary = null, place = null;
                if (shared.m_buildPieces != null)
                {
                    place = PlaceUse(p, item);
                }
                else
                {
                    // ItemData.HavePrimaryAttack / HaveSecondaryAttack: an attack exists when it has an animation.
                    if (item.HavePrimaryAttack()) attack = AttackUse(item, shared.m_attack);
                    if (item.HaveSecondaryAttack()) secondary = AttackUse(item, shared.m_secondaryAttack);
                }
                if (attack == null && secondary == null && place == null) continue;

                var prefab = item.m_dropPrefab != null ? item.m_dropPrefab.name : null;
                var durability = item.m_durability;
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"item\":").Append(Json.Str(Localize(shared.m_name)))
                    .Append(",\"prefab\":").Append(Json.Str(prefab))
                    .Append(",\"equipped\":").Append(item.m_equipped ? "true" : "false")
                    .Append(",\"durability\":").Append(Containers.N(durability))
                    .Append(",\"maxDurability\":").Append(Containers.N(item.GetMaxDurability()))
                    // Humanoid.EquipItem refuses an item with m_useDurability and m_durability <= 0.
                    .Append(",\"broken\":").Append(durability <= 0f ? "true" : "false")
                    .Append(",\"uses\":{\"attack\":").Append(UseJson(attack, durability, prefab, "attack", ref lowPrefab, ref lowKind, ref lowLeft))
                    .Append(",\"secondary\":").Append(UseJson(secondary, durability, prefab, "secondary", ref lowPrefab, ref lowKind, ref lowLeft))
                    .Append(",\"place\":").Append(UseJson(place, durability, prefab, "place", ref lowPrefab, ref lowKind, ref lowLeft))
                    .Append("}}");
            }
            sb.Append("],\"lowest\":");
            if (lowLeft < 0) sb.Append("null");
            else
                sb.Append("{\"prefab\":").Append(Json.Str(lowPrefab))
                    .Append(",\"kind\":").Append(Json.Str(lowKind))
                    .Append(",\"left\":").Append(Containers.N(lowLeft)).Append('}');
            sb.Append('}');
            return sb.ToString();
        }

        private static Use AttackUse(ItemDrop.ItemData item, Attack a)
        {
            if (a == null) return null;
            var rate = Game.m_durabilityRate;
            var drain = item.m_shared.m_useDurabilityDrain;
            Use use;
            switch (a.m_attackType)
            {
                case Attack.AttackType.Horizontal:
                case Attack.AttackType.Vertical:
                    // Attack.DoMeleeAttack: drained once per trigger when the hit list is not empty; the
                    // cast mask includes terrain only when m_hitTerrain is set.
                    use = new Use { PerUse = drain * rate, Note = HitNote("swing", a) };
                    break;
                case Attack.AttackType.Area:
                    // Attack.DoAreaAttack: a flat 1 (not m_useDurabilityDrain) when nrOfHits > 0.
                    // Same m_hitTerrain mask choice as the melee cast.
                    use = new Use { PerUse = 1f * rate, Note = HitNote("area attack", a) };
                    break;
                case Attack.AttackType.Projectile:
                    // Attack.ProjectileAttackTriggered: drained per shot, hit or miss.
                    use = new Use { PerUse = drain * rate, Note = "drained per shot fired, hit or miss" };
                    break;
                case Attack.AttackType.None:
                    // Attack.DoNonAttack: drained on every use.
                    use = new Use { PerUse = drain * rate, Note = null };
                    break;
                default:
                    // TriggerProjectile: Attack.OnAttackTrigger has no case for it, so nothing drains.
                    use = new Use { PerUse = 0f, Note = "the engine drains no durability for this attack type (" + a.m_attackType + ")" };
                    break;
            }
            use.Note = WithTimeDrain(item, use.Note);
            return use;
        }

        private static Use PlaceUse(Player p, ItemDrop.ItemData item)
        {
            if (!(PlayerGetPlaceDurability?.Invoke(p, new object[] { item }) is float wear)) return null;
            var repair = item.m_shared.m_useDurabilityDrain * Game.m_durabilityRate;
            return new Use
            {
                PerUse = wear * Game.m_durabilityRate,
                Note = WithTimeDrain(item, "drained per piece placed and per piece removed with the Remove button " +
                                           "(middle click), only when it succeeds; removing with the tool's remove " +
                                           "piece selected drains nothing; a repair drains " + Containers.N(repair))
            };
        }

        // Attack.m_hitTerrain picks m_attackMaskTerrain over m_attackMask for the melee and area casts.
        private static string HitNote(string what, Attack a)
        {
            return a.m_hitTerrain
                ? "drained only when the " + what + " hits something (terrain, rock, tree, piece or creature); a miss costs nothing"
                : "drained only when the " + what + " hits something other than terrain (this attack does not hit terrain); a miss costs nothing";
        }

        // Humanoid.DrainEquipedItemDurability: m_durabilityDrain per second while equipped (torches).
        private static string WithTimeDrain(ItemDrop.ItemData item, string note)
        {
            if (item.m_shared.m_durabilityDrain <= 0f) return note;
            var extra = "also drains " + Containers.N(item.m_shared.m_durabilityDrain * Game.m_durabilityRate) +
                        " per second while equipped";
            return note == null ? extra : note + "; " + extra;
        }

        private static string UseJson(Use use, float durability, string prefab, string kind,
            ref string lowPrefab, ref string lowKind, ref int lowLeft)
        {
            if (use == null) return "null";
            string left;
            if (use.PerUse > 0f)
            {
                var n = Mathf.FloorToInt(Mathf.Max(0f, durability) / use.PerUse);
                left = Containers.N(n);
                if (lowLeft < 0 || n < lowLeft)
                {
                    lowLeft = n;
                    lowPrefab = prefab;
                    lowKind = kind;
                }
            }
            else
            {
                left = "null";
            }
            return "{\"perUse\":" + Containers.N(use.PerUse) + ",\"left\":" + left + ",\"note\":" + Json.Str(use.Note) + "}";
        }

        private static string Localize(string token)
        {
            return Localization.instance != null ? Localization.instance.Localize(token) : token;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     interact / set_portal_tag, and the target lookup the piece tools share.
    ///
    ///     <c>interact</c> does what pressing Use on the object under the crosshair does,
    ///     <c>Player.Interact(go, hold, alt)</c>: refused while attacking or dodging, the object
    ///     must be within <see cref="InteractReach" />, and the call is
    ///     <c>Interactable.Interact(player, hold, alt)</c> followed by the interact animation when it
    ///     returns true. With an item it is the hotbar / "use item on" path of
    ///     <c>Humanoid.UseItem(inv, item, fromInventoryGui: false)</c>, which hands the item to the
    ///     hovered <c>Interactable.UseItem</c>. The objects decide everything else themselves
    ///     (ward access, ownership RPCs, costs), exactly as for a human. Objects whose Use opens a
    ///     window the agent cannot drive (signs, portal tags, chests, crafting stations, traders) are
    ///     refused with the tool that covers them. Center-screen messages the game shows during the
    ///     call are returned. MUST be called on the main thread.
    /// </summary>
    [HarmonyPatch]
    internal static class Interaction
    {
        public const float PointMatchDistance = 1.5f;
        public const int PortalTagLimit = 10; // TeleportWorld.Interact: TextInput.RequestText(this, ..., 10)

        private static readonly MethodInfo DoInteractAnimation =
            AccessTools.Method(typeof(Humanoid), "DoInteractAnimation", new[] { typeof(GameObject) });

        private static readonly AccessTools.FieldRef<Player, float> LastHoverInteractTimeRef =
            AccessTools.FieldRefAccess<Player, float>("m_lastHoverInteractTime");

        // Messages the game shows to the local player while a tool call runs (main thread only).
        private static List<string> _captured;

        // ---- targets ----

        /// <summary>
        ///     The loaded object named by a get_nearby id, or the nearest loaded networked object
        ///     with a component of type <typeparamref name="T" /> within <see cref="PointMatchDistance" />
        ///     of a point. Returns an error JSON or null.
        /// </summary>
        public static string Resolve<T>(Player p, string id, Vector3? point, out GameObject go) where T : class
        {
            go = null;
            if (id != null)
            {
                var parts = id.Split(':');
                if (parts.Length != 2 ||
                    !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var user) ||
                    !uint.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                    return Err("not_found", id + " is not an id from get_nearby (\"<userID>:<id>\")");
                go = ZNetScene.instance != null ? ZNetScene.instance.FindInstance(new ZDOID(user, n)) : null;
                if (go == null)
                {
                    var known = Containers.KnownZdoPosition(id);
                    return known.HasValue
                        ? Err("not_loaded", id + " is " + Containers.N(Vector3.Distance(p.transform.position, known.Value)) +
                                            " m away and not loaded")
                        : Err("not_found", id + " is not a known object id");
                }
                return null;
            }

            var best = float.MaxValue;
            foreach (var c in UnityEngine.Object.FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
            {
                if (!(c is T)) continue;
                var view = c.GetComponentInParent<ZNetView>();
                if (view == null || !view.IsValid()) continue;
                var d = Vector3.Distance(c.transform.position, point.Value);
                if (d > PointMatchDistance || d >= best) continue;
                best = d;
                go = view.gameObject;
            }
            return go == null
                ? Err("not_found", "no " + typeof(T).Name + " within " + Containers.N(PointMatchDistance) + " m of the point")
                : null;
        }

        public static string IdOf(GameObject go)
        {
            var view = go.GetComponentInParent<ZNetView>();
            return view != null && view.IsValid() ? Containers.Id(view.GetZDO()) : null;
        }

        public static string PrefabOf(GameObject go)
        {
            var view = go.GetComponentInParent<ZNetView>();
            var prefab = view != null && view.IsValid() && ZNetScene.instance != null
                ? ZNetScene.instance.GetPrefab(view.GetZDO().GetPrefab())
                : null;
            return prefab != null ? prefab.name : go.name.Replace("(Clone)", "");
        }

        /// <summary>The player-side guards of Player.Interact, plus reach. Error JSON or null.</summary>
        public static string Guard(Player p, GameObject target)
        {
            if (p.IsDead()) return Err("dead", null);
            if (p.IsTeleporting()) return Err("teleporting", null);
            if (p.InAttack() || p.InDodge()) return Err("busy_player", "the player is attacking or dodging; try again");
            if (!InteractReach.InRange(p, target, out var d, out var reach))
                return Err("too_far", Containers.N(d) + " m from the player's eye (reach " + Containers.N(reach) +
                                      " m); walk to it first");
            return null;
        }

        // ---- message capture ----

        public static void BeginCapture()
        {
            _captured = new List<string>();
        }

        public static string EndCapture()
        {
            var sb = new StringBuilder("[");
            if (_captured != null)
                for (var i = 0; i < _captured.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(Json.Str(_captured[i]));
                }
            _captured = null;
            return sb.Append(']').ToString();
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Player), nameof(Player.Message))]
        private static void Player_Message_Prefix(Player __instance, MessageHud.MessageType type, string msg, int amount)
        {
            if (_captured == null || __instance != Player.m_localPlayer || string.IsNullOrEmpty(msg)) return;
            var text = Localization.instance != null ? Localization.instance.Localize(msg) : msg;
            text = Containers.RichTextTag.Replace(text, "").Trim();
            if (amount > 0) text += " x" + amount.ToString(CultureInfo.InvariantCulture);
            _captured.Add(text);
        }

        // ---- interact ----

        public static string Interact(string id, Vector3? point, string part, bool alt, bool hold, string useItem)
        {
            var p = Player.m_localPlayer;
            if (p == null) return Err("not_in_game", null);
            var err = Resolve<Interactable>(p, id, point, out var root);
            if (err != null) return err;

            err = PickInteractable(root, part, out var target);
            if (err != null) return err;
            var targetGo = ((MonoBehaviour)target).gameObject;

            var refused = Refused(target, alt);
            if (refused != null) return Err("use_other_tool", refused);
            err = Guard(p, targetGo);
            if (err != null) return err;

            ItemDrop.ItemData item = null;
            if (useItem != null)
            {
                foreach (var it in p.GetInventory().GetAllItems())
                    if (Consume.Matches(it, useItem))
                    {
                        item = it;
                        break;
                    }
                if (item == null) return Err("no_item", "no item matching '" + useItem + "' in the inventory");
            }
            // Player.Interact ignores a held Use within 0.2 s of the last interaction.
            if (hold && Time.time - LastHoverInteractTimeRef(p) < 0.2f)
                return Err("too_soon", "a held interaction repeats at most every 0.2 s");

            BeginCapture();
            bool done;
            try
            {
                done = item != null ? UseItemOn(p, target, item) : Use(p, target, hold, alt);
            }
            catch (Exception)
            {
                EndCapture();
                throw;
            }
            var messages = EndCapture();

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"id\":").Append(Json.Str(IdOf(root)))
                .Append(",\"prefab\":").Append(Json.Str(PrefabOf(root)))
                .Append(",\"part\":").Append(Json.Str(PartName(target)))
                .Append(",\"action\":").Append(Json.Str(item != null ? "useItem" : alt ? "alt" : hold ? "hold" : "use"))
                .Append(",\"item\":").Append(Json.Str(item != null ? Consume.PrefabName(item) : null))
                .Append(",\"accepted\":").Append(done ? "true" : "false")
                .Append(",\"messages\":").Append(messages)
                .Append(",\"hover\":").Append(Json.Str(root != null ? NearbyState.Hover(targetGo) : null))
                .Append('}');
            return sb.ToString();
        }

        /// <summary>Player.Interact's call on an object already checked by <see cref="Guard" />.</summary>
        public static bool Use(Player p, Interactable target, bool hold, bool alt)
        {
            LastHoverInteractTimeRef(p) = Time.time;
            var done = target.Interact(p, hold, alt);
            if (done) DoInteractAnimation?.Invoke(p, new object[] { ((MonoBehaviour)target).gameObject });
            return done;
        }

        /// <summary>Humanoid.UseItem's hovered-object branch on an object already checked by <see cref="Guard" />.</summary>
        public static bool UseItemOn(Player p, Interactable target, ItemDrop.ItemData item)
        {
            var done = target.UseItem(p, item);
            if (done) DoInteractAnimation?.Invoke(p, new object[] { ((MonoBehaviour)target).gameObject });
            return done;
        }

        // The Interactable a player would aim at: the root's own one, else the only one below it,
        // else the one whose GameObject name or component type contains `part`.
        private static string PickInteractable(GameObject root, string part, out Interactable target)
        {
            target = null;
            var all = new List<Interactable>();
            foreach (var mb in root.GetComponentsInChildren<MonoBehaviour>())
                if (mb is Interactable i && mb.enabled) all.Add(i);
            if (all.Count == 0) return Err("no_interactable", PrefabOf(root) + " has nothing to use");
            if (part != null)
            {
                foreach (var i in all)
                {
                    var mb = (MonoBehaviour)i;
                    if (mb.gameObject.name.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        mb.GetType().Name.Equals(part, StringComparison.OrdinalIgnoreCase))
                    {
                        target = i;
                        return null;
                    }
                }
                return Err("no_interactable", "no part matching '" + part + "' (parts: " + PartList(all) + ")");
            }
            var own = root.GetComponent<Interactable>();
            if (own != null && ((MonoBehaviour)own).enabled)
            {
                target = own;
                return null;
            }
            if (all.Count == 1)
            {
                target = all[0];
                return null;
            }
            return Err("ambiguous_part", PrefabOf(root) + " has several usable parts; pass 'part' (parts: " + PartList(all) + ")");
        }

        private static string PartList(List<Interactable> all)
        {
            var names = new List<string>();
            foreach (var i in all) names.Add(PartName(i));
            return string.Join(", ", names);
        }

        private static string PartName(Interactable i)
        {
            var mb = (MonoBehaviour)i;
            return mb.GetType().Name + ":" + mb.gameObject.name.Replace("(Clone)", "");
        }

        // Use opens a window here that only a human can fill in; the named tool does the same job.
        private static string Refused(Interactable i, bool alt)
        {
            switch (i)
            {
                case Sign _: return "signs: use set_sign";
                case TeleportWorld _: return "portal tags: use set_portal_tag";
                case Container _: return "containers: use get_containers and transfer_items";
                case CraftingStation _: return "crafting stations: use craft";
                case Trader _: return "traders open the store window, which the agent cannot drive";
                case RuneStone _: return "runestones open a text window the agent cannot close";
                case Tameable _ when alt: return "renaming a tame opens a text dialog, which the agent cannot fill in";
                default: return null;
            }
        }

        // ---- set_portal_tag ----

        /// <summary>
        ///     The portal's tag dialog without the dialog: <c>TeleportWorld.Interact</c>'s ward check
        ///     and reach, the dialog's 10-character limit, then <c>TeleportWorld.SetText</c> (what
        ///     confirming the dialog calls), which sends <c>RPC_SetTag</c> to the owner; the portal
        ///     relinks to the other portal with the same tag as when a player types it.
        /// </summary>
        public static string SetPortalTag(string id, Vector3? point, string tag)
        {
            var p = Player.m_localPlayer;
            if (p == null) return Err("not_in_game", null);
            var err = Resolve<TeleportWorld>(p, id, point, out var root);
            if (err != null) return err;
            var portal = root.GetComponentInChildren<TeleportWorld>();
            if (portal == null) return Err("not_found", PrefabOf(root) + " is not a portal");
            if (tag.Length > PortalTagLimit)
                return Err("too_long", "a portal tag holds at most " + PortalTagLimit + " characters");
            err = Guard(p, portal.gameObject);
            if (err != null) return err;
            if (!PrivateArea.CheckAccess(portal.transform.position, 0f, false))
                return Err("no_access", "the portal is inside a ward the player has no access to");
            var old = portal.GetText();
            portal.SetText(tag);
            return "{\"ok\":true,\"id\":" + Json.Str(IdOf(root)) + ",\"pos\":" + Containers.Vec(portal.transform.position) +
                   ",\"old\":" + Json.Str(old) + ",\"new\":" + Json.Str(tag) + "}";
        }

        public static string Err(string error, string detail)
        {
            return "{\"ok\":false,\"error\":" + Json.Str(error) + ",\"detail\":" + Json.Str(detail) + "}";
        }
    }
}

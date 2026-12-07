using System;
using System.Globalization;
using System.Reflection;
using BepInEx.Bootstrap;

namespace ValheimMCP
{
    /// <summary>
    ///     Target lock by the separate BallisticLock mod (rkmax.ballisticlock). While a creature is
    ///     locked that mod aims thrown spears, staff shots and bombs at it, so the <c>swing</c> tool
    ///     hits it. It is a soft dependency: its <c>BallisticLock.LockApi</c> is looked up through the
    ///     BepInEx chainloader and called by reflection, so this plugin loads and runs without it and
    ///     the tools answer with an error. MUST be called on the main thread.
    /// </summary>
    internal static class Targeting
    {
        private const string BallisticLockGuid = "rkmax.ballisticlock";
        private const string NotInstalled = "the BallisticLock mod (" + BallisticLockGuid + ") is not installed";

        private static MethodInfo _lock;
        private static MethodInfo _release;
        private static MethodInfo _state;

        // id is a get_nearby id, "<userID>:<id>".
        public static string Lock(string id)
        {
            if (Player.m_localPlayer == null) return Json.Error("not_in_game");
            if (!Bind()) return Json.Error(NotInstalled);

            var parts = id.Split(':');
            if (parts.Length != 2 ||
                !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var userId) ||
                !uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var uid))
                return Json.Error("id must look like '<userID>:<id>', as in get_nearby");

            var err = (string)_lock.Invoke(null, new object[] { userId, uid });
            if (err != null) return Json.Error(err);
            return "{\"ok\":true,\"state\":" + (string)_state.Invoke(null, null) + "}";
        }

        public static string Release()
        {
            if (!Bind()) return Json.Error(NotInstalled);
            _release.Invoke(null, null);
            return "{\"ok\":true}";
        }

        public static string State()
        {
            if (!Bind()) return Json.Error(NotInstalled);
            return "{\"ok\":true,\"state\":" + (string)_state.Invoke(null, null) + "}";
        }

        // Finds LockApi once the BallisticLock plugin is loaded; false while it is absent.
        private static bool Bind()
        {
            if (_lock != null) return true;
            if (!Chainloader.PluginInfos.TryGetValue(BallisticLockGuid, out var info) || info.Instance == null)
                return false;
            var api = info.Instance.GetType().Assembly.GetType("BallisticLock.LockApi");
            var lck = api?.GetMethod("Lock", new[] { typeof(long), typeof(uint) });
            var release = api?.GetMethod("Release", Type.EmptyTypes);
            var state = api?.GetMethod("State", Type.EmptyTypes);
            if (lck == null || release == null || state == null)
            {
                Plugin.Log.LogWarning("BallisticLock is loaded but its LockApi does not match; target tools are off.");
                return false;
            }
            _lock = lck;
            _release = release;
            _state = state;
            return true;
        }
    }
}

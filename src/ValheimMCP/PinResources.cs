using System.Reflection;
using BepInEx.Bootstrap;

namespace ValheimMCP
{
    /// <summary>
    ///     Resource and place pins kept by the separate ResourcePins mod (rkmax.resourcepins). It is a
    ///     soft dependency: its <c>ResourcePins.ResourceApi</c> is looked up through the BepInEx
    ///     chainloader and called by reflection, so this plugin loads and runs without it and the tool
    ///     answers with an error. MUST be called on the main thread.
    /// </summary>
    internal static class PinResources
    {
        public const float DefaultRadius = 100f;
        public const float MaxRadius = 500f;

        private const string ResourcePinsGuid = "rkmax.resourcepins";
        private const string NotInstalled = "the ResourcePins mod (" + ResourcePinsGuid + ") is not installed";

        private static MethodInfo _query;

        // x or z NaN: the player's position.
        public static string Query(float x, float z, float radius, string filter)
        {
            var p = Player.m_localPlayer;
            if (p == null) return Json.Error("not_in_game");
            if (!Bind()) return Json.Error(NotInstalled);

            var pos = p.transform.position;
            if (float.IsNaN(x) || float.IsNaN(z))
            {
                x = pos.x;
                z = pos.z;
            }
            // The mod answers its own {"error":...} JSON, returned as is.
            return (string)_query.Invoke(null, new object[] { x, z, radius, filter ?? "" });
        }

        // Finds ResourceApi once the ResourcePins plugin is loaded; false while it is absent.
        private static bool Bind()
        {
            if (_query != null) return true;
            if (!Chainloader.PluginInfos.TryGetValue(ResourcePinsGuid, out var info) || info.Instance == null)
                return false;
            var api = info.Instance.GetType().Assembly.GetType("ResourcePins.ResourceApi");
            var query = api?.GetMethod("Query",
                new[] { typeof(float), typeof(float), typeof(float), typeof(string) });
            if (query == null)
            {
                Plugin.Log.LogWarning("ResourcePins is loaded but its ResourceApi does not match; get_resources is off.");
                return false;
            }
            _query = query;
            return true;
        }
    }
}

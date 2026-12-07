using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using BepInEx.Bootstrap;

namespace ValheimMCP
{
    /// <summary>
    ///     Route lines on the map, drawn by the separate RouteLines mod (rkmax.routelines). It is a
    ///     soft dependency: its <c>RouteLines.RouteApi</c> is looked up through the BepInEx chainloader
    ///     and called by reflection, so this plugin loads and runs without it and the route tools
    ///     answer with an error. MUST be called on the main thread.
    /// </summary>
    internal static class Routes
    {
        private const string RouteLinesGuid = "rkmax.routelines";
        private const string NotInstalled = "the RouteLines mod (" + RouteLinesGuid + ") is not installed";

        private static MethodInfo _draw;
        private static MethodInfo _clear;
        private static MethodInfo _clearAll;
        private static MethodInfo _list;

        // ---- draw_route ----

        public static string Draw(string name, float[] xz, string color, string label)
        {
            if (Player.m_localPlayer == null || Minimap.instance == null) return Json.Error("not_in_game");
            if (!Bind()) return Json.Error(NotInstalled);

            var err = (string)_draw.Invoke(null, new object[] { name, xz, color, label });
            if (err != null) return Json.Error(err);
            foreach (var r in ListRaw())
                if ((string)r["name"] == name)
                    return "{\"ok\":true,\"route\":" + RouteJson(r) + "}";
            return Json.Error("route was not stored");
        }

        // ---- clear_route ----

        public static string Clear(string name)
        {
            if (!Bind()) return Json.Error(NotInstalled);

            var cleared = new List<string>();
            var notFound = new List<string>();
            if (name == null)
                cleared.AddRange((string[])_clearAll.Invoke(null, null));
            else if ((bool)_clear.Invoke(null, new object[] { name }))
                cleared.Add(name);
            else
                notFound.Add(name);
            return "{\"ok\":true,\"cleared\":" + Json.Array(cleared) + ",\"notFound\":" + Json.Array(notFound) + "}";
        }

        // ---- list_routes ----

        public static string List()
        {
            if (!Bind()) return Json.Error(NotInstalled);

            var sb = new StringBuilder("{\"ok\":true,\"routes\":[");
            var first = true;
            foreach (var r in ListRaw())
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append(RouteJson(r));
            }
            return sb.Append("]}").ToString();
        }

        private static IEnumerable<IDictionary<string, object>> ListRaw()
        {
            foreach (var o in (IEnumerable)_list.Invoke(null, null))
                yield return (IDictionary<string, object>)o;
        }

        private static string RouteJson(IDictionary<string, object> r)
        {
            return "{\"name\":" + Json.Str((string)r["name"]) +
                   ",\"color\":" + Json.Str((string)r["color"]) +
                   ",\"label\":" + Json.Str((string)r["label"]) +
                   ",\"points\":" + ((int)r["points"]).ToString(CultureInfo.InvariantCulture) +
                   ",\"length\":" + N(r["length"]) +
                   ",\"start\":{\"x\":" + N(r["startX"]) + ",\"z\":" + N(r["startZ"]) + "}" +
                   ",\"end\":{\"x\":" + N(r["endX"]) + ",\"z\":" + N(r["endZ"]) + "}}";
        }

        private static string N(object v)
        {
            return ((float)v).ToString("0.###", CultureInfo.InvariantCulture);
        }

        // Finds RouteApi once the RouteLines plugin is loaded; false while it is absent.
        private static bool Bind()
        {
            if (_list != null) return true;
            if (!Chainloader.PluginInfos.TryGetValue(RouteLinesGuid, out var info) || info.Instance == null)
                return false;
            var api = info.Instance.GetType().Assembly.GetType("RouteLines.RouteApi");
            if (api == null) return false;
            var draw = api.GetMethod("Draw", new[] { typeof(string), typeof(float[]), typeof(string), typeof(string) });
            var clear = api.GetMethod("Clear", new[] { typeof(string) });
            var clearAll = api.GetMethod("ClearAll", Type.EmptyTypes);
            var list = api.GetMethod("List", Type.EmptyTypes);
            if (draw == null || clear == null || clearAll == null || list == null)
            {
                Plugin.Log.LogWarning("RouteLines is loaded but its RouteApi does not match; route tools are off.");
                return false;
            }
            _draw = draw;
            _clear = clear;
            _clearAll = clearAll;
            _list = list;
            return true;
        }
    }
}

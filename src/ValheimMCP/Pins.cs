using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     Map pins of the local player (the ones the game saves with the character) and the
    ///     map ping. Pins go through <c>Minimap.AddPin</c> / <c>Minimap.RemovePin</c>, so they
    ///     show up on the map at once and are written to the character file by the game's own
    ///     save. The ping goes through <c>Chat.SendPing</c>, the same RPC the map's ping uses,
    ///     so every player sees it. MUST be called on the main thread.
    /// </summary>
    internal static class Pins
    {
        public const int MaxPinsPerCall = 50;
        private const int MaxListed = 500;

        // A pin counts as already there when one with the same name and type sits this
        // close (Minimap.HaveSimilarPin uses the same 1 m).
        private const float SimilarPinDistance = 1f;

        private static readonly AccessTools.FieldRef<Minimap, List<Minimap.PinData>> PinsRef =
            AccessTools.FieldRefAccess<Minimap, List<Minimap.PinData>>("m_pins");

        // The icons the map's pin picker offers, by the names the tools take.
        private static readonly Dictionary<string, Minimap.PinType> TypesByName =
            new Dictionary<string, Minimap.PinType>(StringComparer.OrdinalIgnoreCase)
            {
                { "fire", Minimap.PinType.Icon0 },
                { "house", Minimap.PinType.Icon1 },
                { "hammer", Minimap.PinType.Icon2 },
                { "dot", Minimap.PinType.Icon3 },
                { "portal", Minimap.PinType.Icon4 }
            };

        public static readonly string[] TypeNames = { "fire", "house", "hammer", "dot", "portal" };

        public struct PinSpec
        {
            public string Name;
            public float X;
            public float Z;
            public Minimap.PinType Type;
        }

        public static bool TryParseType(string name, out Minimap.PinType type)
        {
            return TypesByName.TryGetValue(name, out type);
        }

        // ---- get_pins ----

        public static string GetPins(string nameFilter, float? x, float? z, float radius)
        {
            var p = Player.m_localPlayer;
            if (p == null || Minimap.instance == null) return Json.Error("not_in_game");

            var origin = x.HasValue && z.HasValue ? new Vector3(x.Value, 0f, z.Value) : p.transform.position;
            var hits = new List<KeyValuePair<float, Minimap.PinData>>();
            foreach (var pin in PinsRef(Minimap.instance))
            {
                if (!pin.m_save) continue;
                if (nameFilter != null && pin.m_name.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                var d = Utils.DistanceXZ(origin, pin.m_pos);
                if (radius > 0f && d > radius) continue;
                hits.Add(new KeyValuePair<float, Minimap.PinData>(d, pin));
            }
            hits.Sort((a, b) => a.Key.CompareTo(b.Key));

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"total\":").Append(N(hits.Count)).Append(",\"pins\":[");
            for (var i = 0; i < hits.Count && i < MaxListed; i++)
            {
                var pin = hits[i].Value;
                if (i > 0) sb.Append(',');
                sb.Append("{\"name\":").Append(Json.Str(pin.m_name))
                    .Append(",\"type\":").Append(Json.Str(TypeName(pin.m_type)))
                    .Append(",\"x\":").Append(N(pin.m_pos.x))
                    .Append(",\"z\":").Append(N(pin.m_pos.z))
                    .Append(",\"distance\":").Append(N(hits[i].Key))
                    .Append(",\"checked\":").Append(B(pin.m_checked))
                    .Append(",\"shared\":").Append(B(pin.m_ownerID != 0L)).Append('}');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        // ---- add_pin ----

        public static string AddPins(List<PinSpec> specs)
        {
            if (Player.m_localPlayer == null || Minimap.instance == null) return Json.Error("not_in_game");

            var pins = PinsRef(Minimap.instance);
            var added = new List<string>();
            var skipped = new List<string>();
            foreach (var s in specs)
            {
                var pos = new Vector3(s.X, 0f, s.Z);
                var entry = "{\"name\":" + Json.Str(s.Name) + ",\"x\":" + N(s.X) + ",\"z\":" + N(s.Z) + "}";
                if (pins.Exists(pin => pin.m_save && pin.m_name == s.Name && pin.m_type == s.Type &&
                                       Utils.DistanceXZ(pos, pin.m_pos) < SimilarPinDistance))
                {
                    skipped.Add(entry);
                    continue;
                }
                Minimap.instance.AddPin(pos, s.Type, s.Name, true, false);
                added.Add(entry);
            }
            return "{\"ok\":true,\"added\":[" + string.Join(",", added) + "],\"skipped\":[" +
                   string.Join(",", skipped) + "]}";
        }

        // ---- remove_pin ----

        public static string RemovePins(List<string> names)
        {
            if (Player.m_localPlayer == null || Minimap.instance == null) return Json.Error("not_in_game");

            var pins = PinsRef(Minimap.instance);
            var removed = new List<string>();
            var notFound = new List<string>();
            foreach (var name in names)
            {
                var matches = pins.FindAll(pin => pin.m_save && pin.m_name == name);
                if (matches.Count == 0)
                {
                    notFound.Add(Json.Str(name));
                    continue;
                }
                foreach (var pin in matches)
                {
                    Minimap.instance.RemovePin(pin);
                    removed.Add("{\"name\":" + Json.Str(pin.m_name) + ",\"x\":" + N(pin.m_pos.x) +
                                ",\"z\":" + N(pin.m_pos.z) + "}");
                }
            }
            return "{\"ok\":true,\"removed\":[" + string.Join(",", removed) + "],\"notFound\":[" +
                   string.Join(",", notFound) + "]}";
        }

        // ---- ping ----

        public static string Ping(float x, float z)
        {
            if (Player.m_localPlayer == null || Chat.instance == null) return Json.Error("not_in_game");
            Chat.instance.SendPing(new Vector3(x, 0f, z));
            return "{\"ok\":true,\"x\":" + N(x) + ",\"z\":" + N(z) + "}";
        }

        // ---- pin lookup for ping / move_to ----

        /// <summary>
        ///     Position of the saved pin named <paramref name="name" />: an exact match first,
        ///     else the only case-insensitive one. Returns an error message or null.
        /// </summary>
        public static string Resolve(string name, out Vector3 pos)
        {
            pos = Vector3.zero;
            if (Player.m_localPlayer == null || Minimap.instance == null) return "not_in_game";

            var pins = PinsRef(Minimap.instance);
            var matches = pins.FindAll(pin => pin.m_save && pin.m_name == name);
            if (matches.Count == 0)
                matches = pins.FindAll(pin =>
                    pin.m_save && string.Equals(pin.m_name, name, StringComparison.OrdinalIgnoreCase));
            if (matches.Count == 0) return "pin not found: " + name;
            if (matches.Count > 1) return "ambiguous pin: " + matches.Count + " pins are named " + name;
            pos = matches[0].m_pos;
            return null;
        }

        private static string TypeName(Minimap.PinType type)
        {
            foreach (var kv in TypesByName)
                if (kv.Value == type)
                    return kv.Key;
            return type.ToString();
        }

        // ---- JSON value helpers (culture-invariant; non-finite -> null) ----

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
    }
}

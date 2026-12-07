using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     Live per-object extras for <c>get_nearby</c>: the hover text a player sees under the
    ///     crosshair (<c>Hoverable.GetHoverText</c>), a piece's health
    ///     (<c>WearNTear.GetHealthPercentage</c>) and the state of processing stations read from
    ///     the same ZDO keys and private getters the stations use for their own hover text.
    ///     MUST be called on the main thread.
    /// </summary>
    internal static class NearbyState
    {
        private const int MaxHoverLength = 300;

        private static readonly MethodInfo FermenterStatus = AccessTools.Method(typeof(Fermenter), "GetStatus");
        private static readonly MethodInfo FermenterContentName = AccessTools.Method(typeof(Fermenter), "GetContentName");
        private static readonly MethodInfo FermenterTime = AccessTools.Method(typeof(Fermenter), "GetFermentationTime");
        private static readonly MethodInfo BeehiveHoney = AccessTools.Method(typeof(Beehive), "GetHoneyLevel");
        private static readonly MethodInfo CookingSlot = AccessTools.Method(typeof(CookingStation), "GetSlot");

        /// <summary>The object's hover text with rich-text tags removed, or null.</summary>
        public static string Hover(GameObject go)
        {
            var h = go.GetComponent<Hoverable>() ?? go.GetComponentInChildren<Hoverable>();
            if (h == null) return null;
            string text;
            try { text = h.GetHoverText(); }
            catch (Exception) { return null; }
            if (string.IsNullOrEmpty(text)) return null;
            text = Containers.RichTextTag.Replace(text, "").Trim();
            return text.Length > MaxHoverLength ? text.Substring(0, MaxHoverLength) : text;
        }

        /// <summary>",\"healthRatio\":..." for a WearNTear piece (0..1), else "".</summary>
        public static string PieceHealth(GameObject go)
        {
            var wnt = go.GetComponent<WearNTear>();
            return wnt == null ? "" : ",\"healthRatio\":" + Containers.N(wnt.GetHealthPercentage());
        }

        /// <summary>",\"station\":{...}" for crafting stations, smelters, fermenters, beehives, cooking stations, fires and portals, else "".</summary>
        public static string Station(GameObject go, ZDO zdo)
        {
            var sb = new StringBuilder();
            if (go.GetComponent<CraftingStation>() is CraftingStation cr)
            {
                // CraftingStation.GetLevel (1 + extensions), m_canRepair, CheckUsable (roof, cover, fire; use
                // distance is not part of it). Reason words come from CheckUsable's own message keys.
                var player = Player.m_localPlayer;
                string why = null;
                var usable = player != null && RepairStatus.Usable(cr, player, out why);
                sb.Append("{\"type\":\"crafting\",\"name\":").Append(Json.Str(RepairStatus.StationName(cr)))
                    .Append(",\"level\":").Append(Containers.N(cr.GetLevel()))
                    .Append(",\"canRepair\":").Append(cr.m_canRepair ? "true" : "false")
                    .Append(",\"usable\":").Append(player == null ? "null" : usable ? "true" : "false")
                    .Append(",\"reason\":").Append(Json.Str(why)).Append('}');
            }
            else if (go.GetComponent<Smelter>() is Smelter sm)
            {
                var queued = zdo.GetInt(ZDOVars.s_queued);
                sb.Append("{\"type\":\"smelter\",\"queued\":").Append(Containers.N(queued))
                    .Append(",\"maxQueued\":").Append(Containers.N(sm.m_maxOre))
                    .Append(",\"fuel\":").Append(Containers.N(zdo.GetFloat(ZDOVars.s_fuel)))
                    .Append(",\"maxFuel\":").Append(Containers.N(sm.m_maxFuel))
                    .Append(",\"fuelItem\":").Append(Json.Str(sm.m_fuelItem != null ? sm.m_fuelItem.name : null))
                    .Append(",\"processed\":").Append(Containers.N(zdo.GetInt(ZDOVars.s_spawnAmount)))
                    .Append(",\"processedItem\":").Append(Json.Str(NullIfEmpty(zdo.GetString(ZDOVars.s_spawnOre))))
                    .Append(",\"queue\":[");
                for (var i = 0; i < queued; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(Json.Str(zdo.GetString("item" + i)));
                }
                sb.Append("],\"accepts\":[");
                AppendNames(sb, sm.m_conversion, c => c.m_from);
                sb.Append("]}");
            }
            else if (go.GetComponent<Fermenter>() is Fermenter fe)
            {
                var status = FermenterStatus?.Invoke(fe, null)?.ToString();
                var time = FermenterTime?.Invoke(fe, null) is double t ? t : double.NaN;
                sb.Append("{\"type\":\"fermenter\",\"status\":").Append(Json.Str(status))
                    .Append(",\"content\":").Append(Json.Str(NullIfEmpty(FermenterContentName?.Invoke(fe, null) as string)))
                    .Append(",\"progress\":").Append(status == "Fermenting" && fe.m_fermentationDuration > 0f
                        ? Containers.N(Mathf.Clamp01((float)(time / fe.m_fermentationDuration)))
                        : "null")
                    .Append(",\"accepts\":[");
                AppendNames(sb, fe.m_conversion, c => c.m_from);
                sb.Append("]}");
            }
            else if (go.GetComponent<Beehive>() is Beehive bh)
            {
                sb.Append("{\"type\":\"beehive\",\"honey\":")
                    .Append(BeehiveHoney?.Invoke(bh, null) is int h ? Containers.N(h) : "null")
                    .Append(",\"maxHoney\":").Append(Containers.N(bh.m_maxHoney)).Append('}');
            }
            else if (go.GetComponent<CookingStation>() is CookingStation cs)
            {
                sb.Append("{\"type\":\"cooking\",\"slots\":[");
                for (var i = 0; i < cs.m_slots.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    var args = new object[] { i, null, null, null, null };
                    CookingSlot?.Invoke(cs, args);
                    var item = args[1] as string;
                    sb.Append("{\"item\":").Append(Json.Str(NullIfEmpty(item)))
                        .Append(",\"status\":").Append(string.IsNullOrEmpty(item) ? "null" : Json.Str(args[3]?.ToString()))
                        .Append('}');
                }
                sb.Append(']');
                if (cs.m_useFuel)
                    sb.Append(",\"fuel\":").Append(Containers.N(zdo.GetFloat(ZDOVars.s_fuel)))
                        .Append(",\"maxFuel\":").Append(Containers.N(cs.m_maxFuel))
                        .Append(",\"fuelItem\":").Append(Json.Str(cs.m_fuelItem != null ? cs.m_fuelItem.name : null));
                sb.Append(",\"accepts\":[");
                AppendNames(sb, cs.m_conversion, c => c.m_from);
                sb.Append("]}");
            }
            else if (go.GetComponent<Fireplace>() is Fireplace fp)
            {
                sb.Append("{\"type\":\"fire\",\"fuel\":")
                    .Append(fp.m_infiniteFuel ? "null" : Containers.N(zdo.GetFloat(ZDOVars.s_fuel)))
                    .Append(",\"maxFuel\":").Append(Containers.N(fp.m_maxFuel))
                    .Append(",\"infinite\":").Append(fp.m_infiniteFuel ? "true" : "false")
                    .Append(",\"burning\":").Append(fp.IsBurning() ? "true" : "false")
                    .Append(",\"fuelItem\":").Append(Json.Str(fp.m_fuelItem != null ? fp.m_fuelItem.name : null))
                    .Append('}');
            }
            else if (go.GetComponent<TeleportWorld>() is TeleportWorld tw)
            {
                sb.Append("{\"type\":\"portal\",\"tag\":").Append(Json.Str(tw.GetText()))
                    .Append(",\"connected\":").Append(zdo.GetConnectionZDOID(ZDOExtraData.ConnectionType.Portal) != ZDOID.None ? "true" : "false").Append('}');
            }
            return sb.Length == 0 ? "" : ",\"station\":" + sb;
        }

        private static void AppendNames<T>(StringBuilder sb, List<T> list, Func<T, ItemDrop> from)
        {
            var first = true;
            foreach (var c in list)
            {
                var drop = c != null ? from(c) : null;
                if (drop == null) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append(Json.Str(drop.name));
            }
        }

        private static string NullIfEmpty(string s)
        {
            return string.IsNullOrEmpty(s) ? null : s;
        }
    }
}

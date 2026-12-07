using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     get_signs / set_sign: read and write the text of loaded <see cref="Sign" /> pieces.
    ///
    ///     Writes go through <c>Sign.SetText</c>, the method <c>TextInput</c> calls when a player
    ///     confirms the sign dialog: it checks ward access, claims the ZDO
    ///     (<c>ZNetView.ClaimOwnership</c>, the game asks no other peer for a sign) and sets the
    ///     ZDO "text", "author" and "authorDisplayName" keys, which the game syncs to the server
    ///     and every other client and saves with the world. <c>m_characterLimit</c> is enforced
    ///     by the dialog, not by <c>SetText</c>, so it is checked here first. MUST be called on
    ///     the main thread.
    /// </summary>
    internal static class Signs
    {
        public const float DefaultRadius = 20f;
        public const float MaxRadius = 60f;
        public const float MaxEditDistance = 60f;
        public const float MatchDistance = 0.5f; // x,y,z form: nearest sign within this
        public const int MaxPerCall = 50;

        public sealed class Edit
        {
            public string Id;
            public Vector3? Pos;
            public string Text;
        }

        // ---- get_signs ----

        public static string GetSigns(float radius, string contains)
        {
            var p = Player.m_localPlayer;
            if (p == null) return Json.Error("not_in_game");

            var origin = p.transform.position;
            var hits = new List<KeyValuePair<float, string>>();
            foreach (var s in UnityEngine.Object.FindObjectsByType<Sign>(FindObjectsSortMode.None))
            {
                var view = View(s);
                if (view == null) continue;
                var pos = s.transform.position;
                var dist = Vector3.Distance(origin, pos);
                if (dist > radius) continue;
                var text = Text(s, view);
                var stripped = Strip(text);
                if (contains != null && stripped.IndexOf(contains, StringComparison.OrdinalIgnoreCase) < 0) continue;
                hits.Add(new KeyValuePair<float, string>(dist,
                    "{\"id\":" + Json.Str(Containers.Id(view.GetZDO())) +
                    ",\"pos\":" + Containers.Vec(pos) +
                    ",\"distance\":" + Containers.N(dist) +
                    ",\"text\":" + Json.Str(text) +
                    ",\"textStripped\":" + Json.Str(stripped) + "}"));
            }

            hits.Sort((a, b) => a.Key.CompareTo(b.Key));
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"radius\":").Append(Containers.N(radius))
                .Append(",\"origin\":").Append(Containers.Vec(origin))
                .Append(",\"count\":").Append(Containers.N(hits.Count))
                .Append(",\"signs\":[");
            for (var i = 0; i < hits.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(hits[i].Value);
            }
            sb.Append("]}");
            return sb.ToString();
        }

        // ---- set_sign ----

        /// <summary>One edit: {ok, id, pos, old, new} or {ok:false, error, detail}.</summary>
        public static string SetOne(Edit e)
        {
            var p = Player.m_localPlayer;
            if (p == null) return Json.Error("not_in_game");
            return Apply(e, p);
        }

        /// <summary>Batch: every edit is applied in order; {ok, written, failed, results}.</summary>
        public static string SetMany(List<Edit> edits)
        {
            var p = Player.m_localPlayer;
            if (p == null) return Json.Error("not_in_game");
            var sb = new StringBuilder();
            var written = 0;
            sb.Append("{\"ok\":true,\"results\":[");
            for (var i = 0; i < edits.Count; i++)
            {
                var r = Apply(edits[i], p);
                if (r.StartsWith("{\"ok\":true")) written++;
                if (i > 0) sb.Append(',');
                // Tag each result with its index in the request.
                sb.Append("{\"index\":").Append(Containers.N(i)).Append(',').Append(r, 1, r.Length - 1);
            }
            sb.Append("],\"written\":").Append(Containers.N(written))
                .Append(",\"failed\":").Append(Containers.N(edits.Count - written)).Append('}');
            return sb.ToString();
        }

        private static string Apply(Edit e, Player p)
        {
            var s = e.Id != null ? FindById(e.Id, p, out var err) : FindAt(e.Pos.Value, out err);
            if (s == null) return err;
            var view = View(s);
            var id = Containers.Id(view.GetZDO());
            var pos = s.transform.position;

            var dist = Vector3.Distance(p.transform.position, pos);
            if (dist > MaxEditDistance)
                return Fail("too_far", id + " is " + Containers.N(dist) + " m away (max " +
                                       Containers.N(MaxEditDistance) + ")");
            if (e.Text.Length > s.m_characterLimit)
                return Fail("too_long", e.Text.Length + " characters (limit " + s.m_characterLimit + ")");
            // Sign.SetText does nothing without ward access; check it without the ward flash.
            if (!PrivateArea.CheckAccess(pos, 0f, false))
                return Fail("no_ownership", id + " is inside a ward this player has no access to");

            var old = Text(s, view);
            s.SetText(e.Text);
            if (!view.IsOwner() || view.GetZDO().GetString(ZDOVars.s_text) != e.Text)
                return Fail("no_ownership", id + ": the game did not accept the write");

            return "{\"ok\":true,\"id\":" + Json.Str(id) +
                   ",\"pos\":" + Containers.Vec(pos) +
                   ",\"old\":" + Json.Str(old) +
                   ",\"new\":" + Json.Str(e.Text) + "}";
        }

        private static Sign FindById(string id, Player p, out string err)
        {
            foreach (var s in UnityEngine.Object.FindObjectsByType<Sign>(FindObjectsSortMode.None))
            {
                var view = View(s);
                if (view != null && Containers.Id(view.GetZDO()) == id)
                {
                    err = null;
                    return s;
                }
            }
            var known = Containers.KnownZdoPosition(id);
            err = known.HasValue
                ? Fail("not_loaded", id + " is " + Containers.N(Vector3.Distance(p.transform.position, known.Value)) +
                                     " m away and not loaded")
                : Fail("not_found", id + " is not a known sign id");
            return null;
        }

        private static Sign FindAt(Vector3 at, out string err)
        {
            Sign best = null;
            var bestDist = MatchDistance;
            foreach (var s in UnityEngine.Object.FindObjectsByType<Sign>(FindObjectsSortMode.None))
            {
                if (View(s) == null) continue;
                var d = Vector3.Distance(s.transform.position, at);
                if (d > bestDist) continue;
                bestDist = d;
                best = s;
            }
            err = best == null
                ? Fail("not_found", "no loaded sign within " + Containers.N(MatchDistance) + " m of " + Containers.Vec(at))
                : null;
            return best;
        }

        private static ZNetView View(Sign s)
        {
            var view = s != null ? s.GetComponent<ZNetView>() : null;
            return view != null && view.IsValid() ? view : null;
        }

        // The text the author wrote, as Sign.UpdateText reads it (s_text, default m_defaultText).
        private static string Text(Sign s, ZNetView view)
        {
            return view.GetZDO().GetString(ZDOVars.s_text, s.m_defaultText);
        }

        private static string Strip(string text)
        {
            return Containers.RichTextTag.Replace(text, "").Trim();
        }

        private static string Fail(string error, string detail)
        {
            return "{\"ok\":false,\"error\":" + Json.Str(error) + ",\"detail\":" + Json.Str(detail) + "}";
        }
    }
}

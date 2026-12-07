using System.Collections.Generic;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     <c>get_threats</c>: hostile creatures around the local player and the last damage it took.
    ///     A hostile is a live character for which <c>BaseAI.IsEnemy(creature, player)</c> holds, the
    ///     test a creature's AI runs when it picks a target (<c>BaseAI.FindEnemy</c>); it returns false
    ///     for every tamed creature against a Players-faction character. <c>targetsPlayer</c> is the
    ///     creature's <c>BaseAI.GetTargetCreature</c>, which only the client that owns the creature runs
    ///     (<c>BaseAI.UpdateAI</c> returns early elsewhere), so it is null on a creature this client does
    ///     not own. <c>targeted</c> is <c>Player.IsTargeted</c>: every MonsterAI update with a player
    ///     target calls <c>Player.OnTargeted</c> on the owner of that creature, which sends the
    ///     "OnTargeted" RPC to the player's owner at most every 0.5 s; <c>RPC_OnTargeted</c> zeroes
    ///     <c>m_timeSinceTargeted</c>, <c>Player.UpdateTargeted</c> grows it every FixedUpdate, and
    ///     <c>IsTargeted</c> is <c>m_timeSinceTargeted &lt; 1</c>. It stays true up to 1 s after the last
    ///     RPC, so at most about 1 s after the last creature drops its target (plus network delay when
    ///     another client owns the creature). The last damage is recorded by the <see cref="Patches" /> postfix on
    ///     <c>Player.OnDamaged</c>, which <c>Character.ApplyDamage</c> calls only for damage above 0.1
    ///     after resistances and the damage-taken rate. MUST be called on the main thread.
    /// </summary>
    internal static class Threats
    {
        public const float DefaultRadius = 40f;
        public const float MaxRadius = 100f;
        private const float UnderAttackSeconds = 10f;

        // The last hit on the local player this session; Player is the instance it was recorded on.
        private static Player _hitPlayer;
        private static float _hitTime;
        private static float _hitAmount;
        private static string _hitAttackerId;
        private static string _hitAttackerName;
        private static float _characterHitTime = float.NegativeInfinity;

        private sealed class Row
        {
            public float Distance;
            public string Json;
        }

        public static string Read(Dictionary<string, object> args)
        {
            var p = Player.m_localPlayer;
            if (p == null) return Json.Error("not in game");

            var radius = DefaultRadius;
            if (args != null && args.TryGetValue("radius", out var ro) && ro is double rd)
                radius = Mathf.Clamp((float)rd, 1f, MaxRadius);

            var origin = p.transform.position;
            var rows = new List<Row>();
            foreach (var c in Character.GetAllCharacters())
            {
                if (c == null || c == p || c.IsDead()) continue;
                // BaseAI.IsEnemy(a, b) with the creature as a: the order BaseAI.FindEnemy uses.
                if (!BaseAI.IsEnemy(c, p)) continue;
                var pos = c.transform.position;
                var dist = Vector3.Distance(origin, pos);
                if (dist > radius) continue;

                var view = c.GetComponent<ZNetView>();
                var zdo = view != null && view.IsValid() ? view.GetZDO() : null;
                var ai = c.GetBaseAI();
                string targets;
                if (ai == null) targets = "false";
                else if (view == null || !view.IsValid() || !view.IsOwner()) targets = "null";
                else
                {
                    targets = ai.GetTargetCreature() == p ? "true" : "false";
                }

                var sb = new StringBuilder();
                sb.Append("{\"id\":").Append(Json.Str(zdo != null ? Containers.Id(zdo) : null))
                    .Append(",\"name\":").Append(Json.Str(Localize(c.m_name)))
                    .Append(",\"prefab\":").Append(Json.Str(Interaction.PrefabOf(c.gameObject)))
                    .Append(",\"level\":").Append(Containers.N(c.GetLevel()))
                    .Append(",\"distance\":").Append(Containers.N(dist))
                    .Append(",\"position\":").Append(Containers.Vec(pos))
                    .Append(",\"health\":").Append(Containers.N(c.GetHealth()))
                    .Append(",\"maxHealth\":").Append(Containers.N(c.GetMaxHealth()))
                    // BaseAI.IsAlerted: the owner's flag, read from the ZDO "alert" key on other clients.
                    .Append(",\"alerted\":").Append(ai != null ? (ai.IsAlerted() ? "true" : "false") : "null")
                    .Append(",\"targetsPlayer\":").Append(targets)
                    .Append(",\"boss\":").Append(c.IsBoss() ? "true" : "false")
                    .Append('}');
                rows.Add(new Row { Distance = dist, Json = sb.ToString() });
            }
            rows.Sort((a, b) => a.Distance.CompareTo(b.Distance));

            var now = Time.time;
            var hit = _hitPlayer == p;
            var targeted = p.IsTargeted();
            var underAttack = targeted || (hit && now - _characterHitTime < UnderAttackSeconds);

            var out_ = new StringBuilder();
            out_.Append("{\"ok\":true,\"radius\":").Append(Containers.N(radius)).Append(",\"hostiles\":[");
            for (var i = 0; i < rows.Count; i++)
            {
                if (i > 0) out_.Append(',');
                out_.Append(rows[i].Json);
            }
            out_.Append("],\"count\":").Append(Containers.N(rows.Count))
                .Append(",\"nearestDistance\":").Append(rows.Count > 0 ? Containers.N(rows[0].Distance) : "null")
                .Append(",\"lastDamage\":");
            if (!hit) out_.Append("null");
            else
                out_.Append("{\"secondsAgo\":").Append(Containers.N(now - _hitTime))
                    .Append(",\"amount\":").Append(Containers.N(_hitAmount))
                    .Append(",\"attackerId\":").Append(Json.Str(_hitAttackerId))
                    .Append(",\"attackerName\":").Append(Json.Str(_hitAttackerName))
                    .Append('}');
            out_.Append(",\"targeted\":").Append(targeted ? "true" : "false")
                .Append(",\"underAttack\":").Append(underAttack ? "true" : "false")
                .Append(",\"health\":").Append(Containers.N(p.GetHealth()))
                .Append(",\"maxHealth\":").Append(Containers.N(p.GetMaxHealth()))
                .Append('}');
            return out_.ToString();
        }

        private static void Record(Player player, HitData hit)
        {
            if (player == null || player != Player.m_localPlayer || hit == null) return;
            if (_hitPlayer != player) _characterHitTime = float.NegativeInfinity;
            _hitPlayer = player;
            _hitTime = Time.time;
            // Character.ApplyDamage has already applied resistances and Game.m_localDamgeTakenRate to
            // hit, so GetTotalDamage is the health it subtracted.
            _hitAmount = hit.GetTotalDamage();
            // HitData.m_attacker is the attacker's ZDOID (HitData.SetAttacker takes a Character).
            _hitAttackerId = hit.HaveAttacker() ? hit.m_attacker.ToString() : null;
            var attacker = hit.GetAttacker();
            _hitAttackerName = attacker == null
                ? null
                : attacker is Player ap ? ap.GetPlayerName() : Localize(attacker.m_name);
            // Status-effect ticks (SE_Poison, SE_Burning) and falls carry no attacker; the player's own
            // hits on itself are not an attack.
            if (hit.HaveAttacker() && hit.m_attacker != player.GetZDOID()) _characterHitTime = _hitTime;
        }

        private static string Localize(string token)
        {
            return Localization.instance != null ? Localization.instance.Localize(token) : token;
        }

        /// <summary>
        ///     Postfix on <c>Player.OnDamaged</c>, the override <c>Character.ApplyDamage</c> calls once per
        ///     damage the local player's owner applies (falls, status effects and hits alike). Registered by
        ///     <c>Plugin</c> with <c>PatchAll(typeof(Threats.Patches))</c>.
        /// </summary>
        [HarmonyPatch]
        internal static class Patches
        {
            [HarmonyPostfix]
            [HarmonyPatch(typeof(Player), "OnDamaged")]
            private static void Player_OnDamaged_Postfix(Player __instance, HitData hit)
            {
                Record(__instance, hit);
            }
        }
    }
}

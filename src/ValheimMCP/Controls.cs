using System.Globalization;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     control / use_guardian_power: the remaining player inputs, fed through the same
    ///     <c>Player.SetControls</c> prefix move_to steers with, so the game's own handling applies:
    ///     jump (<c>Character.Jump</c>), crouch toggle (<c>SetCrouch</c>), dodge roll
    ///     (<c>Player.Dodge</c> toward the given direction, stamina permitting), block held for a
    ///     time, and a held primary or secondary attack released after a time (drawing a bow or
    ///     crossbow, charging a staff, casting a fishing rod). The guardian power is
    ///     <c>Player.StartGuardianPower</c>, what the power key calls.
    /// </summary>
    internal static partial class Actions
    {
        public const int ControlMaxHoldMs = 10000;

        private static readonly HarmonyLib.AccessTools.FieldRef<Player, bool> ToggleBlockRef =
            HarmonyLib.AccessTools.FieldRefAccess<Player, bool>("m_toggleBlock");

        private sealed class ControlJob : Job
        {
            public override bool WatchesInput => true;
            public string Action;   // jump | crouch | dodge | block | attack | secondary
            public int HoldMs;
            public Vector3 MoveDir; // look space, for dodge
            public int Frames;      // SetControls calls injected
            public long HoldStartMs = -1;
            public bool Released;
            public int AfterRelease;
            public bool SawAttack, SawDodge, SawBlock, SawJump;
            public float Stamina;
            public bool Crouching;
        }

        /// <summary>HTTP-thread side: run one control input and block until it is done.</summary>
        public static string Control(string action, int holdMs, Vector3 moveDir)
        {
            var job = new ControlJob { Action = action, HoldMs = holdMs, MoveDir = moveDir };
            if (!Begin(job)) return Json.Error("busy");
            if (!Await(job, holdMs + 3000)) return Json.Error("timed out waiting for the game to tick");
            if (job.Stopped == "not_in_game") return Json.Error("not in game");
            return "{\"ok\":true,\"action\":" + Json.Str(job.Action) +
                   ",\"stopped\":" + Json.Str(job.Stopped) +
                   ",\"heldMs\":" + (job.HoldStartMs < 0 ? "0" : job.HoldMs.ToString(CultureInfo.InvariantCulture)) +
                   ",\"attacked\":" + B(job.SawAttack) + ",\"dodged\":" + B(job.SawDodge) +
                   ",\"blocked\":" + B(job.SawBlock) + ",\"jumped\":" + B(job.SawJump) +
                   ",\"crouching\":" + B(job.Crouching) +
                   ",\"stamina\":" + N(job.Stamina) +
                   ",\"elapsedMs\":" + job.Clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + "}";
        }

        private static string B(bool v)
        {
            return v ? "true" : "false";
        }

        // Caller holds Gate. Watches what the injected input did; the prefix does the injecting.
        private static void TickControl(ControlJob job)
        {
            var p = Player.m_localPlayer;
            if (p == null)
            {
                Finish(job, "not_in_game");
                return;
            }
            if (p.IsDead())
            {
                Finish(job, "dead");
                return;
            }
            job.Stamina = p.GetStamina();
            job.Crouching = p.IsCrouching();
            if (p.InAttack()) job.SawAttack = true;
            if (p.InDodge()) job.SawDodge = true;
            if (p.IsBlocking()) job.SawBlock = true;
            if (!p.IsOnGround() && job.Frames > 0) job.SawJump = true;
            if (job.Clock.ElapsedMilliseconds > job.HoldMs + 2500)
            {
                Finish(job, "timeout");
                return;
            }
            switch (job.Action)
            {
                case "jump":
                case "crouch":
                case "dodge":
                    // One injected frame, then a short look at what it started.
                    if (job.Frames >= 1 && job.Clock.ElapsedMilliseconds > 300) Finish(job, "completed");
                    return;
                default:
                    if (job.Released && job.AfterRelease >= 2) Finish(job, "completed");
                    return;
            }
        }

        // Called from the SetControls prefix (Gate held) after the takeover check.
        private static void InjectControl(ControlJob job, ref Vector3 movedir, ref bool attack, ref bool attackHold,
            ref bool secondaryAttack, ref bool secondaryAttackHold, ref bool block, ref bool blockHold, ref bool jump,
            ref bool crouch, ref bool dodge)
        {
            var now = job.Clock.ElapsedMilliseconds;
            switch (job.Action)
            {
                case "jump":
                    if (job.Frames == 0) jump = true;
                    break;
                case "crouch":
                    if (job.Frames == 0) crouch = true;
                    break;
                case "dodge":
                    if (job.Frames == 0)
                    {
                        dodge = true;
                        movedir = job.MoveDir;
                    }
                    break;
                default:
                {
                    if (job.Released)
                    {
                        job.AfterRelease++;
                        break;
                    }
                    if (job.HoldStartMs < 0) job.HoldStartMs = now;
                    var first = job.Frames == 0;
                    var holding = now - job.HoldStartMs < job.HoldMs;
                    if (!holding)
                    {
                        job.Released = true; // this frame passes no hold: the game releases
                        // With the toggle-block setting a press flips m_blocking, so press again to drop it.
                        if (job.Action == "block" && ToggleBlockRef(Player.m_localPlayer)) block = true;
                        break;
                    }
                    if (job.Action == "block")
                    {
                        block = first;
                        blockHold = true;
                    }
                    else if (job.Action == "attack")
                    {
                        attack = first;
                        attackHold = true;
                    }
                    else
                    {
                        secondaryAttack = first;
                        secondaryAttackHold = true;
                    }
                    break;
                }
            }
            job.Frames++;
        }

        // ---- use_guardian_power ----

        /// <summary>Main thread: the guardian power key. Returns the tool's JSON.</summary>
        public static string UseGuardianPower()
        {
            var p = Player.m_localPlayer;
            if (p == null) return Json.Error("not_in_game");
            p.GetGuardianPowerHUD(out var se, out var cooldown);
            if (se == null) return Json.Error("no guardian power chosen (pick one at a guardian stone with interact)");
            if (cooldown > 0f)
                return "{\"ok\":false,\"error\":\"not_ready\",\"power\":" + Json.Str(se.name) +
                       ",\"cooldown\":" + N(cooldown) + "}";
            Interaction.BeginCapture();
            var started = p.StartGuardianPower();
            var messages = Interaction.EndCapture();
            return "{\"ok\":" + B(started) + (started ? "" : ",\"error\":\"refused\"") +
                   ",\"power\":" + Json.Str(se.name) + ",\"name\":" + Json.Str(se.m_name) +
                   ",\"messages\":" + messages + "}";
        }
    }
}

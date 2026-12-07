using System.Globalization;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     use_portal: walk through a portal the way a player does and wait for the load. The job
    ///     walks to a point in front of the portal on the player's side, then into its trigger
    ///     volume, where the game's own <c>TeleportWorldTrigger.OnTriggerEnter</c> calls
    ///     <c>TeleportWorld.Teleport</c> (connection, no-portal world keys, boss rule,
    ///     <c>Player.IsTeleportable</c> for ore and other blocked items). It then waits until
    ///     <c>Player.IsTeleporting</c> has gone on and off again, i.e. the destination area loaded.
    /// </summary>
    internal static partial class Actions
    {
        private const int PortalStartWaitMs = 4000;
        private const int PortalLoadTimeoutMs = 90000;
        private const float PortalApproachDistance = 2f;

        private static readonly MethodInfo PortalTargetFound = AccessTools.Method(typeof(TeleportWorld), "TargetFound");

        private enum PortalStep { Resolve, Approach, Enter, WaitStart, WaitEnd }

        private sealed class PortalJob : Job
        {
            public override MoveJob NestedWalk => Walk;
            public override bool WatchesInput => Step < PortalStep.WaitStart;
            public string Id;
            public Vector3? Point;
            public PortalStep Step = PortalStep.Resolve;
            public MoveJob Walk;
            public Vector3 Trigger;
            public Vector3 Front;
            public Vector3 From;
            public Vector3 To;
            public string Tag;
            public long StepSinceMs;
            public string Error;
        }

        /// <summary>HTTP-thread side: walk through a portal and block until the arrival.</summary>
        public static string UsePortal(string id, Vector3? point)
        {
            var job = new PortalJob { Id = id, Point = point };
            if (!Begin(job)) return Json.Error("busy");
            if (!Await(job, PortalLoadTimeoutMs + 30000)) return Json.Error("timed out waiting for the game to tick");
            if (job.Error != null) return job.Error;
            return "{\"ok\":true,\"stopped\":" + Json.Str(job.Stopped) + ResultState.StopJson(ResultState.UsePortal, job.Stopped) +
                   ",\"tag\":" + Json.Str(job.Tag) +
                   ",\"from\":" + Containers.Vec(job.From) +
                   ",\"to\":" + (job.Stopped == "arrived" ? Containers.Vec(job.To) : "null") +
                   ",\"elapsedMs\":" + job.Clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + "}";
        }

        // Caller holds Gate.
        private static void TickPortal(PortalJob job)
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
            var now = job.Clock.ElapsedMilliseconds;
            switch (job.Step)
            {
                case PortalStep.Resolve:
                {
                    var err = Interaction.Resolve<TeleportWorld>(p, job.Id, job.Point, out var root);
                    var portal = root != null ? root.GetComponentInChildren<TeleportWorld>() : null;
                    if (err == null && portal == null) err = Interaction.Err("not_found", Interaction.PrefabOf(root) + " is not a portal");
                    if (err == null && !(PortalTargetFound?.Invoke(portal, null) is bool found && found))
                        err = Interaction.Err("not_connected", "the portal has no linked portal with the same tag (or it is not loaded yet)");
                    if (err == null && !p.IsTeleportable(portal.m_allowAllItems))
                        err = Interaction.Err("not_teleportable", "the inventory holds items this portal does not let through (ore, metal bars, eggs...)");
                    if (err == null && Vector3.Distance(p.transform.position, portal.transform.position) > Containers.MaxTransferDistance)
                        err = Interaction.Err("too_far", "the portal is more than 60 m away; walk closer first");
                    if (err != null)
                    {
                        job.Error = err;
                        Finish(job, "error");
                        return;
                    }
                    job.Tag = portal.GetText();
                    var trigger = portal.GetComponentInChildren<TeleportWorldTrigger>();
                    var col = trigger != null ? trigger.GetComponent<Collider>() : null;
                    job.Trigger = col != null ? col.bounds.center : portal.transform.position;
                    var fwd = portal.transform.forward;
                    fwd.y = 0f;
                    fwd.Normalize();
                    // Approach on the player's side so the straight walk enters through the opening.
                    var side = Vector3.Dot(p.transform.position - job.Trigger, fwd) >= 0f ? 1f : -1f;
                    job.Front = job.Trigger + fwd * (side * PortalApproachDistance);
                    job.From = p.transform.position;
                    job.Walk = new MoveJob
                    {
                        Target = new Vector3(job.Front.x, 0f, job.Front.z), StopDistance = 0.5f, Run = false,
                        TimeoutMs = 30000, Distance = float.NaN
                    };
                    EnterPortal(job, PortalStep.Approach);
                    return;
                }
                case PortalStep.Approach:
                case PortalStep.Enter:
                {
                    if (p.IsTeleporting())
                    {
                        job.Walk = null;
                        EnterPortal(job, PortalStep.WaitEnd);
                        return;
                    }
                    TickMove(job.Walk);
                    var stopped = job.Walk.Stopped;
                    if (stopped == null) return;
                    if (stopped == "dead" || stopped == "not_in_game")
                    {
                        Finish(job, stopped);
                        return;
                    }
                    if (job.Step == PortalStep.Approach && stopped == "arrived")
                    {
                        job.Walk = new MoveJob
                        {
                            Target = new Vector3(job.Trigger.x, 0f, job.Trigger.z), StopDistance = 0.2f, Run = false,
                            TimeoutMs = 8000, Distance = float.NaN
                        };
                        EnterPortal(job, PortalStep.Enter);
                        return;
                    }
                    job.Walk = null;
                    if (job.Step == PortalStep.Enter && (stopped == "arrived" || stopped == "stuck"))
                    {
                        EnterPortal(job, PortalStep.WaitStart);
                        return;
                    }
                    Finish(job, "walk_" + stopped);
                    return;
                }
                case PortalStep.WaitStart:
                    if (p.IsTeleporting())
                    {
                        EnterPortal(job, PortalStep.WaitEnd);
                        return;
                    }
                    // The trigger refused (world key, boss, items); its message is on screen.
                    if (now - job.StepSinceMs > PortalStartWaitMs) Finish(job, "no_teleport");
                    return;
                case PortalStep.WaitEnd:
                    if (!p.IsTeleporting())
                    {
                        job.To = p.transform.position;
                        Finish(job, "arrived");
                        return;
                    }
                    if (now - job.StepSinceMs > PortalLoadTimeoutMs) Finish(job, "load_timeout");
                    return;
            }
        }

        private static void EnterPortal(PortalJob job, PortalStep step)
        {
            job.Step = step;
            job.StepSinceMs = job.Clock.ElapsedMilliseconds;
        }
    }
}

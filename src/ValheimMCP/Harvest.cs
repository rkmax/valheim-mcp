using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>What a <c>harvest</c> call asks for, parsed on the HTTP thread.</summary>
    internal sealed class HarvestRequest
    {
        public float X = float.NaN, Z = float.NaN; // centre; NaN = the player
        public float Radius;
        public string Name;          // prefab substring, or null
        public List<string> Ids;     // explicit targets instead of an area, or null
        public int Max;
        public int TimeoutMs;
    }

    /// <summary>
    ///     The <c>harvest</c> job: walks to each ready pickable (crops, berries, mushrooms, flax,
    ///     stones and branches on the ground) and presses Use on it, the call
    ///     <c>Player.Interact</c> makes on the hovered object (<c>Pickable.Interact</c> ->
    ///     <c>RPC_Pick</c> on the owner, which drops the item for the player's auto-pickup and
    ///     raises the pick skill). Each pick waits until the pickable reports picked, at most one
    ///     pick per <see cref="HarvestPickIntervalSec" />. Any human input stops it.
    /// </summary>
    internal static partial class Actions
    {
        public const float HarvestDefaultRadius = 10f;
        public const float HarvestMaxRadius = 30f;
        public const int HarvestDefaultMax = 50;
        public const int HarvestMaxTargets = 200;
        public const int HarvestDefaultMsPerTarget = 5000;
        private const float HarvestWalkStop = 1.2f;
        private const float HarvestPickIntervalSec = 0.25f;
        private const int HarvestConfirmMs = 1500;

        private enum HarvestStep { Resolve, Next, Walk, Pick, Confirm }

        private sealed class HarvestTarget
        {
            public string Id;
            public string Prefab;
            public Vector3 Pos;
            public string Result;
        }

        private sealed class HarvestJob : Job
        {
            public override MoveJob NestedWalk => Walk;
            public override bool WatchesInput => true;
            public HarvestRequest Request;
            public readonly List<HarvestTarget> Targets = new List<HarvestTarget>();
            public bool Resolved;
            public string Error;
            public Player Player;
            public HarvestStep Step = HarvestStep.Resolve;
            public int Index;
            public MoveJob Walk;
            public long StepSinceMs;
            public float LastPickTime = -10f;
            public int Unreachable;
            public string Body;
        }

        /// <summary>HTTP-thread side: run the harvest job and block until it stops.</summary>
        public static string Harvest(HarvestRequest req)
        {
            var job = new HarvestJob { Request = req };
            if (!Begin(job)) return Json.Error("busy");
            if (!Await(job, req.TimeoutMs)) return Json.Error("timed out waiting for the game to tick");
            if (!job.Resolved) return Json.Error(job.Error ?? job.Stopped);
            return job.Body ?? HarvestJson(job);
        }

        // Caller holds Gate.
        private static void TickHarvest(HarvestJob job)
        {
            var p = Player.m_localPlayer;
            if (p == null || (job.Player != null && job.Player != p))
            {
                FinishHarvest(job, "not_in_game");
                return;
            }
            job.Player = p;
            if (p.IsDead())
            {
                FinishHarvest(job, "dead");
                return;
            }
            var now = job.Clock.ElapsedMilliseconds;
            if (now > job.Request.TimeoutMs)
            {
                FinishHarvest(job, "timeout");
                return;
            }

            switch (job.Step)
            {
                case HarvestStep.Resolve:
                    ResolveHarvest(job, p);
                    job.Resolved = true;
                    Enter(job, HarvestStep.Next);
                    return;
                case HarvestStep.Next:
                {
                    if (job.Index >= job.Targets.Count)
                    {
                        FinishHarvest(job, "completed");
                        return;
                    }
                    var t = job.Targets[job.Index];
                    if (t.Result != null)
                    {
                        job.Index++; // not_found / not_pickable from ResolveHarvest
                        return;
                    }
                    var pk = FindPickable(t);
                    if (pk == null)
                    {
                        SkipHarvest(job, "gone");
                        return;
                    }
                    if (pk.GetPicked())
                    {
                        SkipHarvest(job, "already_picked");
                        return;
                    }
                    if (InteractReach.InRange(p, pk.gameObject, out _, out _))
                    {
                        Enter(job, HarvestStep.Pick);
                        return;
                    }
                    job.Walk = new MoveJob
                    {
                        Target = new Vector3(t.Pos.x, 0f, t.Pos.z), StopDistance = HarvestWalkStop, Run = false,
                        TimeoutMs = 15000, Distance = float.NaN
                    };
                    Enter(job, HarvestStep.Walk);
                    return;
                }
                case HarvestStep.Walk:
                {
                    TickMove(job.Walk);
                    var stopped = job.Walk.Stopped;
                    if (stopped == null) return;
                    job.Walk = null;
                    if (stopped == "dead" || stopped == "not_in_game")
                    {
                        FinishHarvest(job, stopped);
                        return;
                    }
                    var pk = FindPickable(job.Targets[job.Index]);
                    if (pk != null && InteractReach.InRange(p, pk.gameObject, out _, out _))
                    {
                        Enter(job, HarvestStep.Pick);
                        return;
                    }
                    SkipHarvest(job, "unreachable");
                    if (++job.Unreachable >= MaxConsecutiveUnreachable) FinishHarvest(job, "stuck");
                    return;
                }
                case HarvestStep.Pick:
                {
                    // Player.Interact refuses while attacking or dodging.
                    if (p.InAttack() || p.InDodge() || Time.time - job.LastPickTime < HarvestPickIntervalSec) return;
                    var t = job.Targets[job.Index];
                    var pk = FindPickable(t);
                    if (pk == null)
                    {
                        SkipHarvest(job, "gone");
                        return;
                    }
                    LookToward(p, pk.transform.position, true);
                    job.LastPickTime = Time.time;
                    Interaction.Use(p, pk, false, false);
                    Enter(job, HarvestStep.Confirm);
                    return;
                }
                case HarvestStep.Confirm:
                {
                    var t = job.Targets[job.Index];
                    var pk = FindPickable(t);
                    // A pickable that removes itself on pick (stones, branches) is gone once picked.
                    if (pk == null || pk.GetPicked())
                    {
                        t.Result = "picked";
                        job.Index++;
                        job.Unreachable = 0;
                        Enter(job, HarvestStep.Next);
                        return;
                    }
                    if (now - job.StepSinceMs > HarvestConfirmMs) SkipHarvest(job, "not_picked");
                    return;
                }
            }
        }

        // Unpicked pickables in the area (or the listed ids), visited nearest-next from the player.
        private static void ResolveHarvest(HarvestJob job, Player p)
        {
            var req = job.Request;
            var pending = new List<HarvestTarget>();
            if (req.Ids != null)
            {
                foreach (var id in req.Ids)
                {
                    var t = new HarvestTarget { Id = id };
                    var err = Interaction.Resolve<Pickable>(p, id, null, out var go);
                    var pk = go != null ? go.GetComponentInChildren<Pickable>() : null;
                    if (err != null || pk == null)
                    {
                        t.Result = err != null ? "not_found" : "not_pickable";
                        job.Targets.Add(t);
                        continue;
                    }
                    t.Prefab = Interaction.PrefabOf(go);
                    t.Pos = pk.transform.position;
                    pending.Add(t);
                }
            }
            else
            {
                var center = float.IsNaN(req.X) ? p.transform.position : new Vector3(req.X, 0f, req.Z);
                foreach (var pk in UnityEngine.Object.FindObjectsByType<Pickable>(FindObjectsSortMode.None))
                {
                    var view = pk.GetComponentInParent<ZNetView>();
                    if (view == null || !view.IsValid() || pk.GetPicked()) continue;
                    var pos = pk.transform.position;
                    if (DistanceXZ(pos, center) > req.Radius) continue;
                    var prefab = Interaction.PrefabOf(view.gameObject);
                    if (req.Name != null && prefab.IndexOf(req.Name, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    pending.Add(new HarvestTarget { Id = Containers.Id(view.GetZDO()), Prefab = prefab, Pos = pos });
                }
            }

            var at = p.transform.position;
            while (pending.Count > 0 && job.Targets.Count < req.Max)
            {
                var best = 0;
                for (var i = 1; i < pending.Count; i++)
                    if (DistanceXZ(pending[i].Pos, at) < DistanceXZ(pending[best].Pos, at)) best = i;
                at = pending[best].Pos;
                job.Targets.Add(pending[best]);
                pending.RemoveAt(best);
            }
        }

        private static Pickable FindPickable(HarvestTarget t)
        {
            if (t.Prefab == null || ZNetScene.instance == null) return null;
            var parts = t.Id.Split(':');
            var go = ZNetScene.instance.FindInstance(new ZDOID(
                long.Parse(parts[0], CultureInfo.InvariantCulture), uint.Parse(parts[1], CultureInfo.InvariantCulture)));
            return go != null ? go.GetComponentInChildren<Pickable>() : null;
        }

        private static void Enter(HarvestJob job, HarvestStep step)
        {
            job.Step = step;
            job.StepSinceMs = job.Clock.ElapsedMilliseconds;
        }

        private static void SkipHarvest(HarvestJob job, string result)
        {
            job.Targets[job.Index].Result = result;
            job.Index++;
            Enter(job, HarvestStep.Next);
        }

        // The body is built on the main thread at the end, while the targets are still current.
        private static void FinishHarvest(HarvestJob job, string reason)
        {
            job.Stopped = reason;
            if (job.Resolved) job.Body = HarvestJson(job);
            Finish(job, reason);
        }

        private static string HarvestJson(HarvestJob job)
        {
            int picked = 0, skipped = 0, pending = 0;
            var states = new ResultState.Counts();
            foreach (var t in job.Targets)
            {
                states.Add(ResultState.Row(ResultState.Harvest, t.Result ?? "not_attempted").State);
                if (t.Result == "picked") picked++;
                else if (t.Result == null) pending++;
                else skipped++;
            }
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"stopped\":").Append(Json.Str(job.Stopped))
                .Append(ResultState.StopJson(ResultState.Harvest, job.Stopped));
            if (job.Error != null) sb.Append(",\"error\":").Append(Json.Str(job.Error));
            sb
                .Append(",\"requested\":").Append(Containers.N(job.Targets.Count))
                .Append(",\"picked\":").Append(Containers.N(picked))
                .Append(",\"skipped\":").Append(Containers.N(skipped))
                .Append(",\"notAttempted\":").Append(Containers.N(pending))
                .Append(states.Json())
                .Append(",\"elapsedMs\":").Append(job.Clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture))
                .Append(",\"results\":[");
            for (var i = 0; i < job.Targets.Count; i++)
            {
                var t = job.Targets[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":").Append(Json.Str(t.Id))
                    .Append(",\"prefab\":").Append(Json.Str(t.Prefab))
                    .Append(",\"x\":").Append(N(t.Pos.x)).Append(",\"z\":").Append(N(t.Pos.z))
                    .Append(",\"result\":").Append(Json.Str(t.Result ?? "not_attempted"))
                    .Append(ResultState.RowJson(ResultState.Harvest, t.Result ?? "not_attempted")).Append('}');
            }
            sb.Append("]}");
            return sb.ToString();
        }
    }
}

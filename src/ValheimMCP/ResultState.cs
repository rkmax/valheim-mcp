using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ValheimMCP
{
    /// <summary>
    ///     Result states (C8): one table that classifies every per-element reason a loop returns as
    ///     <c>done</c>, <c>infeasible</c>, <c>blocked</c> or <c>pending</c>, and every <c>stopped</c> value
    ///     as a <c>stopKind</c>: <c>completed</c>, <c>owner</c>, <c>resource</c>, <c>budget</c>, <c>blocked</c>
    ///     or <c>error</c>. The loops only look their strings up here; their own fields and reasons are
    ///     unchanged. Unity-free, so tests/ResultStateTests compiles it alone.
    ///     <para>
    ///         A reason is <c>infeasible</c> only when the code that emits it proves a constraint that no
    ///         change in the world lifts (the comment on its row names that code). A reason whose cause the
    ///         loop does not know, or that mixes a permanent and a changeable cause, is <c>blocked</c> with
    ///         cause <c>unknown</c>; so is any string the table does not list.
    ///     </para>
    ///     <para>
    ///         Reasons with a free-text tail (<c>"fill_overshoot: no ground ..."</c>, <c>"error: ..."</c>,
    ///         <c>"invalid_placement:Invalid"</c>) are looked up by the part before the first colon.
    ///     </para>
    /// </summary>
    internal static class ResultState
    {
        public const string Done = "done", Infeasible = "infeasible", Blocked = "blocked", Pending = "pending";
        public const string Completed = "completed", Owner = "owner", Resource = "resource", Budget = "budget", Error = "error";
        public const string Unknown = "unknown";

        // Loops (the tool names).
        public const string LevelArea = "level_area", Build = "build", Plant = "plant", Harvest = "harvest",
            BuildPlan = "build_plan", RunJob = "run_job", StoreItems = "store_items", FeedStation = "feed_station",
            CollectStation = "collect_station", LoadStation = "load_station", Craft = "craft", RepairItems = "repair_items",
            MoveTo = "move_to", UsePortal = "use_portal";

        // build_plan stuck rows (Blueprint.Resolve / StepWork blockers): pieces the plan cannot attempt yet.
        public const string BuildPlanStuck = "build_plan.stuck";

        // Shared reason groups: the build job's target results, the placement statuses the plant and
        // build jobs report (Actions.StatusName), and the stops every Actions job can end with.
        private const string Placement = "#placement", BuildTarget = "#build_target", JobStops = "#job";

        public struct RowState
        {
            public string State;
            public string Cause; // blocked only
        }

        private sealed class Entry
        {
            public string Loop, Key, Value, Cause;
            public bool Stop;
        }

        private static Entry R(string loop, string key, string state, string cause = null) =>
            new Entry { Loop = loop, Key = key, Value = state, Cause = cause };

        private static Entry S(string loop, string key, string kind, string cause = null) =>
            new Entry { Loop = loop, Key = key, Value = kind, Cause = cause, Stop = true };

        // ---- the table ----

        private static readonly Entry[] Table =
        {
            // Placement statuses (Actions.StatusName over Player.m_placementStatus, set in Player.UpdatePlacementGhost).
            R(Placement, "not_cultivated", Blocked, "not_cultivated"), // NeedCultivated: m_cultivatedGroundOnly on uncultivated ground; the cultivator changes it
            R(Placement, "blocked_by_player", Blocked, "occupied"),    // BlockedbyPlayer: CheckPlacementGhostVSPlayers, a player in the ghost
            R(Placement, "private_zone", Blocked, "ward"),             // PrivateZone: PrivateArea.CheckAccess, a ward without access
            R(Placement, "no_build_zone", Infeasible),                 // NoBuildZone: Location.IsInsideNoBuildLocation, the location's own area
            R(Placement, "wrong_biome", Infeasible),                   // WrongBiome: Piece.m_onlyInBiome vs Heightmap.FindBiome
            R(Placement, "out_of_reach", Blocked, Unknown),            // NoRayHits: the placement ray hit nothing (range, aim or a missing surface)
            R(Placement, "missing_station", Blocked, "station"),       // ExtensionMissingStation: StationExtension.FindClosestStationInRange found none
            R(Placement, "needs_dirt", Blocked, Unknown),              // NeedDirt: Heightmap.GetVegetationMask; not known to be changeable
            R(Placement, "not_in_dungeon", Infeasible),                // NotInDungeon: !m_allowedInDungeons inside an interior
            R(Placement, "no_teleport_area", Infeasible),              // NoTeleportArea: m_onlyInTeleportArea outside EffectArea.Type.Teleport
            R(Placement, "invalid_placement", Blocked, Unknown),       // Invalid, DeepSnow, NoSnow...: many causes
            R(Placement, "no_ghost", Blocked, Unknown),
            R(Placement, "snapped_away", Blocked, Unknown),            // the ghost moved off the target: snapping or another surface
            R(Placement, "not_placed", Blocked, Unknown),              // the click did not place; detail holds the status
            R(Placement, "unreachable", Blocked, "unreachable"),       // the walk did not bring the target into reach

            // build targets (Building.cs TickBuild / ResolveTargetSnap; also build_plan failures and level_area ops).
            R(BuildTarget, "placed", Done),
            R(BuildTarget, "ok", Pending),                             // dry run: it would place, nothing was placed
            R(BuildTarget, "not_attempted", Pending),
            R(BuildTarget, "bad_anchor_snap", Infeasible),             // anchorSnap >= the piece's snap point count
            R(BuildTarget, "bad_target_snap", Infeasible),             // targetSnap >= the target piece's snap point count
            R(BuildTarget, "no_target_piece", Blocked, Unknown),       // not loaded, or no such piece
            R(BuildTarget, "no_ground", Blocked, "not_loaded"),        // ZoneSystem.GetGroundHeight false: no terrain loaded there
            R(BuildTarget, "target_snap_missed", Blocked, Unknown),
            R(BuildTarget, "no_space", Blocked, "occupied"),           // MoreSpace: another extension or a blocking piece in range (Player.UpdatePlacementGhost)

            // plant (Planting.Check / CheckGrounded, LayoutPoints, Actions.TickPlant).
            R(Plant, "planted", Done),
            R(Plant, "ok", Pending),                                   // dry run
            R(Plant, "not_attempted", Pending),
            R(Plant, "too_close_to_planned", Infeasible),              // closer than minSpacing to an earlier point of the same request; limit = minSpacing
            R(Plant, "no_ground", Blocked, "not_loaded"),              // no Heightmap hit (Planting.Ground, Heightmap.FindHeightmap)
            R(Plant, "too_hot", Blocked, "no_shield"),                 // Plant.UpdateHealth: Ashlands outside a ShieldGenerator; a shield lifts it
            R(Plant, "too_cold", Blocked, "no_shield"),                // Plant.UpdateHealth: Mountain / DeepNorth outside a ShieldGenerator
            R(Plant, "no_sun", Blocked, Unknown),                      // a roof hit on Default, static_solid or piece: a piece or a rock
            R(Plant, "no_space", Blocked, Unknown),                    // Check's grow-space scan includes static_solid; also MoreSpace
            R(Plant, "crowds_neighbor", Blocked, "occupied"),          // a healthy neighbour plant's grow radius

            // level_area notReached (TerrainPlan.cs LevelLoop; level_<r> / raise_<r> are derived from #build_target below).
            R(LevelArea, "pending", Pending),                          // dry run
            R(LevelArea, "open", Pending),                             // still a target when the loop stopped
            R(LevelArea, "no_ground", Blocked, "not_loaded"),          // MeasureGrid: GetGroundHeight false
            R(LevelArea, "clamp_8m", Infeasible),                      // TerrainComp.ApplyToHeightmap clamps at base +- 8 m; limit = that bound
            R(LevelArea, "fill_needs_raise", Blocked, "tool"),         // no carried hoe offers raise_v2
            R(LevelArea, "fill_overshoot", Blocked, "terrain_shape"),  // FindRaise: no ground low enough near it to raise from
            R(LevelArea, "raise_reversal", Blocked, "terrain_shape"),  // FindRaise: every raise point lifts ground that started above y
            R(LevelArea, "no_seed", Blocked, "terrain_shape"),         // FindSeed: no ground at y in reach to level toward
            R(LevelArea, "no_lower_ground", Blocked, "terrain_shape"), // FindSeed: no ground at y in reach to cut toward
            R(LevelArea, "cut_limit", Blocked, Unknown),               // two level ops in a row did not move it: smoothing budget or the op itself
            R(LevelArea, "protected_nearby", Blocked, "protected"),    // HoeBanned: the op would smooth ground the request protects
            R(LevelArea, "pickaxe_no_aim", Blocked, Unknown),          // no swing from any stand digs it
            R(LevelArea, "private_zone", Blocked, "ward"),
            R(LevelArea, "no_build_zone", Blocked, Unknown),           // LevelLoop.Run: one op at its seed or raise point refused; another seed may serve the vertex

            // build_plan stuck rows: the blocker of a piece the planning pass could not attempt.
            R(BuildPlanStuck, "no_support", Blocked, "support"),       // PredictSupport: it would not stand yet
            R(BuildPlanStuck, "waiting_for", Blocked, "target"),       // its targetSnapRef piece is not done yet
            R(BuildPlanStuck, "no_target_piece", Blocked, "target"),   // no piece near the target position
            R(BuildPlanStuck, "bad_target_snap", Blocked, Unknown),    // the piece found there has too few snap points: maybe the wrong piece
            R(BuildPlanStuck, "no_ground", Blocked, "not_loaded"),     // GetGroundHeight false
            R(BuildPlanStuck, "failed", Blocked, Unknown),             // attempted this call and failed (see failures)
            R(BuildPlanStuck, "error", Blocked, Unknown),              // the support prediction failed

            // harvest (Harvest.cs TickHarvest / ResolveHarvest).
            R(Harvest, "picked", Done),
            R(Harvest, "already_picked", Done),                        // Pickable.GetPicked: already in its picked state
            R(Harvest, "not_attempted", Pending),
            R(Harvest, "gone", Blocked, Unknown),                      // no instance: removed or unloaded
            R(Harvest, "unreachable", Blocked, "unreachable"),
            R(Harvest, "not_picked", Blocked, Unknown),
            R(Harvest, "not_found", Blocked, Unknown),                 // Interaction.Resolve: unknown id or not loaded
            R(Harvest, "not_pickable", Infeasible),                    // the object has no Pickable

            // store_items kept (StoreItems.cs TickStore).
            R(StoreItems, "no_container", Blocked, "no_container"),    // Storage.TargetsFor found no target container
            R(StoreItems, "full", Blocked, "room"),
            R(StoreItems, "in_use", Blocked, "in_use"),                // in use, or the owner did not hand it over
            R(StoreItems, "error", Blocked, Unknown),                  // another transfer failure

            // run_job step rows: their stopped value; a value without a row entry takes the state of its stop kind.
            R(RunJob, "completed", Done),
            R(RunJob, "confirmed", Done),                              // an owner step marked done by confirm
            R(RunJob, "not_attempted", Pending),
            R(RunJob, "cannot_be_removed", Infeasible),                // PieceTools.RemoveNow: !Piece.m_canBeRemoved
            R(RunJob, "too_long", Infeasible),                         // Signs.Apply: text over Sign.m_characterLimit
            R(RunJob, "unsupported", Infeasible),                      // PieceTools: not a WearNTear piece
            R(RunJob, "no_build_zone", Infeasible),                    // PieceTools.RemoveNow: Location.IsInsideNoBuildLocation

            // Stops every Actions job can end with.
            S(JobStops, "completed", Completed),
            S(JobStops, "cancelled", Owner),                           // cancel_actions
            S(JobStops, "human_input", Owner),                         // Player_SetControls_Prefix: real input
            S(JobStops, "timeout", Budget),                            // the call's timeoutMs, or the job's own time cap
            S(JobStops, "dead", Blocked, "dead"),
            S(JobStops, "busy", Blocked, "busy"),                      // another action holds the job slot
            S(JobStops, "not_in_game", Error),
            S(JobStops, "error", Error),

            S(Build, "stuck", Blocked, "unreachable"),                 // MaxConsecutiveUnreachable targets in a row
            S(Build, "no_stamina", Resource, "stamina"),
            S(Build, "tool_broken", Resource, "durability"),
            S(Build, "out_of_materials", Resource, "materials"),       // HaveRequirements(CanBuild) failed
            S(Build, "input_blocked", Owner),                          // a menu is open, so the click is not read

            S(Plant, "stuck", Blocked, "unreachable"),
            S(Plant, "no_stamina", Resource, "stamina"),
            S(Plant, "tool_broken", Resource, "durability"),
            S(Plant, "out_of_seeds", Resource, "seeds"),
            S(Plant, "input_blocked", Owner),

            S(Harvest, "stuck", Blocked, "unreachable"),

            S(LevelArea, "dry_run", Completed),                        // the dry run planned its pass
            S(LevelArea, "no_progress", Blocked, Unknown),             // every open vertex blocked, or a pass that did not help
            S(LevelArea, "max_ops", Budget),
            S(LevelArea, "max_swings", Budget),
            S(LevelArea, "pickaxe_miss", Blocked, Unknown),            // MaxMisses swings changed no terrain
            S(LevelArea, "missing_station", Blocked, "station"),       // RaiseRefused: stone carried, no workbench in range
            S(LevelArea, "stuck", Blocked, "unreachable"),
            S(LevelArea, "no_stamina", Resource, "stamina"),
            S(LevelArea, "tool_broken", Resource, "durability"),
            S(LevelArea, "out_of_materials", Resource, "materials"),
            S(LevelArea, "input_blocked", Owner),

            S(BuildPlan, "max_pieces", Budget),
            S(BuildPlan, "stuck_support", Blocked, "support"),         // the pieces left wait on support or a target
            S(BuildPlan, "failed_pieces", Blocked, Unknown),           // every standing piece failed this call (see failures)
            S(BuildPlan, "main_thread_timeout", Error),
            S(BuildPlan, "missing_station", Blocked, "station"),       // materials carried, the piece's station not in range
            S(BuildPlan, "stuck", Blocked, "unreachable"),
            S(BuildPlan, "no_stamina", Resource, "stamina"),
            S(BuildPlan, "tool_broken", Resource, "durability"),
            S(BuildPlan, "out_of_materials", Resource, "materials"),
            S(BuildPlan, "input_blocked", Owner),

            S(RunJob, "waiting_owner", Owner),                         // an owner step: run_job confirm marks it done
            S(RunJob, "max_steps", Budget),
            S(RunJob, "dry_run", Completed),
            S(RunJob, "not_found", Blocked, Unknown),                  // remove_pieces: no loaded piece at the pose; set_signs: no sign there
            S(RunJob, "not_loaded", Blocked, "not_loaded"),
            S(RunJob, "too_far", Blocked, "too_far"),
            S(RunJob, "no_ownership", Blocked, "ward"),                // Signs.Apply: PrivateArea.CheckAccess, or the write was not accepted
            S(RunJob, "too_long", Error),
            S(RunJob, "no_tool", Blocked, "tool"),                     // no carried hammer
            S(RunJob, "gone", Blocked, Unknown),
            S(RunJob, "unsupported", Error),
            S(RunJob, "no_stamina", Resource, "stamina"),
            S(RunJob, "wrong_tool", Blocked, "tool"),
            S(RunJob, "cannot_be_removed", Error),
            S(RunJob, "no_build_zone", Error),
            S(RunJob, "private_zone", Blocked, "ward"),
            S(RunJob, "missing_station", Blocked, "station"),
            S(RunJob, "cannot_remove_now", Blocked, Unknown),
            S(RunJob, "timed out waiting for the game to tick", Error), // Actions.PieceAction's error text, taken as a code by Jobs.ItemError

            S(StoreItems, "nothing_to_store", Completed),
            S(StoreItems, "partial", Blocked, Unknown),                // some items kept; resource when every kept row is "full" (StoreJson)

            S(FeedStation, "gone", Blocked, Unknown),
            S(FeedStation, "no_change", Blocked, Unknown),
            S(FeedStation, "out_of_reach", Blocked, "too_far"),
            S(FeedStation, "nothing_ready", Blocked, "nothing_ready"),
            S(FeedStation, "full", Resource, "room"),
            S(FeedStation, "item_ready", Blocked, "item_ready"),       // a cooked item waits on the station
            S(FeedStation, "out_of_items", Resource, "materials"),
            S(FeedStation, "refused", Blocked, Unknown),

            S(LoadStation, "full", Resource, "room"),
            S(LoadStation, "out_of_items", Resource, "materials"),
            S(LoadStation, "no_change", Blocked, Unknown),             // the station did not take it, or the inventory is full
            S(LoadStation, "refused", Blocked, Unknown),
            S(LoadStation, "out_of_reach", Blocked, "too_far"),

            S(Craft, "gui_open", Owner),                               // InventoryGui.IsVisible: a window the player opened
            S(Craft, "station_unusable", Blocked, "station"),          // CraftingStation.InUseDistance / CheckUsable
            S(Craft, "requirements", Resource, "materials"),           // CraftPrecheck after one craft: missing_requirements or inventory_full
            S(Craft, "not_crafted", Blocked, Unknown),

            S(RepairItems, "completed", Completed),                    // InventoryGui.HaveRepairableItems false
            S(RepairItems, "click_limit", Budget),                     // the mod's 100-click cap, items still repairable

            S(MoveTo, "arrived", Completed),
            S(MoveTo, "stuck", Blocked, "stuck"),
            S(MoveTo, "blocked", Blocked, "path_blocked"),             // Replan: the path ends at a named blocker
            S(MoveTo, "path_end", Blocked, Unknown),

            S(UsePortal, "arrived", Completed),
            S(UsePortal, "walk_timeout", Budget),                      // the approach walk's own time cap (30 s, 8 s)
            S(UsePortal, "walk_stuck", Blocked, "stuck"),
            S(UsePortal, "no_teleport", Blocked, Unknown),             // the trigger refused (world key, boss, items)
            S(UsePortal, "load_timeout", Budget),                      // PortalLoadTimeoutMs: the mod's wait for the arrival
        };

        // Which groups each loop draws its rows and stops from, besides its own entries.
        private static readonly Dictionary<string, string[]> Uses = new Dictionary<string, string[]>
        {
            { Build, new[] { Placement, BuildTarget, JobStops } },
            { BuildPlan, new[] { Placement, BuildTarget, JobStops } },
            { Plant, new[] { Placement, JobStops } },
            { Harvest, new[] { JobStops } },
            { LevelArea, new[] { JobStops } },
            { RunJob, new[] { JobStops } },
            { StoreItems, new[] { JobStops } },
            { FeedStation, new[] { JobStops } },
            { CollectStation, new[] { JobStops } },
            { LoadStation, new[] { JobStops } },
            { Craft, new[] { JobStops } },
            { MoveTo, new[] { JobStops } },
            { UsePortal, new[] { JobStops } },
            { RepairItems, new string[0] },
            { BuildPlanStuck, new string[0] },
        };

        private static readonly Dictionary<string, Dictionary<string, Entry>> Rows = new Dictionary<string, Dictionary<string, Entry>>();
        private static readonly Dictionary<string, Dictionary<string, Entry>> Stops = new Dictionary<string, Dictionary<string, Entry>>();

        static ResultState()
        {
            var rowsOf = new Dictionary<string, Dictionary<string, Entry>>();
            var stopsOf = new Dictionary<string, Dictionary<string, Entry>>();
            foreach (var e in Table)
            {
                var into = e.Stop ? stopsOf : rowsOf;
                if (!into.TryGetValue(e.Loop, out var d)) into[e.Loop] = d = new Dictionary<string, Entry>(StringComparer.Ordinal);
                if (d.ContainsKey(e.Key)) throw new InvalidOperationException("ResultState: duplicate entry " + e.Loop + " " + e.Key);
                d[e.Key] = e;
            }
            foreach (var kv in Uses)
            {
                Rows[kv.Key] = Merge(rowsOf, kv.Key, kv.Value);
                Stops[kv.Key] = Merge(stopsOf, kv.Key, kv.Value);
            }
            // collect_station is the feed_station job (Actions.Station) with collect set.
            foreach (var e in Stops[FeedStation].Values) Stops[CollectStation][e.Key] = e;
            // A level_area op that failed twice for a vertex blocks it as "level_<result>" / "raise_<result>"
            // (LevelLoop.Run). The result belongs to the op at its seed or raise point, not to the vertex: another
            // point may serve it, so a permanent result of that op is blocked with an unknown cause there.
            foreach (var e in Rows[Build].Values)
            {
                if (e.Value != Blocked && e.Value != Infeasible) continue;
                foreach (var op in new[] { "level_", "raise_" })
                    if (!Rows[LevelArea].ContainsKey(op + e.Key))
                        Rows[LevelArea][op + e.Key] = new Entry
                        {
                            Loop = LevelArea, Key = op + e.Key, Value = Blocked, Cause = e.Value == Blocked ? e.Cause : Unknown
                        };
            }
            // A run_job step stops with the stop of its level_area or build_plan call.
            foreach (var sub in new[] { LevelArea, BuildPlan })
            foreach (var e in Stops[sub].Values)
                if (!Stops[RunJob].ContainsKey(e.Key)) Stops[RunJob][e.Key] = e;
        }

        private static Dictionary<string, Entry> Merge(Dictionary<string, Dictionary<string, Entry>> of, string loop, string[] groups)
        {
            var d = new Dictionary<string, Entry>(StringComparer.Ordinal);
            if (of.TryGetValue(loop, out var own))
                foreach (var e in own.Values) d[e.Key] = e;
            foreach (var g in groups)
                if (of.TryGetValue(g, out var shared))
                    foreach (var e in shared.Values)
                        if (!d.ContainsKey(e.Key)) d[e.Key] = e; // a loop's own entry wins over the group's
            return d;
        }

        // ---- lookups ----

        /// <summary>The lookup key: the reason up to its first colon (free-text tails dropped).</summary>
        public static string Key(string reason)
        {
            if (reason == null) return null;
            var i = reason.IndexOf(':');
            return i >= 0 ? reason.Substring(0, i).TrimEnd() : reason;
        }

        /// <summary>True when the table lists <paramref name="reason" /> as a row of <paramref name="loop" /> (run_job: or as one of its stops).</summary>
        public static bool RowListed(string loop, string reason)
        {
            var k = Key(reason);
            if (k == null || !Rows.TryGetValue(loop, out var d)) return false;
            return d.ContainsKey(k) || (loop == RunJob && Stops[RunJob].ContainsKey(k));
        }

        public static bool StopListed(string loop, string stopped)
        {
            var k = Key(stopped);
            return k != null && Stops.TryGetValue(loop, out var d) && d.ContainsKey(k);
        }

        /// <summary>The state of one element row of <paramref name="loop" /> whose reason is <paramref name="reason" />.</summary>
        public static RowState Row(string loop, string reason)
        {
            var k = Key(reason);
            if (k != null && Rows.TryGetValue(loop, out var d))
            {
                if (d.TryGetValue(k, out var e)) return new RowState { State = e.Value, Cause = e.Value == Blocked ? e.Cause ?? Unknown : null };
                // A run_job step row carries its step's stop: done when completed, pending when the owner or the
                // call's own limits stopped the run, blocked on the stop's cause otherwise.
                if (loop == RunJob && Stops[RunJob].TryGetValue(k, out var s))
                {
                    switch (s.Value)
                    {
                        case Completed: return new RowState { State = Done };
                        case Owner: return new RowState { State = Pending };
                        case Budget: return new RowState { State = Pending };
                        case Error: return new RowState { State = Blocked, Cause = Unknown };
                        default: return new RowState { State = Blocked, Cause = s.Cause ?? Unknown };
                    }
                }
            }
            return new RowState { State = Blocked, Cause = Unknown };
        }

        /// <summary>The stop kind of <paramref name="loop" />'s <paramref name="stopped" /> value; an unlisted value is <c>blocked</c>.</summary>
        public static string StopKind(string loop, string stopped)
        {
            var k = Key(stopped);
            return k != null && Stops.TryGetValue(loop, out var d) && d.TryGetValue(k, out var e) ? e.Value : Blocked;
        }

        // ---- JSON fragments (each starts with a comma, to append inside an open object) ----

        /// <summary>
        ///     <c>,"state":...</c> plus <c>,"cause":...</c> for a blocked row and <c>,"limit":...</c> for an
        ///     infeasible row with a measured limit; counts the row into <paramref name="counts" /> when given.
        /// </summary>
        public static string RowJson(string loop, string reason, float limit = float.NaN, Counts counts = null)
        {
            var r = Row(loop, reason);
            counts?.Add(r.State);
            return RowJson(r, limit);
        }

        /// <summary>The row fragment of an already classified row.</summary>
        public static string RowJson(RowState r, float limit = float.NaN)
        {
            var s = ",\"state\":\"" + r.State + "\"";
            if (r.Cause != null) s += ",\"cause\":\"" + r.Cause + "\"";
            if (r.State == Infeasible && !float.IsNaN(limit) && !float.IsInfinity(limit))
                s += ",\"limit\":" + limit.ToString("0.###", CultureInfo.InvariantCulture);
            return s;
        }

        // ---- build_plan pieces ----

        /// <summary>
        ///     A build_plan piece's state: done when recorded done; its failures row's state when it has one (a
        ///     stuck row of that piece carries the same); its blocker's state when the current planning pass left it
        ///     stuck; pending otherwise. The states counts and the stuck rows both come from here.
        /// </summary>
        public static RowState PlanPiece(bool done, string failureReason, string stuckBlocker)
        {
            if (done) return new RowState { State = Done };
            if (failureReason != null) return Row(BuildPlan, failureReason);
            if (stuckBlocker != null) return Row(BuildPlanStuck, stuckBlocker);
            return new RowState { State = Pending };
        }

        /// <summary>
        ///     The stuck pieces of build_plan's last planning pass, which hold only while nothing was placed after
        ///     that pass: a placed piece can be the support or the target a stuck piece waited for, and a stop before
        ///     the next pass (max_pieces, timeout) leaves those pieces untried, so pending.
        /// </summary>
        public sealed class LastPass<T> where T : class
        {
            private T _stuck;
            private bool _placedSince;

            public void Planned(T stuck)
            {
                _stuck = stuck;
                _placedSince = false;
            }

            public void Placed(int count)
            {
                if (count > 0) _placedSince = true;
            }

            /// <summary>The pass's stuck pieces, or null when there was no pass or a placement followed it.</summary>
            public T Current => _placedSince ? null : _stuck;
        }

        /// <summary><c>,"stopKind":...</c>, or nothing when the loop has no stopped value.</summary>
        public static string StopJson(string loop, string stopped)
        {
            return stopped == null ? "" : KindJson(StopKind(loop, stopped));
        }

        public static string KindJson(string kind) => ",\"stopKind\":\"" + kind + "\"";

        /// <summary>The <c>states</c> counts of a loop result.</summary>
        public sealed class Counts
        {
            public int Done, Infeasible, Blocked, Pending;

            public void Add(string state, int n = 1)
            {
                switch (state)
                {
                    case ResultState.Done: Done += n; break;
                    case ResultState.Infeasible: Infeasible += n; break;
                    case ResultState.Pending: Pending += n; break;
                    default: Blocked += n; break;
                }
            }

            public string Json()
            {
                var sb = new StringBuilder();
                sb.Append(",\"states\":{\"done\":").Append(Done.ToString(CultureInfo.InvariantCulture))
                    .Append(",\"infeasible\":").Append(Infeasible.ToString(CultureInfo.InvariantCulture))
                    .Append(",\"blocked\":").Append(Blocked.ToString(CultureInfo.InvariantCulture))
                    .Append(",\"pending\":").Append(Pending.ToString(CultureInfo.InvariantCulture)).Append('}');
                return sb.ToString();
            }
        }
    }
}

using System;
using System.Collections.Generic;
using static ValheimMCP.ResultState;

namespace ValheimMCP.Tests
{
    internal static class Program
    {
        private static int _failed;

        private static int Main()
        {
            EveryEmittedStringHasATableEntry();
            UnknownCausesAreBlockedNeverInfeasible();
            PermanentConstraintsAreInfeasible();
            ChangeableCausesAreBlockedWithTheirCause();
            ReachedAndUntriedElements();
            FreeTextTailsResolveByPrefix();
            StopKinds();
            RunJobStepRowsFollowTheirStop();
            StuckPiecesAreBlocked();
            StuckPiecesGoStaleOnPlacement();
            FailedStuckPieceMatchesItsFailure();
            RowJsonCarriesCauseAndLimitOnlyWhereC8SaysSo();
            CountsAddUp();
            Console.WriteLine(_failed == 0 ? "all checks passed" : _failed + " check(s) failed");
            return _failed == 0 ? 0 : 1;
        }

        // ---- what each loop can emit (read from the loop code) ----

        private static readonly string[] PlacementStatuses =
        {
            "not_cultivated", "no_space", "blocked_by_player", "private_zone", "no_build_zone", "wrong_biome", "out_of_reach",
            "missing_station", "needs_dirt", "not_in_dungeon", "no_teleport_area", "invalid_placement:Invalid"
        };

        // Building.cs TickBuild / ResolveTargetSnap results other than placed / ok / not_attempted.
        private static readonly string[] BuildFailures = Concat(PlacementStatuses, new[]
        {
            "bad_anchor_snap", "no_target_piece", "bad_target_snap", "no_ground", "unreachable", "no_ghost",
            "target_snap_missed", "snapped_away", "not_placed"
        });

        private static readonly Dictionary<string, string[]> EmittedRows = new Dictionary<string, string[]>
        {
            { Build, Concat(BuildFailures, new[] { "placed", "ok", "not_attempted" }) },
            { BuildPlan, BuildFailures },
            {
                Plant, Concat(PlacementStatuses, new[]
                {
                    "planted", "ok", "not_attempted", "too_close_to_planned", "no_ground", "too_hot", "too_cold", "no_sun",
                    "crowds_neighbor", "unreachable", "no_ghost", "snapped_away", "not_placed"
                })
            },
            {
                LevelArea, Concat(Prefixed("level_", BuildFailures), Prefixed("raise_", BuildFailures), new[]
                {
                    "pending", "open", "no_ground", "clamp_8m", "fill_needs_raise: no carried hoe offers raise_v2",
                    "fill_overshoot: no ground 1 m or more below y within 1.5 m to raise from without lifting past y",
                    "raise_reversal: every raise point near it would lift ground that started above y", "no_seed",
                    "no_lower_ground", "cut_limit", "protected_nearby", "pickaxe_no_aim", "private_zone", "no_build_zone"
                })
            },
            { Harvest, new[] { "picked", "already_picked", "not_attempted", "gone", "unreachable", "not_picked", "not_found", "not_pickable" } },
            { StoreItems, new[] { "no_container", "full", "in_use", "error" } },
            { BuildPlanStuck, new[] { "no_support", "waiting_for", "no_target_piece", "bad_target_snap", "no_ground", "failed", "error" } },
        };

        // Every stop each loop can emit, pinned to its stopKind ("stop=kind").
        private const string C = "completed", O = "owner", Rs = "resource", Bu = "budget", Bl = "blocked", E = "error";

        private static string[] Pin(string kind, params string[] stops) => Array.ConvertAll(stops, x => x + "=" + kind);

        private static readonly string[] JobCommon = Concat(Pin(C, "completed"), Pin(O, "cancelled", "human_input"), Pin(Bu, "timeout"),
            Pin(Bl, "dead"), Pin(E, "not_in_game"));

        private static readonly string[] LevelStops = Concat(JobCommon, Pin(C, "dry_run"), Pin(Bu, "max_ops", "max_swings"),
            Pin(Bl, "no_progress", "busy", "pickaxe_miss", "missing_station", "stuck"), Pin(E, "error"),
            Pin(Rs, "tool_broken", "no_stamina", "out_of_materials"), Pin(O, "input_blocked"));

        private static readonly string[] PlanStops = Concat(JobCommon, Pin(Bu, "max_pieces"), Pin(E, "error", "main_thread_timeout"),
            Pin(Bl, "stuck_support", "failed_pieces", "missing_station", "busy", "stuck"),
            Pin(Rs, "out_of_materials", "no_stamina", "tool_broken"), Pin(O, "input_blocked"));

        // set_signs (Signs.SetOne) and remove_pieces (Actions.PieceAction) item errors, through Jobs.ItemError.
        private static readonly string[] JobItemStops = Concat(
            Pin(Bl, "not_found", "not_loaded", "too_far", "no_ownership", "no_tool", "gone", "wrong_tool", "private_zone",
                "missing_station", "cannot_remove_now", "busy"),
            Pin(E, "too_long", "unsupported", "cannot_be_removed", "no_build_zone", "timed out waiting for the game to tick",
                "not_in_game", "error"),
            Pin(Rs, "no_stamina"), Pin(Bu, "timeout"));

        private static readonly string[] RunJobStops = Concat(LevelStops, PlanStops, JobItemStops,
            Pin(C, "completed", "dry_run"), Pin(O, "waiting_owner", "cancelled"), Pin(Bu, "max_steps"));

        private static readonly string[] StationStops = Concat(Pin(C, "completed"), Pin(E, "not_in_game"), Pin(Bu, "timeout"),
            Pin(Bl, "gone", "no_change", "out_of_reach", "nothing_ready", "item_ready", "refused"), Pin(Rs, "full", "out_of_items"),
            Pin(O, "cancelled"));

        private static readonly Dictionary<string, string[]> EmittedStops = new Dictionary<string, string[]>
        {
            { LevelArea, LevelStops },
            { Build, Concat(JobCommon, Pin(E, "error: could not equip Hammer"), Pin(Bl, "stuck"), Pin(Rs, "no_stamina", "tool_broken", "out_of_materials"), Pin(O, "input_blocked")) },
            { Plant, Concat(JobCommon, Pin(E, "error: the planting tool was unequipped"), Pin(Bl, "stuck"), Pin(Rs, "no_stamina", "tool_broken", "out_of_seeds"), Pin(O, "input_blocked")) },
            { Harvest, Concat(JobCommon, Pin(Bl, "stuck"), Pin(E, "error")) },
            { BuildPlan, PlanStops },
            { RunJob, RunJobStops },
            { StoreItems, Concat(Pin(C, "completed", "nothing_to_store"), Pin(Bl, "partial"), Pin(Bu, "timeout"), Pin(O, "cancelled")) },
            { FeedStation, StationStops },
            { CollectStation, StationStops },
            { LoadStation, Concat(Pin(C, "completed"), Pin(Rs, "full", "out_of_items"), Pin(Bl, "no_change", "refused", "out_of_reach"), Pin(Bu, "timeout"), Pin(O, "cancelled"), Pin(E, "not_in_game")) },
            { Craft, Concat(JobCommon, Pin(O, "gui_open"), Pin(Bl, "station_unusable", "not_crafted"), Pin(Rs, "requirements")) },
            { RepairItems, Concat(Pin(C, "completed"), Pin(Bu, "click_limit")) },
            { MoveTo, Concat(JobCommon, Pin(C, "arrived"), Pin(Bl, "stuck", "blocked", "path_end")) },
            { UsePortal, Concat(JobCommon, Pin(C, "arrived"), Pin(Bu, "walk_timeout", "load_timeout"), Pin(Bl, "walk_stuck", "no_teleport")) },
        };

        // ---- checks ----

        // C8: one table maps each loop's reason strings; the fallback for an unlisted one is only a safety net.
        private static void EveryEmittedStringHasATableEntry()
        {
            var missing = new List<string>();
            foreach (var kv in EmittedRows)
                foreach (var r in kv.Value)
                    if (!RowListed(kv.Key, r)) missing.Add(kv.Key + " row " + r);
            foreach (var r in RunJobStops)
                if (!RowListed(RunJob, Stop(r))) missing.Add("run_job row " + r);
            foreach (var kv in EmittedStops)
                foreach (var p in kv.Value)
                {
                    if (!StopListed(kv.Key, Stop(p))) missing.Add(kv.Key + " stop " + p);
                    else if (StopKind(kv.Key, Stop(p)) != PinnedKind(p))
                        missing.Add(kv.Key + " stop " + p + " is " + StopKind(kv.Key, Stop(p)));
                }
            Console.WriteLine("mismatches: " + (missing.Count == 0 ? "none" : string.Join("; ", missing)));
            Check(missing.Count == 0, "every emitted reason and stop has a table entry, every stop its pinned kind");
        }

        private static void UnknownCausesAreBlockedNeverInfeasible()
        {
            foreach (var loop in new[] { Build, Plant, LevelArea, Harvest, BuildPlan, RunJob, StoreItems })
                Expect(loop, "a_reason_the_table_never_saw", Blocked, Unknown);
            Expect(Plant, "no_sun", Blocked, Unknown);           // a roof piece or a rock
            Expect(Plant, "no_space", Blocked, Unknown);         // grow space scan includes static_solid
            Expect(Build, "not_placed", Blocked, Unknown);
            Expect(Build, "out_of_reach", Blocked, Unknown);
            Expect(LevelArea, "cut_limit", Blocked, Unknown);
            Expect(LevelArea, "pickaxe_no_aim", Blocked, Unknown);
            Expect(Harvest, "gone", Blocked, Unknown);
            Expect(StoreItems, "error", Blocked, Unknown);
            Check(StopKind(MoveTo, "a_stop_the_table_never_saw") == Blocked, "an unlisted stop is blocked");
            // No row the loops emit is infeasible with a cause, or blocked without one.
            foreach (var kv in EmittedRows)
                foreach (var r in kv.Value)
                {
                    var st = Row(kv.Key, r);
                    Check(st.State == Blocked ? st.Cause != null : st.Cause == null, kv.Key + " " + r + ": cause only on blocked rows");
                }
        }

        private static void PermanentConstraintsAreInfeasible()
        {
            Expect(LevelArea, "clamp_8m", Infeasible, null);
            Expect(Plant, "wrong_biome", Infeasible, null);
            Expect(Build, "wrong_biome", Infeasible, null);
            Expect(Build, "no_build_zone", Infeasible, null);
            Expect(Build, "not_in_dungeon", Infeasible, null);
            Expect(Build, "bad_anchor_snap", Infeasible, null);
            Expect(Plant, "too_close_to_planned", Infeasible, null);
            Expect(Harvest, "not_pickable", Infeasible, null);
            Expect(BuildPlan, "bad_target_snap", Infeasible, null);
        }

        private static void ChangeableCausesAreBlockedWithTheirCause()
        {
            Expect(Build, "private_zone", Blocked, "ward");
            Expect(Plant, "private_zone", Blocked, "ward");
            Expect(LevelArea, "private_zone", Blocked, "ward");
            Expect(Build, "unreachable", Blocked, "unreachable");
            Expect(Build, "no_ground", Blocked, "not_loaded");
            Expect(Build, "missing_station", Blocked, "station");
            Expect(Build, "no_space", Blocked, "occupied");          // MoreSpace counts pieces only
            Expect(Plant, "too_cold", Blocked, "no_shield");
            Expect(Plant, "not_cultivated", Blocked, "not_cultivated");
            Expect(LevelArea, "no_seed", Blocked, "terrain_shape");
            Expect(LevelArea, "protected_nearby", Blocked, "protected");
            Expect(StoreItems, "full", Blocked, "room");
            Expect(StoreItems, "no_container", Blocked, "no_container");
        }

        private static void ReachedAndUntriedElements()
        {
            Expect(Build, "placed", Done, null);
            Expect(Plant, "planted", Done, null);
            Expect(Harvest, "picked", Done, null);
            Expect(Harvest, "already_picked", Done, null);
            Expect(Build, "ok", Pending, null);          // a dry run places nothing
            Expect(Plant, "ok", Pending, null);
            Expect(Build, "not_attempted", Pending, null);
            Expect(LevelArea, "open", Pending, null);
            Expect(LevelArea, "pending", Pending, null);
        }

        private static void FreeTextTailsResolveByPrefix()
        {
            Expect(LevelArea, "fill_overshoot: no ground 1 m or more below y within 1.5 m", Blocked, "terrain_shape");
            Expect(LevelArea, "fill_needs_raise: no carried hoe offers raise_v2", Blocked, "tool");
            Expect(Build, "invalid_placement:NoSnow", Blocked, Unknown);
            Check(StopKind(Build, "error: could not equip Hammer") == Error, "build 'error: ...' stop is error");
            // A level op that failed twice takes the build result's state.
            Expect(LevelArea, "level_unreachable", Blocked, "unreachable");
            Expect(LevelArea, "raise_no_ghost", Blocked, Unknown);
            // The op at a seed or raise point failed, not the vertex: another point may serve it (LevelLoop.Run).
            Expect(LevelArea, "level_wrong_biome", Blocked, Unknown);
            Expect(LevelArea, "raise_not_in_dungeon", Blocked, Unknown);
            Expect(LevelArea, "level_no_teleport_area", Blocked, Unknown);
            Expect(LevelArea, "raise_bad_anchor_snap", Blocked, Unknown);
            Expect(LevelArea, "no_build_zone", Blocked, Unknown);
            Expect(LevelArea, "private_zone", Blocked, "ward");
            Expect(LevelArea, "level_invalid_placement:Invalid", Blocked, Unknown);
        }

        private static void StopKinds()
        {
            Kind(LevelArea, "completed", Completed);
            Kind(LevelArea, "dry_run", Completed);
            Kind(MoveTo, "arrived", Completed);
            Kind(UsePortal, "arrived", Completed);
            Kind(StoreItems, "nothing_to_store", Completed);
            Kind(Build, "human_input", Owner);
            Kind(Craft, "cancelled", Owner);
            Kind(Plant, "input_blocked", Owner);
            Kind(Craft, "gui_open", Owner);
            Kind(RunJob, "waiting_owner", Owner);
            Kind(Build, "no_stamina", Resource);
            Kind(Plant, "tool_broken", Resource);
            Kind(Plant, "out_of_seeds", Resource);
            Kind(BuildPlan, "out_of_materials", Resource);
            Kind(FeedStation, "full", Resource);
            Kind(CollectStation, "full", Resource);      // the same job as feed_station
            Kind(LoadStation, "out_of_items", Resource);
            Kind(Craft, "requirements", Resource);
            Kind(MoveTo, "stuck", Blocked);
            Kind(MoveTo, "blocked", Blocked);
            Kind(BuildPlan, "stuck_support", Blocked);
            Kind(LevelArea, "no_progress", Blocked);
            Kind(StoreItems, "partial", Blocked);
            Kind(RepairItems, "click_limit", Budget);
            Kind(LevelArea, "timeout", Budget);
            Kind(LevelArea, "max_swings", Budget);
            Kind(RunJob, "max_steps", Budget);
            Kind(UsePortal, "walk_timeout", Budget);
            Kind(Harvest, "not_in_game", Error);
            Kind(BuildPlan, "main_thread_timeout", Error);
            Kind(RunJob, "stuck_support", Blocked);      // a build_plan step's stop
            Kind(RunJob, "max_ops", Budget);             // a level_area step's stop
        }

        private static void RunJobStepRowsFollowTheirStop()
        {
            Expect(RunJob, "completed", Done, null);
            Expect(RunJob, "confirmed", Done, null);
            Expect(RunJob, "not_attempted", Pending, null);
            Expect(RunJob, "waiting_owner", Pending, null);
            Expect(RunJob, "cancelled", Pending, null);
            Expect(RunJob, "timeout", Pending, null);
            Expect(RunJob, "max_steps", Pending, null);
            Expect(RunJob, "out_of_materials", Blocked, "materials");
            Expect(RunJob, "stuck_support", Blocked, "support");
            Expect(RunJob, "no_ownership", Blocked, "ward");
            Expect(RunJob, "error", Blocked, Unknown);
            Expect(RunJob, "cannot_be_removed", Infeasible, null);
            Expect(RunJob, "max_ops", Pending, null);           // a level_area step's budget stop
            Expect(RunJob, "max_pieces", Pending, null);
        }

        // Floors F1-F4 placed after the pass that left four walls waiting for them; the next turn stops on max_pieces
        // before planning again: the walls were not tried since, so they are pending, not blocked on their targets.
        private static void StuckPiecesGoStaleOnPlacement()
        {
            var walls = new List<string> { "waiting_for", "waiting_for", "waiting_for", "waiting_for" };
            var pass = new LastPass<List<string>>();
            pass.Planned(walls);
            pass.Placed(4);
            Check(StopKind(BuildPlan, "max_pieces") == Budget, "max_pieces is a budget stop");
            Check(Tally(pass.Current, 4).Json() == ",\"states\":{\"done\":0,\"infeasible\":0,\"blocked\":0,\"pending\":4}",
                "a placement after the pass leaves its stuck pieces pending");
            Check(pass.Current == null, "no stuck rows from a stale pass");

            // A real stuck_support stop: the pass that found them stuck is the last thing that happened.
            pass.Planned(walls);
            Check(Tally(pass.Current, 4).Json() == ",\"states\":{\"done\":0,\"infeasible\":0,\"blocked\":4,\"pending\":0}",
                "stuck pieces of the current pass are blocked");
            // A chunk that placed nothing changes no support or target.
            pass.Placed(0);
            Check(pass.Current == walls, "a chunk with no placement keeps the pass current");
        }

        // A stuck row of a failed piece carries its failures row's state; done always wins.
        private static void FailedStuckPieceMatchesItsFailure()
        {
            var r = PlanPiece(false, "unreachable", "failed");
            Check(r.State == Blocked && r.Cause == "unreachable", "failed stuck piece takes its failure's cause");
            Check(PlanPiece(false, "wrong_biome", "failed").State == Infeasible, "failed stuck piece takes its failure's state");
            Check(PlanPiece(true, "unreachable", "no_support").State == Done, "a done piece is done");
            Check(PlanPiece(false, null, null).State == Pending, "an untouched piece is pending");
        }

        private static Counts Tally(List<string> stuck, int pieces)
        {
            var c = new Counts();
            for (var i = 0; i < pieces; i++) c.Add(PlanPiece(false, null, stuck != null && i < stuck.Count ? stuck[i] : null).State);
            return c;
        }

        // A build_plan piece waiting on support or its target is blocked, so stuck_support never reads as all pending.
        private static void StuckPiecesAreBlocked()
        {
            Expect(BuildPlanStuck, "no_support", Blocked, "support");
            Expect(BuildPlanStuck, "waiting_for", Blocked, "target");
            Expect(BuildPlanStuck, "no_target_piece", Blocked, "target");
            Expect(BuildPlanStuck, "failed", Blocked, Unknown);
        }

        private static void RowJsonCarriesCauseAndLimitOnlyWhereC8SaysSo()
        {
            Check(RowJson(LevelArea, "clamp_8m", 41.5f) == ",\"state\":\"infeasible\",\"limit\":41.5", "clamp_8m row carries its limit");
            Check(RowJson(LevelArea, "clamp_8m") == ",\"state\":\"infeasible\"", "no limit without a measured number");
            Check(RowJson(Build, "private_zone", 3f) == ",\"state\":\"blocked\",\"cause\":\"ward\"", "a blocked row carries a cause, never a limit");
            Check(RowJson(Build, "placed") == ",\"state\":\"done\"", "a done row carries neither");
            Check(StopJson(MoveTo, null) == "", "no stopped value, no stopKind");
            Check(StopJson(MoveTo, "arrived") == ",\"stopKind\":\"completed\"", "stopKind fragment");
        }

        private static void CountsAddUp()
        {
            var c = new Counts();
            foreach (var r in new[] { "placed", "ok", "wrong_biome", "private_zone", "not_placed", "placed" })
                RowJson(Build, r, float.NaN, c);
            Check(c.Json() == ",\"states\":{\"done\":2,\"infeasible\":1,\"blocked\":2,\"pending\":1}", "states counts each row once");
        }

        // ---- helpers ----

        private static void Expect(string loop, string reason, string state, string cause)
        {
            var r = Row(loop, reason);
            Check(r.State == state && r.Cause == cause,
                loop + " '" + reason + "' -> " + state + (cause != null ? "/" + cause : "") + " (got " + r.State + (r.Cause != null ? "/" + r.Cause : "") + ")");
        }

        private static void Kind(string loop, string stopped, string kind)
        {
            var k = StopKind(loop, stopped);
            Check(k == kind, loop + " stop '" + stopped + "' -> " + kind + " (got " + k + ")");
        }

        private static string Stop(string pinned) => pinned.Substring(0, pinned.LastIndexOf('='));
        private static string PinnedKind(string pinned) => pinned.Substring(pinned.LastIndexOf('=') + 1);

        private static string[] Prefixed(string prefix, string[] items) => Array.ConvertAll(items, s => prefix + s);

        private static string[] Concat(params string[][] parts)
        {
            var all = new List<string>();
            foreach (var p in parts) all.AddRange(p);
            return all.ToArray();
        }

        private static void Check(bool ok, string what)
        {
            if (ok) return;
            _failed++;
            Console.WriteLine("FAIL: " + what);
        }
    }
}

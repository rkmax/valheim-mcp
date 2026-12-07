using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace ValheimMCP
{
    /// <summary>
    ///     Transport sink for one MCP HTTP request: either a single response
    ///     (<see cref="WriteJson" /> / <see cref="WriteAccepted" />) or, when the
    ///     client accepts it, an SSE stream (<see cref="BeginSse" /> →
    ///     <see cref="SendSse" />* → <see cref="EndSse" />) carrying progress
    ///     notifications followed by the final result. Implementations must be safe
    ///     to call from multiple threads — the log and heartbeat threads emit
    ///     progress while the handler thread is blocked in the wait.
    /// </summary>
    internal interface IMcpTransport
    {
        bool AcceptsSse { get; }
        void WriteJson(int status, string body);
        void WriteAccepted();
        void BeginSse();
        void SendSse(string jsonMessage);
        void EndSse();
    }

    /// <summary>
    ///     Hand-rolled MCP (Model Context Protocol) over the Streamable HTTP
    ///     transport, JSON-RPC 2.0. Stateless — no session id. A request normally
    ///     gets a single <c>application/json</c> response and notifications get 202;
    ///     a long-running <c>wait_for_log</c> call carrying a progressToken instead
    ///     gets a <c>text/event-stream</c> response that streams
    ///     <c>notifications/progress</c> as it waits, then the final result. Zero
    ///     dependencies beyond the BCL + <see cref="MiniJson" /> / <see cref="Json" />.
    ///
    ///     Implements: initialize, ping, tools/list, tools/call. Tools dispatch to
    ///     <see cref="ConsoleBridge" /> on the Unity main thread via
    ///     <see cref="MainThreadDispatcher" />; <c>wait_for_log</c> blocks on
    ///     <see cref="LogWatch" />.
    /// </summary>
    internal static class McpServer
    {
        public const string ServerName = "valheim-mcp";
        public const string ServerVersion = PluginInfo.Version; // generated from ValheimMCP.csproj
        private const string DefaultProtocol = "2024-11-05";

        /// <summary>Parse a request body and drive <paramref name="tx" /> with the reply(ies).</summary>
        public static void Dispatch(string body, int commandTimeoutMs, IMcpTransport tx)
        {
            object parsed;
            try
            {
                parsed = MiniJson.Parse(body);
            }
            catch (Exception ex)
            {
                tx.WriteJson(200, ErrorResponse(null, -32700, "Parse error: " + ex.Message));
                return;
            }

            // JSON-RPC batch (array of messages). Batches never stream.
            if (parsed is List<object> batch)
            {
                var sb = new StringBuilder();
                sb.Append('[');
                var any = false;
                foreach (var item in batch)
                {
                    var r = HandleOne(item as Dictionary<string, object>, commandTimeoutMs);
                    if (r == null) continue;
                    if (any) sb.Append(',');
                    sb.Append(r);
                    any = true;
                }

                sb.Append(']');
                if (any) tx.WriteJson(200, sb.ToString());
                else tx.WriteAccepted();
                return;
            }

            var req = parsed as Dictionary<string, object>;

            // A wait_for_log call carrying a progressToken streams progress over SSE
            // (when the client accepts it); everything else is a single response.
            if (tx.AcceptsSse &&
                IsWaitForLogCall(req, out var id, out var args, out var progressToken) && progressToken != null)
            {
                StreamWaitForLog(id, args, progressToken, tx);
                return;
            }

            var single = HandleOne(req, commandTimeoutMs);
            if (single == null) tx.WriteAccepted();
            else tx.WriteJson(200, single);
        }

        /// <summary>Handle one JSON-RPC message; null = notification (no response).</summary>
        private static string HandleOne(Dictionary<string, object> req, int commandTimeoutMs)
        {
            if (req == null) return ErrorResponse(null, -32600, "Invalid Request");

            var method = req.TryGetValue("method", out var m) ? m as string : null;
            var hasId = req.TryGetValue("id", out var id);
            if (method == null) return hasId ? ErrorResponse(id, -32600, "Missing method") : null;

            switch (method)
            {
                case "initialize": return Result(id, InitializeResult(req));
                case "ping": return Result(id, "{}");
                case "tools/list": return Result(id, ToolsListResult());
                case "tools/call": return ToolsCall(id, req, commandTimeoutMs);
                default:
                    // Unknown notification (no id) → ignore; unknown request → error.
                    return hasId ? ErrorResponse(id, -32601, "Method not found: " + method) : null;
            }
        }

        private static string InitializeResult(Dictionary<string, object> req)
        {
            var proto = DefaultProtocol;
            if (req.TryGetValue("params", out var p) && p is Dictionary<string, object> pd &&
                pd.TryGetValue("protocolVersion", out var pv) && pv is string s && s.Length > 0)
                proto = s; // echo the client's requested version

            var sb = new StringBuilder();
            sb.Append("{\"protocolVersion\":").Append(Json.Str(proto))
                .Append(",\"capabilities\":{\"tools\":{}}")
                .Append(",\"serverInfo\":{\"name\":").Append(Json.Str(ServerName))
                .Append(",\"version\":").Append(Json.Str(ServerVersion)).Append("}}");
            return sb.ToString();
        }

        private static string ToolsListResult()
        {
            var sb = new StringBuilder();
            sb.Append("{\"tools\":[");
            AppendTool(sb, "run_command",
                "Run a Valheim console command (e.g. 'pos' to print the player's position, or any " +
                "registered command — call list_commands to discover them) " +
                "and return the lines it printed to the in-game console.",
                "{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"," +
                "\"description\":\"The full console command line to execute.\"}},\"required\":[\"text\"]}");
            sb.Append(',');
            AppendTool(sb, "list_commands",
                "List all registered Valheim console commands with their descriptions.",
                "{\"type\":\"object\",\"properties\":{}}");
            sb.Append(',');
            AppendTool(sb, "health",
                "Check whether Valheim is running with a world loaded (so commands can execute).",
                "{\"type\":\"object\",\"properties\":{}}");
            sb.Append(',');
            AppendTool(sb, "render_view",
                "Render a PNG of the game world at a point, using an independent off-screen camera " +
                "(does NOT move the player's view). Returns the image inline.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"x\":{\"type\":\"number\",\"description\":\"World X of the look-at point.\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z of the look-at point.\"}," +
                "\"y\":{\"type\":\"number\",\"description\":\"World Y of the look-at point. Defaults to terrain ground height; pass the feature/villager Y for interiors or elevated floors.\"}," +
                "\"yaw\":{\"type\":\"number\",\"description\":\"Camera compass azimuth in degrees (default 45).\"}," +
                "\"pitch\":{\"type\":\"number\",\"description\":\"Camera elevation above horizon in degrees: 0=level, 90=top-down (default 35).\"}," +
                "\"dist\":{\"type\":\"number\",\"description\":\"Camera distance from the look-at point in meters (default 12).\"}," +
                "\"size\":{\"type\":\"number\",\"description\":\"Square output size in pixels. Defaults to and is clamped by the mod config (render.defaultSize / minSize / maxSize).\"}" +
                "},\"required\":[\"x\",\"z\"]}");
            sb.Append(',');
            AppendTool(sb, "wait_for_log",
                "Block until a line matching 'pattern' appears in the BepInEx/Valheim log (from the MCP " +
                "server, the game, or any other mod), then return that line. Use this to wait for an " +
                "asynchronous event — e.g. a mod hot-reload completing — instead of sleeping or polling: it " +
                "returns the moment the line appears, or reports a timeout. Each log line is matched in the " +
                "form [Level:Source] message. When the request carries a progressToken, observed log lines " +
                "stream back as progress notifications while waiting.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"pattern\":{\"type\":\"string\",\"description\":\"Text to wait for, matched against each formatted log line (case-insensitive substring by default).\"}," +
                "\"regex\":{\"type\":\"boolean\",\"description\":\"Treat 'pattern' as a .NET regular expression instead of a substring (default false).\"}," +
                "\"timeoutMs\":{\"type\":\"number\",\"description\":\"Maximum time to wait in milliseconds. Clamped to the server's configured maximum (default 120000).\"}" +
                "},\"required\":[\"pattern\"]}");
            sb.Append(',');
            AppendTool(sb, "get_log",
                "Fetch recent lines from the in-memory BepInEx/Valheim log buffer (the MCP server, the " +
                "game, and every other mod) — i.e. tail the log on demand, including on a dedicated " +
                "server whose log file isn't directly accessible. Omit 'since' to get the most recent " +
                "lines; pass the 'cursor' value from a previous call as 'since' to get only what's new " +
                "since then (incremental polling). Optionally filter with 'contains' (case-insensitive " +
                "substring) or 'regex'. The first output line is a header: 'cursor=<n> returned=<k> " +
                "matching=<t> dropped=<d>' — pass that cursor back as 'since' next time; dropped>0 means " +
                "older lines were evicted from the buffer between calls (a gap). Unlike wait_for_log " +
                "(which blocks for a pattern), this returns immediately with whatever is buffered.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"since\":{\"type\":\"number\",\"description\":\"Return only lines after this cursor (from a prior get_log call). Omit for the most recent lines.\"}," +
                "\"maxLines\":{\"type\":\"number\",\"description\":\"Max lines to return (default 200, clamped to the server's configured maximum).\"}," +
                "\"contains\":{\"type\":\"string\",\"description\":\"Only return lines containing this text (case-insensitive substring).\"}," +
                "\"regex\":{\"type\":\"boolean\",\"description\":\"Treat 'contains' as a .NET regular expression instead of a substring (default false).\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "get_player",
                "Read the local player's state as JSON (no console command): position, yaw, biome, " +
                "health/stamina/eitr with maximums, carry weight vs max, flags (inWater, isDead, " +
                "isEncumbered, isSleeping, inInterior), active status effects (with remaining seconds " +
                "when timed), consumed foods (with remaining seconds), skills with levels and progress (0..1 toward the next level), and equipped " +
                "items by slot, guardianPower ({name, cooldown} or null), velocity {x, y, z}, onGround, " +
                "groundSlopeDeg (slope of the ground under the feet in degrees, null in the air). Returns {\"ok\":false,\"error\":\"not in game\"} when no world is loaded.",
                "{\"type\":\"object\",\"properties\":{}}");
            sb.Append(',');
            AppendTool(sb, "get_inventory",
                "Read the local player's inventory as JSON: every item with prefab name, display-name " +
                "token, type, stack/maxStack, quality, durability/maxDurability (null when the item has " +
                "none), weight, grid position and equipped flag, plus slotsUsed/slotsTotal, totalWeight " +
                "and maxCarryWeight.",
                "{\"type\":\"object\",\"properties\":{}}");
            sb.Append(',');
            AppendTool(sb, "get_world",
                "Read world time and weather as JSON: day number, dayFraction (0..1), isDay/isNight, " +
                "current environment (weather) name, isWet (rain/thunder weather), isFreezing, isCold, " +
                "wind direction vector and intensity.",
                "{\"type\":\"object\",\"properties\":{}}");
            sb.Append(',');
            AppendTool(sb, "get_nearby",
                "List entities around the local player as JSON, nearest first (capped at 200; " +
                "'truncated' is true when the cap was hit). Each entry has kind, id (\"<userID>:<id>\", the " +
                "handle interact, harvest, lock_target, drop_item and the piece tools take), prefab name, " +
                "distance, position, hover (the text the game shows under the crosshair, rich-text tags " +
                "removed, when the object has one) and per-kind extras: characters (faction, level, " +
                "health/maxHealth, isPlayer, isTamed, isBoss, isAlerted), pickables (picked, item, amount), " +
                "trees and logs (health/maxHealth, minToolTier), items (item, stack, quality), tombstones " +
                "(owner, yours, items: the id interact takes to recover it), pieces " +
                "(piece, category, healthRatio 0..1 for buildable pieces), destructibles incl. ore rocks " +
                "(type, minToolTier, health when tracked). Pieces that are plants also carry plantStatus " +
                "(Healthy | NoSun | NoSpace | WrongBiome | NotCultivated | TooHot | TooCold | " +
                "NoAttachPiece) and growRadius. Stations carry station: smelters, kilns, windmills, " +
                "spinning wheels and refineries {type:smelter, queued, maxQueued, queue, fuel, maxFuel, " +
                "fuelItem, processed, processedItem, accepts}; fermenters {status (Empty | Fermenting | " +
                "Ready), content, progress, accepts}; beehives {honey, maxHoney}; cooking stations " +
                "{slots:[{item, status (NotDone | Done | Burnt)}], fuel/maxFuel/fuelItem when fuelled, " +
                "accepts}; fires {fuel, maxFuel, infinite, burning, fuelItem}; portals {tag, connected}. " +
                "Crafting stations (workbench, forge, cauldron, stonecutter...) carry station " +
                "{type:'crafting', name, level, canRepair, usable, reason}; usable is the game's " +
                "roof/cover/fire check and reason says why it fails. The game only loads the objects of " +
                "the 64 m zones around the player (how many depends on the Simulation distance setting): " +
                "loadedRadius is how far every object is loaded, and past it only objects the game keeps " +
                "as distant can show, so count 0 beyond loadedRadius does not mean there is none; look " +
                "farther in the world save or walk closer.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"radius\":{\"type\":\"number\",\"description\":\"Search radius in meters around the player (default 30, max 300; only loadedRadius of it is fully loaded).\"}," +
                "\"name\":{\"type\":\"string\",\"description\":\"Only include entities whose prefab name contains this text (case-insensitive), e.g. 'sapling_'. Applied before the 200 cap.\"}," +
                "\"kinds\":{\"type\":\"array\",\"items\":{\"type\":\"string\",\"enum\":[\"characters\",\"pickables\",\"trees\",\"logs\",\"items\",\"tombstones\",\"pieces\",\"destructibles\"]}," +
                "\"description\":\"Entity kinds to include. Defaults to all kinds.\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "swing",
                "Make the local player attack 'count' times with the currently equipped weapon or tool, " +
                "in the current look direction, without moving (the player should already face the " +
                "target, e.g. a tree or rock). Blocks until every swing has been started or the job " +
                "stops early, then returns JSON: requested, started, stopped (completed | no_stamina | " +
                "no_weapon | dead | not_in_game | timeout | cancelled), stamina, elapsedMs. 'no_weapon' " +
                "also covers fists and a weapon lacking the requested attack. Only one swing job runs " +
                "at a time: a concurrent call returns {\"ok\":false,\"error\":\"busy\"}.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"count\":{\"type\":\"integer\",\"description\":\"Number of attacks to perform (default 1, max 20).\"}," +
                "\"secondary\":{\"type\":\"boolean\",\"description\":\"Use the weapon's secondary attack instead of the primary (default false).\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "cancel_actions",
                "Stop any running swing or move_to job (its call returns stopped:\"cancelled\"), and a running build_plan, level_area or run_job; injected " +
                "movement is dropped on the next input tick. Returns {\"ok\":true}.",
                "{\"type\":\"object\",\"properties\":{}}");
            sb.Append(',');
            AppendTool(sb, "look_at",
                "Turn the local player's look direction (yaw and pitch; the camera follows and swing " +
                "attacks along it) toward a world point. Returns {\"ok\":true,\"yaw\":<degrees>}.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"x\":{\"type\":\"number\",\"description\":\"World X of the point to look at.\"}," +
                "\"y\":{\"type\":\"number\",\"description\":\"World Y of the point to look at.\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z of the point to look at.\"}" +
                "},\"required\":[\"x\",\"y\",\"z\"]}");
            sb.Append(',');
            AppendTool(sb, "move_to",
                "Walk the local player in a straight line (no pathfinding) to the world XZ point (or to " +
                "the saved map pin named by 'pin'), facing " +
                "the direction of travel, stopping within stopDistance. With path:true it first runs " +
                "find_path and walks through the navmesh waypoints instead (around walls, e.g. inside a " +
                "crypt); no path at all returns {\"ok\":false,\"error\":\"no path\"}. Blocks until the job stops and " +
                "returns JSON: stopped (arrived | stuck | timeout | cancelled | human_input | dead | " +
                "not_in_game | path_end = a partial path ran out short of the target | blocked = the path ends " +
                "at the named blocker), distance (remaining meters), path ({found, length, waypoints, reached, " +
                "replans, blocker (as find_path), ladders (count climbed, with y only)} of the last path walked, path mode only), elapsedMs. " +
                "With y the target is on that level (an upper floor of a building): it walks the navmesh path to " +
                "(x,y,z) over floors and stairs, and when no direct path exists also climbs ladders (wood_stepladder, " +
                "Piece_grausten_stone_ladder) by walking into them; it arrives only within stopDistance (XZ) and 1 m " +
                "of the height the path ends at. " +
                "In path mode the player slows to walk speed into sharp turns, and where a partial path runs out " +
                "or the player gets stuck the job queries the navmesh again from where the player stands and keeps " +
                "walking (up to 8 replans; it stops once a replan gains under 1 m on the target). 'stuck' = under " +
                "0.3 m of progress in 3 s. On ground steeper than 38°, where a walking player slides back, it " +
                "runs while stamina lasts. Any real player input (movement, " +
                "attack, block, jump, crouch, dodge, autorun) ends " +
                "the job with human_input. Shares the single action slot with swing: a concurrent call " +
                "returns {\"ok\":false,\"error\":\"busy\"}. " +
                "The result has stopKind: completed, owner, resource, budget, blocked or error.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"x\":{\"type\":\"number\",\"description\":\"Target world X.\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"Target world Z.\"}," +
                "\"y\":{\"type\":\"number\",\"description\":\"Target world Y: walk to that level (e.g. an upper floor) over floors, stairs and ladders. Implies path:true. Default: no level, the ground under x/z as before.\"}," +
                "\"pin\":{\"type\":\"string\",\"description\":\"Walk to this saved map pin instead of x/z (exact name, else the only case-insensitive match).\"}," +
                "\"stopDistance\":{\"type\":\"number\",\"description\":\"Stop when within this many meters (XZ) of the target (default 1.5).\"}," +
                "\"run\":{\"type\":\"boolean\",\"description\":\"Run instead of jog (default false).\"}," +
                "\"timeoutMs\":{\"type\":\"integer\",\"description\":\"Give up after this many milliseconds (default 20000, max 300000).\"}," +
                "\"path\":{\"type\":\"boolean\",\"description\":\"Follow the game's navmesh path (as find_path with the humanoid agent and the default y) instead of a straight line (default false).\"}," +
                "\"jump\":{\"type\":\"boolean\",\"description\":\"Jump when the player makes no progress for 1 s (a step, root or rock in the way), at most 5 times; the result then carries jumps (default false).\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "find_path",
                "Find a walkable path from the local player to a world point over the game's own navmesh " +
                "(Pathfinding.GetPath, the query creature AI uses, so it works inside dungeons such as " +
                "Sunken Crypts). Does not move the player. The game builds navmesh tiles on demand, so a " +
                "query over an area not walked recently is repeated until a full path appears or waitMs " +
                "ends. Returns {ok, found (full path to the target), partial (a path that stops short), " +
                "agent, from, to (target with the y used), length (meters along the path), endGap (meters " +
                "from the path's last point to the target), next ({index,x,y,z}: first waypoint at least " +
                "2 m away, the one to head for), pinged, attempts, elapsedMs, tilesRequested (navmesh tiles " +
                "requested between the endpoints), blocker ({name,type,x,y,z,distance} or null: the mineable or " +
                "breakable object a partial path ends against, e.g. a Sunken Crypt mud pile; mine it and query " +
                "again once the navmesh rebuilds, about 5 s), waypoints:[{x,y,z}]}; no " +
                "path at all gives found:false, partial:false, waypoints:[]. With ping:true it also map-pings " +
                "'next' (call again as the player moves to step through the maze). Built floors and stairs are part " +
                "of the navmesh, so a y on an upper floor finds a path up the stairs; with ladders:true a query with no " +
                "direct full path also tries routes that climb ladders, and the result carries ladders:[{name,x,y,z,up," +
                "waypoint (index the climb ends at)}]. The result also carries reachable (yes: a full path; no: no full path " +
                "inside the searched area, the endpoints' bounding box plus one navmesh tile, while every tile " +
                "there is built and both endpoints are in loaded zones; a detour leaving that area is not ruled out; " +
                "unknown: tiles still unbuilt, an endpoint not loaded, or the area too large to check, so query again " +
                "closer or later) and creatures:[{id, name, tamed, position, pathDistance}] for characters within 1 m " +
                "of the path, which the navmesh does not hold.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"x\":{\"type\":\"number\",\"description\":\"Target world X.\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"Target world Z.\"}," +
                "\"y\":{\"type\":\"number\",\"description\":\"Target world Y. Default: the player's Y inside a dungeon (interiors sit near y 5000), else the ground height at x/z.\"}," +
                "\"pin\":{\"type\":\"string\",\"description\":\"Target this saved map pin instead of x/z (exact name, else the only case-insensitive match).\"}," +
                "\"agent\":{\"type\":\"string\",\"description\":\"Navmesh agent type (Pathfinding.AgentType name, case-insensitive): Humanoid (default; the player's size), HumanoidNoSwim, HumanoidAvoidWater, TrollSize, ...\"}," +
                "\"ladders\":{\"type\":\"boolean\",\"description\":\"Also route over ladders (wood_stepladder, Piece_grausten_stone_ladder) when no direct full path exists (default false).\"}," +
                "\"ping\":{\"type\":\"boolean\",\"description\":\"Map-ping the next waypoint (default false).\"}," +
                "\"waitMs\":{\"type\":\"integer\",\"description\":\"How long to keep retrying while the navmesh builds (default 5000, max 15000).\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "plant",
                "Plant crops/saplings through the game's own build path: equips the cultivator (or " +
                "whichever carried tool lists the piece), walks within reach of each point and places " +
                "the piece, paying seeds, stamina and tool durability and raising Farming exactly like " +
                "a manual click. Layout modes: 'grid' (rows x cols, or rows + count, starting at x,z), " +
                "'fill' (count plants on a lattice inside a circle, keeping only cells that pass the " +
                "checks), 'points' (explicit list) and the plant_capacity areas 'field' (cultivated " +
                "ground 4-connected to x,z within 25 m, cut by constructions), 'circle' and 'square' " +
                "(diameter / side 'size'): the same lattice as plant_capacity (spacing = growing distance " +
                "+ 0.01 m, ground normal y >= 0.8), planting the first min(count or 300, seeds) points " +
                "that pass the checks along a square spiral out of the anchor (a compact block around it, " +
                "walked in serpentine rows), so repeated calls with the same anchor grow the block outward. " +
                "Rows run along compass heading 'angle' (0 = +Z, " +
                "90 = +X); each next row sits rowSpacing to the right of that heading (negative = left). " +
                "Spacing defaults to the piece's minimum growing distance (growRadius + collider), and " +
                "smaller spacing is rejected. Before each placement a point is checked like the game's " +
                "Plant.HaveGrowSpace / HaveRoof: cultivated ground, biome, ward, roof, no obstacle within " +
                "growRadius and no healthy neighbour stunted by it; failing points are skipped with a " +
                "reason. dryRun returns the layout and per-point verdicts without moving. preview (with " +
                "dryRun, else bad_args) also shows a local ghost of the piece at each point whose verdict " +
                "is ok, as preview_plan makes its ghosts (only this player sees them; nothing placed, " +
                "spent or saved), replacing the shown preview (plan or sow); the cap is then " +
                "min(count or seeds, seeds, 2000) instead of 300, and the reply adds preview:{shown, " +
                "capped} (capped: more points would pass). clear_preview removes them. Blocks until " +
                "done and returns per-point results (planted | not_cultivated | no_space | " +
                "crowds_neighbor | no_sun | wrong_biome | private_zone | no_build_zone | unreachable | " +
                "too_close_to_planned | not_placed | ...), totals, seedsLeft, toolDurability and stopped " +
                "(completed | out_of_seeds | no_stamina | tool_broken | human_input | input_blocked | " +
                "stuck | timeout | cancelled | dead). Any real player input stops it. Needs the game " +
                "window taking input (no console, inventory, map or chat open). Shares the action slot " +
                "with move_to/swing. " +
                "Each results row has state (done, infeasible, blocked with cause, pending); the result has states counts and stopKind.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"piece\":{\"type\":\"string\",\"description\":\"Plant piece prefab, e.g. sapling_onion, sapling_carrot, sapling_turnip, sapling_barley, sapling_flax, Beech_Sapling. An unknown name returns the list the carried tools offer.\"}," +
                "\"mode\":{\"type\":\"string\",\"enum\":[\"grid\",\"fill\",\"points\",\"field\",\"circle\",\"square\"]}," +
                "\"x\":{\"type\":\"number\",\"description\":\"grid: world X of the first plant of the first row. fill: world X of the circle centre. field/circle/square: area anchor (default: player position).\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"grid: world Z of the first plant of the first row. fill: world Z of the circle centre. field/circle/square: area anchor (default: player position).\"}," +
                "\"angle\":{\"type\":\"number\",\"description\":\"Row heading in compass degrees (0 = +Z/north, 90 = +X/east). Default 0; circle/square: player yaw; field: from the parcel, as plant_capacity.\"}," +
                "\"size\":{\"type\":\"number\",\"description\":\"circle: diameter, square: side, in meters (1..60).\"}," +
                "\"rows\":{\"type\":\"integer\",\"description\":\"grid: number of rows.\"}," +
                "\"cols\":{\"type\":\"integer\",\"description\":\"grid: plants per row. Optional when count is given (then ceil(count/rows)).\"}," +
                "\"count\":{\"type\":\"integer\",\"description\":\"grid: cap on plants (fills whole rows first). fill: plants to place (required). field/circle/square: cap (default 300).\"}," +
                "\"radius\":{\"type\":\"number\",\"description\":\"fill: circle radius in meters.\"}," +
                "\"spacing\":{\"type\":\"number\",\"description\":\"Meters between plants along a row. Default and minimum: the piece's growing distance.\"}," +
                "\"rowSpacing\":{\"type\":\"number\",\"description\":\"Meters between rows (negative = rows go to the left). Default: spacing.\"}," +
                "\"points\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}},\"required\":[\"x\",\"z\"]},\"description\":\"points: world XZ of each plant.\"}," +
                "\"dryRun\":{\"type\":\"boolean\",\"description\":\"Only lay out and check the points; do not move or plant (default false).\"}," +
                "\"preview\":{\"type\":\"boolean\",\"description\":\"Requires dryRun: true. Also show a local ghost at each point that would be planted, up to 2000, replacing the shown preview (default false).\"}," +
                "\"timeoutMs\":{\"type\":\"integer\",\"description\":\"Give up after this many milliseconds (default 8 s per point + 15 s, max 600000).\"}" +
                "},\"required\":[\"piece\",\"mode\"]}");
            sb.Append(',');
            AppendTool(sb, "plant_capacity",
                "How many plants of each carried seed fit in an area, without planting or moving: one " +
                "row per plant piece of 'kind' (crops = needs cultivated ground, trees = the rest) that a " +
                "carried tool offers and whose seed the player carries, sorted by name: {piece, seedItem, " +
                "name, yieldItem and yieldName (what the grown plant gives when picked; absent when it is " +
                "not a pickable, e.g. trees), seeds (carried), capacity, spacing}. capacity counts the lattice points (anchored " +
                "at the centre, rows along 'angle', spacing = growing distance + 0.01 m) that pass plant's " +
                "checks on ground whose normal y >= 0.8. 'field': cultivated, flat-enough cells " +
                "4-connected to the anchor cell, each less than 0.3 m above or below the cell it was " +
                "reached from and never across a fence, wall or beam, within 25 m. 'circle' / 'square': diameter / side 'size', the square's " +
                "edges along 'angle'. field without 'angle': rows follow the existing crops on the " +
                "parcel (their nearest-neighbour headings; with no x,z the anchor also moves onto their " +
                "grid, so the lattice continues it), else the parcel's straight edges, else the player " +
                "yaw; of the four headings mod 90, the one closest to the yaw. " +
                "plant with the same mode and area arguments plants on this lattice; pass back center and angle to keep it. " +
                "Returns {ok, kind, shape, size, center:{x,z}, angle, elapsedMs, rows}. Errors: " +
                "not_in_game, no_cultivator, not_on_cultivated (field anchor), bad_args: <text>.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"kind\":{\"type\":\"string\",\"enum\":[\"crops\",\"trees\"]}," +
                "\"shape\":{\"type\":\"string\",\"enum\":[\"field\",\"circle\",\"square\"],\"description\":\"Default: field for crops, circle for trees.\"}," +
                "\"size\":{\"type\":\"number\",\"description\":\"circle: diameter, square: side, in meters (1..60). Ignored for field.\"}," +
                "\"x\":{\"type\":\"number\",\"description\":\"Area anchor world X (default: player position).\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"Area anchor world Z (default: player position).\"}," +
                "\"angle\":{\"type\":\"number\",\"description\":\"Lattice rows / square edges in compass degrees (default: player yaw; field: from the crops or the parcel's edges, see above).\"}" +
                "},\"required\":[\"kind\"]}");
            sb.Append(',');
            AppendTool(sb, "get_containers",
                "List every loaded container (chests, carts, tombstones...) within radius of the local " +
                "player as JSON, nearest first: id (\"<userID>:<id>\", the handle transfer_items takes), " +
                "prefab, name, pos, distance, inUse (open by someone or a cart being pulled), owner " +
                "(self | other | none), slotsUsed/slotsTotal, sign (text of the nearest sign mounted " +
                "above it, within 2.5 m horizontally, rich-text tags stripped; null if none), signRaw, " +
                "and items [{prefab, name, stack, quality}]. A base with every chest full passes the MCP " +
                "output limit even at radius 10: to find where an item is, pass item; to list chests, " +
                "carts and their signs only, pass items=false.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"radius\":{\"type\":\"number\",\"description\":\"Search radius in meters around the player (default 20, max 60).\"}," +
                "\"name\":{\"type\":\"string\",\"description\":\"Only include containers whose prefab name contains this text (case-insensitive), e.g. 'Cart' or 'piece_chest'.\"}," +
                "\"item\":{\"type\":\"string\",\"description\":\"Only include containers holding an item whose prefab or in-game name contains this text (case-insensitive), e.g. 'Blackwood' or 'Fine Wood', and list only those items; slotsUsed still counts every stack.\"}," +
                "\"items\":{\"type\":\"boolean\",\"description\":\"false: leave every items list empty (ids, signs and slots only). Default true.\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "transfer_items",
                "Move item stacks between placed containers (ids from get_containers) or between a " +
                "container and the local player's inventory (id \"player\"), with no UI click. Gains each " +
                "container the way opening it in game does (the current owner must hand over ownership; " +
                "refused while another player has it open or pulls the cart), locks it while moving and " +
                "releases it after. Stacks onto existing stacks first, then empty slots; items keep " +
                "quality, durability, variant and crafter. When the target fills it stops and reports what " +
                "is left. Containers must be loaded and within 60 m; a container paired with \"player\" " +
                "must be within the player's interaction reach (about 5 m from the eye, as for opening " +
                "it). From \"player\", equipped items stay unless named in 'items' (then they are " +
                "unequipped first, as the inventory window does). mode \"stackAll\" (from \"player\") is the " +
                "window's Place stacks button: every player stack whose item the container already holds, " +
                "never equipped ones. mode \"takeAll\" (to \"player\") is its Take all button. Returns {ok, " +
                "moved:[{prefab, amount}], left:[{prefab, amount, reason (target_full | not_in_source | " +
                "equipped | quest_item)}], stopped (completed | target_full)}; errors (ok:false, error, detail): " +
                "not_in_game, not_found, not_loaded, too_far, in_use, same_container, no_ownership, " +
                "bad_mode, teleporting. Shares the action slot with move_to/swing/plant: a concurrent " +
                "call returns {\"ok\":false,\"error\":\"busy\"}.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"from\":{\"type\":\"string\",\"description\":\"Source container id from get_containers, or \\\"player\\\" for the player's inventory.\"}," +
                "\"to\":{\"type\":\"string\",\"description\":\"Target container id from get_containers, or \\\"player\\\" for the player's inventory.\"}," +
                "\"items\":{\"type\":\"array\",\"items\":{\"type\":\"string\"},\"description\":\"Item prefab names to move (e.g. 'Stone', 'Wood'). Default: every item. Ignored by stackAll and takeAll.\"}," +
                "\"amount\":{\"type\":\"integer\",\"description\":\"Cap on units moved per prefab. Default: all. Ignored by stackAll and takeAll.\"}," +
                "\"mode\":{\"type\":\"string\",\"enum\":[\"items\",\"stackAll\",\"takeAll\"],\"description\":\"items (default): the listed stacks; stackAll: Place stacks from player into the container; takeAll: Take all from the container into player.\"}" +
                "},\"required\":[\"from\",\"to\"]}");
            sb.Append(',');
            AppendTool(sb, "get_signs",
                "List every loaded sign within radius of the local player as JSON, nearest first: id " +
                "(\"<userID>:<id>\", the handle set_sign takes), pos, distance, text (as written, with " +
                "rich-text tags) and textStripped (tags removed).",
                "{\"type\":\"object\",\"properties\":{" +
                "\"radius\":{\"type\":\"number\",\"description\":\"Search radius in meters around the player (default 20, max 60).\"}," +
                "\"contains\":{\"type\":\"string\",\"description\":\"Only include signs whose stripped text contains this (case-insensitive).\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "set_sign",
                "Write a sign's text with no UI, through the game's own Sign.SetText (what confirming the " +
                "sign dialog calls): claims the sign, sets its text and author, and syncs to the server and " +
                "other players like a hand edit. Pick the sign by id (from get_signs) or by x, y, z (nearest " +
                "loaded sign within 0.5 m). Text may carry rich-text tags; longer than the sign's character " +
                "limit (50) is rejected, never truncated. The sign must be loaded, within 60 m and outside " +
                "any ward the player has no access to. Returns {ok, id, pos, old, new}; with 'signs' (batch, " +
                "at most 50) returns {ok, written, failed, results:[{index, ok, ...}]}. Errors (ok:false, " +
                "error, detail): not_in_game, not_found, not_loaded, too_far, too_long, no_ownership.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"id\":{\"type\":\"string\",\"description\":\"Sign id from get_signs.\"}," +
                "\"x\":{\"type\":\"number\",\"description\":\"World X of the sign (with y and z, instead of id).\"}," +
                "\"y\":{\"type\":\"number\",\"description\":\"World Y of the sign.\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z of the sign.\"}," +
                "\"text\":{\"type\":\"string\",\"description\":\"New text, rich-text tags allowed (at most 50 characters, tags included).\"}," +
                "\"signs\":{\"type\":\"array\",\"description\":\"Batch form instead of id/x,y,z/text: each item takes id or x,y,z, and text.\",\"items\":{\"type\":\"object\",\"properties\":{" +
                "\"id\":{\"type\":\"string\"},\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"},\"text\":{\"type\":\"string\"}" +
                "},\"required\":[\"text\"]}}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "get_pins",
                "List the local player's saved map pins as JSON, nearest first: name, type (fire | house | " +
                "hammer | dot | portal for the map's pin icons, else the game's PinType such as Death, Bed, " +
                "Boss), x, z, distance (to the player, or to x/z when given), checked (crossed out on the " +
                "map), shared (came from a shared map). Returns {ok, total, pins} with at most 500 pins.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"name\":{\"type\":\"string\",\"description\":\"Only pins whose name contains this text (case-insensitive).\"}," +
                "\"x\":{\"type\":\"number\",\"description\":\"Measure distance from this world X instead of the player (needs z).\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"Measure distance from this world Z instead of the player (needs x).\"}," +
                "\"radius\":{\"type\":\"number\",\"description\":\"Only pins within this many meters (XZ). Default: no limit.\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "add_pin",
                "Add saved pins to the local player's map through the game's own AddPin: they show up at " +
                "once and the game writes them to the character on its next save. A pin with the same name " +
                "and type within 1 m is skipped. Returns {ok, added:[{name,x,z}], skipped:[{name,x,z}]}.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"pins\":{\"type\":\"array\",\"description\":\"Pins to add (at most 50).\",\"items\":{\"type\":\"object\",\"properties\":{" +
                "\"name\":{\"type\":\"string\",\"description\":\"Label shown on the map.\"}," +
                "\"x\":{\"type\":\"number\",\"description\":\"World X.\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z.\"}," +
                "\"type\":{\"type\":\"string\",\"enum\":[\"fire\",\"house\",\"hammer\",\"dot\",\"portal\"],\"description\":\"Pin icon (default dot).\"}" +
                "},\"required\":[\"name\",\"x\",\"z\"]}}" +
                "},\"required\":[\"pins\"]}");
            sb.Append(',');
            AppendTool(sb, "remove_pin",
                "Remove the local player's saved pins whose name matches exactly (every pin with that " +
                "name). Returns {ok, removed:[{name,x,z}], notFound:[name]}.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"names\":{\"type\":\"array\",\"items\":{\"type\":\"string\"},\"description\":\"Exact pin names.\"}" +
                "},\"required\":[\"names\"]}");
            sb.Append(',');
            AppendTool(sb, "ping",
                "Ping a point on the map, the same ping the map's ping icon sends: every player sees it " +
                "for a few seconds. Give x and z, or the name of a saved pin (exact, else the only " +
                "case-insensitive match). Returns {ok, x, z}.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"x\":{\"type\":\"number\",\"description\":\"World X.\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z.\"}," +
                "\"pin\":{\"type\":\"string\",\"description\":\"Saved pin name to ping instead of x/z.\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "draw_route",
                "Draw a named route on the local player's large map and minimap as a line through the " +
                "given world points, in order (a sea or land route to follow). Drawing a name again " +
                "replaces that route. Routes are not pins: nothing is saved with the character, and they " +
                "stay until clear_route or until the player leaves the world. Needs the RouteLines mod. " +
                "Returns {ok, route:{name, color, label, points, length, start:{x,z}, end:{x,z}}}.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"name\":{\"type\":\"string\",\"description\":\"Route name, the key for clear_route.\"}," +
                "\"points\":{\"type\":\"array\",\"description\":\"At least 2 and at most 4000 world points, in travel order.\",\"items\":{\"type\":\"object\",\"properties\":{" +
                "\"x\":{\"type\":\"number\",\"description\":\"World X.\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z.\"}" +
                "},\"required\":[\"x\",\"z\"]}}," +
                "\"color\":{\"type\":\"string\",\"description\":\"HTML colour such as #ff8800, #ff880080 or red. Default: the replaced route's colour, else the next of a fixed palette.\"}," +
                "\"label\":{\"type\":\"string\",\"description\":\"Text shown at the first point on the large map. Default: none.\"}" +
                "},\"required\":[\"name\",\"points\"]}");
            sb.Append(',');
            AppendTool(sb, "clear_route",
                "Remove the route named 'name' from the map, or every route when 'name' is omitted. " +
                "Needs the RouteLines mod. Returns {ok, cleared:[name], notFound:[name]}.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"name\":{\"type\":\"string\",\"description\":\"Route to remove. Default: all routes.\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "list_routes",
                "List the routes drawn on the map, in drawing order. Needs the RouteLines mod. Returns " +
                "{ok, routes:[{name, color, label, points, length, start:{x,z}, end:{x,z}}]}; length is in " +
                "meters over XZ.",
                "{\"type\":\"object\",\"properties\":{}}");
            sb.Append(',');
            AppendTool(sb, "consume_item",
                "Eat a food or drink a mead from the local player's inventory, as using it from the " +
                "inventory screen does, with the game's own rules: three food slots, a food can be eaten " +
                "again only after half its time has passed, and a mead is refused while an effect of the " +
                "same kind is active (the error says how many seconds are left). Returns {ok, consumed, " +
                "name, left, foods:[{prefab, remainingTime, health, stamina, eitr}]}.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"item\":{\"type\":\"string\",\"description\":\"Prefab id (MushroomOmelette), name token ($item_mushroomomelette) or shown name (Mushroom Omelette), case-insensitive.\"}" +
                "},\"required\":[\"item\"]}");
            sb.Append(',');
            AppendTool(sb, "get_resources",
                "List the resource and place pins the ResourcePins mod keeps (ore, bushes, trees, crypts, " +
                "camps...), nearest first, as JSON {pins:[{prefab, name, kind (resource | place), x, z, " +
                "count, readyIn, looted}]}. readyIn is the seconds until a bush pin showing the X has a " +
                "bush ready; looted is for places with known loot chests. Needs the ResourcePins mod.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"x\":{\"type\":\"number\",\"description\":\"World X of the centre (default: the player's).\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z of the centre (default: the player's).\"}," +
                "\"radius\":{\"type\":\"number\",\"description\":\"Search radius in meters over XZ (default 100, max 500).\"}," +
                "\"filter\":{\"type\":\"string\",\"description\":\"Case-insensitive text in the prefab or shown name, e.g. 'copper'.\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "lock_target",
                "Lock a creature, by the id get_nearby gives it, so BallisticLock aims at it: afterwards " +
                "'swing' throws spears, shoots staffs and throws bombs at the target. Bows need drawing, " +
                "which swing does not do, so they are not covered. The lock stays until release_target, " +
                "until the target dies or unloads, or until the player presses the lock key. Needs the " +
                "BallisticLock mod. Returns {ok, state} (see target_state) or the reason it was refused.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"id\":{\"type\":\"string\",\"description\":\"Creature id from get_nearby, '<userID>:<id>'.\"}" +
                "},\"required\":[\"id\"]}");
            sb.Append(',');
            AppendTool(sb, "release_target",
                "Drop the current BallisticLock target, whoever set it. Needs the BallisticLock mod. " +
                "Returns {ok}.",
                "{\"type\":\"object\",\"properties\":{}}");
            sb.Append(',');
            AppendTool(sb, "target_state",
                "The BallisticLock target: {ok, state:{locked, byApi, target:{id, prefab, name, x, y, z, " +
                "distance} | null, inRange, blocked, weakSpot}}. inRange and blocked refer to the shot in " +
                "hand and are null without a lock or without a usable weapon and ammo. Needs the " +
                "BallisticLock mod.",
                "{\"type\":\"object\",\"properties\":{}}");
            sb.Append(',');
            AppendTool(sb, "drop_item",
                "Drop an inventory item at a world point through the game's own drop, placed exactly " +
                "there by the PreciseDrop mod (no throw). Give x and z, or the id of a creature from " +
                "get_nearby: the item then lands on the player's side of it, inside its eat range, and " +
                "the result's target says eatsItem (the creature eats that item), hungry (Tameable; " +
                "null if not tameable) and willEat (both), so you know whether the food will be taken. " +
                "A point beyond PreciseDrop's MaxDistance from the player is refused and nothing is " +
                "dropped. Needs the PreciseDrop mod. Returns {ok, dropped, amount, position:{x,y,z}, " +
                "target?:{id, name, eatsItem, hungry, willEat}}.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"item\":{\"type\":\"string\",\"description\":\"Prefab id (Raspberry), name token ($item_raspberry) or shown name (Raspberries), case-insensitive.\"}," +
                "\"amount\":{\"type\":\"integer\",\"description\":\"How many to drop (default 1, at most the stack).\"}," +
                "\"x\":{\"type\":\"number\",\"description\":\"World X of the drop point.\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z of the drop point.\"}," +
                "\"target\":{\"type\":\"string\",\"description\":\"Creature id from get_nearby, '<userID>:<id>', to feed instead of x/z.\"}" +
                "},\"required\":[\"item\"]}");
            sb.Append(',');
            AppendTool(sb, "check_cover",
                "Why a fermenter, crafting station, bed, fire, smelter/kiln or beehive says it is exposed, " +
                "or how much a windmill's propeller is covered, " +
                "or has no roof, and where to close it, replayed live with the game's own cover rays " +
                "(17 rays: up, 8 horizontal, 8 up-diagonal; cover = blocked/17) and roof sphere cast. " +
                "Default target: the piece under the crosshair, else those within radius of the player. " +
                "Per check: ok, problems, cover, blocked, minCover/maxCover, underRoof, roofBy, rays " +
                "[{dir, hit, by, distance}], and when exposed closeAtLeast (rays still to block) and fix " +
                "[{side E|W|N|S|roof, closes, points:[{ray, at:{x,y,z}}]}]: the points where each open ray " +
                "crosses a wall plane wallDistance m from the check point, most useful side first; a solid " +
                "piece covering those points blocks those rays. roofAt is set when the roof is missing. " +
                "Thresholds: fermenter/station 0.7 + roof, bed 0.8 + roof, fire low in rain without roof " +
                "or in wind >= 0.8 under 0.7, smelter roof only, beehive under its maxCover; windmill has none " +
                "and adds power (1 - cover, its speed factor) and powerOutput (live, with the wind).",
                "{\"type\":\"object\",\"properties\":{" +
                "\"x\":{\"type\":\"number\",\"description\":\"World X to search around instead of the crosshair/player.\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z to search around.\"}," +
                "\"radius\":{\"type\":\"number\",\"description\":\"Search radius in meters (default 4, max 30).\"}," +
                "\"name\":{\"type\":\"string\",\"description\":\"Case-insensitive text in the prefab or shown name, e.g. 'fermenter'.\"}," +
                "\"wallDistance\":{\"type\":\"number\",\"description\":\"Distance in meters from the check point of the wall planes used for fix points (default 2).\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "get_terrain",
                "Read-only terrain of a rectangle, per vertex, live from the engine (the measurement level_area plans " +
                "with). Area as x1, z1, x2, z2 (each side at most 64 m) or x, z, size. Returns {ok, x0, z0, nx, nz, " +
                "step:1, height[], base[], lowerLeft[], raiseLeft[], levelDownLeft[], levelUpLeft[], limits:{lower, " +
                "raise, level}, min, max}: row-major arrays, index k*nx+i for the vertex at x0+i, z0+k, rounded to " +
                "0.01. height is the vertex's world y with edits; base the generated height before player edits " +
                "(equal to height on ground no terrain op ever touched); lowerLeft/raiseLeft the metres it can still " +
                "move before the engine's 8 m clamp from base; levelDownLeft/levelUpLeft how much more the hoe's " +
                "Level ground can lower or raise it, computed from the stored level and smooth deltas the way the " +
                "engine clamps them (smoothing already spent against the clamp is not counted). Every field is null " +
                "only where there is no ground. Use it before digging: a vertex with lowerLeft 0 will not go lower.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"x1\":{\"type\":\"number\",\"description\":\"Rectangle: one corner X.\"}," +
                "\"z1\":{\"type\":\"number\",\"description\":\"Rectangle: one corner Z.\"}," +
                "\"x2\":{\"type\":\"number\",\"description\":\"Rectangle: opposite corner X.\"}," +
                "\"z2\":{\"type\":\"number\",\"description\":\"Rectangle: opposite corner Z.\"}," +
                "\"x\":{\"type\":\"number\",\"description\":\"World X of the centre (with z and size).\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z of the centre.\"}," +
                "\"size\":{\"type\":\"number\",\"description\":\"Side in metres, default 4, at most 64.\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "get_tools",
                "Read the uses left on every carried tool by the game's own durability rules: per tool item, prefab, " +
                "equipped, durability/maxDurability, broken, and uses {attack, secondary, place}, each {perUse, left " +
                "= floor(durability/perUse), note} or null when the tool has no such use. Melee and area attacks " +
                "drain only when they hit something; terrain counts as a hit only for attacks that hit terrain, and " +
                "note says which. Projectiles drain per shot. Build tools cannot attack; they drain per piece placed " +
                "and per piece removed with the Remove button (middle click), not when removing with the remove piece " +
                "selected. lowest: {prefab, kind, left} with the fewest uses left.",
                "{\"type\":\"object\",\"properties\":{}}");
            sb.Append(',');
            AppendTool(sb, "get_threats",
                "Hostile creatures around the local player and recent damage, as JSON. A hostile is whatever the " +
                "game's own enemy test says for the player (tamed creatures never are; deer, boars and training " +
                "dummies are, so decide on underAttack, alerted and targetsPlayer, not on count). Per hostile, " +
                "nearest first: id, name, prefab, level, distance, position, health/maxHealth, alerted, targetsPlayer " +
                "(null for a creature this client does not own), boss. Also count, nearestDistance, lastDamage " +
                "{secondsAgo, amount, attackerId, attackerName} (null until the player is hit in this life), targeted " +
                "(the game's own flag that some creature targets the player, known on every client; it stays true up " +
                "to about 1 s after the last creature drops its target), underAttack (hit by a character in the last " +
                "10 s, or targeted), health, maxHealth.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"radius\":{\"type\":\"number\",\"description\":\"Search radius in meters around the player (default 40, max 100).\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "repair_status",
                "Which crafting station repairs each carried item that is below full durability, the level it needs, " +
                "whether one stands within use distance (and is usable: roof, cover, fire) and where the nearest " +
                "loaded one is (within 300 m). A station whose level is enough is preferred over a closer one that is " +
                "too low; levelOk says which case it is. Items no station can repair are listed with the reason. " +
                "Read-only; does not move or repair.",
                "{\"type\":\"object\",\"properties\":{}}");
            sb.Append(',');
            AppendTool(sb, "probe_way",
                "What the player's body meets walking straight from its feet to a world point (at most 64 m), without " +
                "moving: a sweep of the player's own capsule in 0.25 m steps that follows the ground, feet lifted by " +
                "the navmesh step height. Returns {ok, distance (m, XZ), clear (nothing in the way and ground all " +
                "along), blocker ({kind terrain|piece|creature|rock|tree|other, id, name, distance, top} or null: the " +
                "first thing the body hits, or a rise steeper than the game's slide angle (38°) that gains more than " +
                "a step; top is the top of the collider for a creature and null for every other kind, the probe does " +
                "not follow faces), ahead:[{distance, y}] (measured past the blocker: from its contact, every 0.5 m " +
                "for 6 m along the line, the feet height of a body-wide sphere dropped from well above onto the " +
                "ground layers, creatures left out; a wall reads as a spike, a ledge as a step, a slope as a ramp; " +
                "under a roof or an overhang the value is the roof; [] when the way is clear), drops:[{distance, " +
                "height}] (descents steeper than the slide angle or falls that lose more than a step; height null " +
                "when deeper than 100 m or when there is no ground below, the sweep then stops), water ({distance, " +
                "depth}: the first stretch of water over the ground, its deepest point) or null}.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"x\":{\"type\":\"number\",\"description\":\"World X of the point to probe toward.\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z of the point to probe toward.\"}" +
                "},\"required\":[\"x\",\"z\"]}");
            sb.Append(',');
            AppendTool(sb, "probe_ground",
                "Where the player's body can stand, at up to 200 world points, without moving. At each point the " +
                "player's capsule is rested on the highest surface no more than its height above the reference level: " +
                "the point's own y when given, else the player's feet, never below the terrain; pass an upper floor's " +
                "y to ask about that floor. Returns {ok, points:[{x, z, y (feet height resting there), slopeDeg " +
                "(angle of the ground contact normal), standable, reason (when not: no_ground (only where terrain is " +
                "not loaded) | water (deeper than the player's swim depth minus 0.4 m) | tar (tar above the feet) | " +
                "too_steep (over the game's slide angle, 38°) | blocked (no room for the body; creatures not " +
                "counted)), waterDepth}]}.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"points\":{\"type\":\"array\",\"maxItems\":200,\"items\":{\"type\":\"array\",\"items\":{\"type\":\"number\"},\"minItems\":2,\"maxItems\":3},\"description\":\"World points [x, z] or [x, z, y], at most 200. y is the level to look from (e.g. an upper floor); without it, the player's feet. Never below the terrain.\"}" +
                "},\"required\":[\"points\"]}");
            sb.Append(',');
            AppendTool(sb, "equip_item",
                "Equip a weapon, tool, shield, armour piece, utility item or ammo from the local player's " +
                "inventory, as right-clicking it in the inventory screen does (Humanoid.UseItem -> " +
                "Player.ToggleEquipped): whatever held the slot is unequipped, two-handed items free both " +
                "hands, and armour with an equip time is queued as the same timed action a player gets " +
                "(pending:true until it finishes). Refused while attacking, dodging or swimming, and for a " +
                "broken item. Returns {ok, item, name, slot, already, equipped, pending, equipDuration, " +
                "equippedItems:[{slot, prefab}]}.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"item\":{\"type\":\"string\",\"description\":\"Prefab id (AxeBronze), name token ($item_axe_bronze) or shown name (Bronze axe), case-insensitive.\"}" +
                "},\"required\":[\"item\"]}");
            sb.Append(',');
            AppendTool(sb, "unequip_item",
                "Unequip an equipped item of the local player through the same inventory-screen toggle as " +
                "equip_item (timed armour is queued). Returns the same shape as equip_item.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"item\":{\"type\":\"string\",\"description\":\"Prefab id, name token or shown name of the equipped item, case-insensitive.\"}" +
                "},\"required\":[\"item\"]}");
            sb.Append(',');
            AppendTool(sb, "interact",
                "Use an object as pressing the Use key on it does (Player.Interact -> Interactable.Interact): " +
                "open/close doors, sleep in or claim a bed, sit, pull levers and switches, take or hang " +
                "an item stand's item, choose a guardian power at its stone, toggle a ward (alt: add " +
                "permission), climb a ladder, attach or detach a cart, command a tame (follow/stay), use the " +
                "vegvisir, offer at altars, recover a tombstone, enter or leave a " +
                "dungeon, take the ship's helm. With 'item' it uses an inventory item on the object (the " +
                "hotbar 'use item on' path, Interactable.UseItem), e.g. a trophy on an item stand, a saddle " +
                "on a lox. The object must be within the player's interaction reach (about 5 m from the eye; " +
                "walk there with move_to first) and the player must not be attacking or dodging; wards, " +
                "ownership and costs are the object's own rules. Pick it by id (get_nearby) or by x, y, z " +
                "(nearest usable object within 1.5 m). An object with several usable parts (a smelter's " +
                "switches) needs 'part' (a child name or component type; the error lists them). Signs, " +
                "portal tags, chests, crafting stations, traders, runestones and renaming a tame open a window and are " +
                "refused with the tool that covers them. Returns {ok, id, prefab, part, action, item, " +
                "accepted (the object took the interaction), messages (center-screen messages the game " +
                "showed), hover (its hover text afterwards)}; errors (ok:false, error, detail): not_in_game, " +
                "not_found, not_loaded, no_interactable, ambiguous_part, use_other_tool, too_far, " +
                "busy_player, dead, teleporting, no_item, too_soon.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"id\":{\"type\":\"string\",\"description\":\"Object id from get_nearby.\"}," +
                "\"x\":{\"type\":\"number\",\"description\":\"World X of the object (with y and z, instead of id).\"}," +
                "\"y\":{\"type\":\"number\",\"description\":\"World Y of the object.\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z of the object.\"}," +
                "\"part\":{\"type\":\"string\",\"description\":\"Which usable part, when the object has several (child object name or component type, case-insensitive).\"}," +
                "\"alt\":{\"type\":\"boolean\",\"description\":\"The alternate use (Shift+E), e.g. ward permissions (default false).\"}," +
                "\"hold\":{\"type\":\"boolean\",\"description\":\"Send one held-Use tick instead of a press (default false).\"}," +
                "\"item\":{\"type\":\"string\",\"description\":\"Use this inventory item on the object instead of a plain Use (prefab id, name token or shown name).\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "set_portal_tag",
                "Write a portal's tag with no dialog, through TeleportWorld.SetText (what confirming the tag " +
                "dialog calls): the portal relinks to the other portal with the same tag, synced like a hand " +
                "edit. Same rules as the dialog: the portal within interaction reach (about 5 m), outside any " +
                "ward the player has no access to, at most 10 characters. Pick it by id (get_nearby, kind " +
                "pieces, station.type portal) or by x, y, z. Returns {ok, id, pos, old, new}; errors: " +
                "not_in_game, not_found, not_loaded, too_far, too_long, no_access.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"id\":{\"type\":\"string\",\"description\":\"Portal id from get_nearby.\"}," +
                "\"x\":{\"type\":\"number\",\"description\":\"World X of the portal (with y and z, instead of id).\"}," +
                "\"y\":{\"type\":\"number\",\"description\":\"World Y of the portal.\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z of the portal.\"}," +
                "\"tag\":{\"type\":\"string\",\"description\":\"New tag (at most 10 characters; empty clears it).\"}" +
                "},\"required\":[\"tag\"]}");
            sb.Append(',');
            AppendTool(sb, "harvest",
                "Harvest ready pickables (grown crops, berries, mushrooms, flax, barley, stones and branches " +
                "on the ground...) in an area or by id: walks within reach of each, nearest next, and " +
                "presses Use on it (Pickable.Interact, the call the Use key makes), so the drop, the " +
                "auto-pickup into the inventory and the skill gain are the game's own. Already picked ones " +
                "are skipped. Blocks until done and returns {ok, stopped (completed | human_input | stuck | " +
                "timeout | cancelled | dead | error), requested, picked, skipped, notAttempted, elapsedMs, " +
                "results:[{id, prefab, x, z, result (picked | already_picked | not_picked | unreachable | " +
                "gone | not_found | not_pickable | not_attempted)}]}. Any real player input stops it. " +
                "Shares the action slot with move_to/swing/plant: a concurrent call returns " +
                "{\"ok\":false,\"error\":\"busy\"}. " +
                "Each results row has state (done, infeasible, blocked with cause, pending); the result has states counts and stopKind.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"x\":{\"type\":\"number\",\"description\":\"World X of the area centre (default: the player).\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z of the area centre (default: the player).\"}," +
                "\"radius\":{\"type\":\"number\",\"description\":\"Area radius in meters over XZ (default 10, max 30).\"}," +
                "\"name\":{\"type\":\"string\",\"description\":\"Only pickables whose prefab name contains this text (case-insensitive), e.g. 'Carrot' or 'RaspberryBush'.\"}," +
                "\"ids\":{\"type\":\"array\",\"items\":{\"type\":\"string\"},\"description\":\"Pickable ids from get_nearby to harvest instead of an area.\"}," +
                "\"max\":{\"type\":\"integer\",\"description\":\"Cap on pickables visited (default 50, max 200).\"}," +
                "\"timeoutMs\":{\"type\":\"integer\",\"description\":\"Give up after this many milliseconds (default 5 s per pickable + 15 s, max 600000).\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "feed_station",
                "Feed a processing station from the local player's inventory, one Use press at a time " +
                "through the station's own inputs: smelters, kilns, blast furnaces, windmills, spinning " +
                "wheels and eitr refineries (ore input, or fuel:true for the fuel input), fermenters (one " +
                "base), cooking stations and ovens (raw food, or fuel:true), and fires, torches and braziers " +
                "(their fuel item). Without 'item' the station takes the first item it can process, as a " +
                "plain Use does. Each press waits until the station's synced state shows it before the next, " +
                "so a full queue, fuel tank or slot set stops it exactly where the game would. The station " +
                "must be within interaction reach (about 5 m). Returns {ok, id, prefab, action (ore | fuel | " +
                "item | food), requested, done, stopped (completed | full | out_of_items | refused | " +
                "item_ready = a cooked item must be collected first | no_change | out_of_reach | timeout | " +
                "cancelled), used:[{prefab, amount}], messages, station (as get_nearby), elapsedMs}; errors " +
                "(ok:false, error, detail): not_found, not_loaded, unsupported, bad_item, too_far, dead. " +
                "Shares the action slot with move_to/swing/plant. " +
                "The result has stopKind: completed, owner, resource, budget, blocked or error.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"id\":{\"type\":\"string\",\"description\":\"Station id from get_nearby.\"}," +
                "\"x\":{\"type\":\"number\",\"description\":\"World X of the station (with y and z, instead of id).\"}," +
                "\"y\":{\"type\":\"number\",\"description\":\"World Y of the station.\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z of the station.\"}," +
                "\"item\":{\"type\":\"string\",\"description\":\"Item to put in (prefab id, name token or shown name), e.g. CopperOre, RawMeat. Default: what the station picks.\"}," +
                "\"fuel\":{\"type\":\"boolean\",\"description\":\"Use the fuel input (smelter coal or wood, oven wood). Fires always take fuel. Default false.\"}," +
                "\"amount\":{\"type\":\"integer\",\"description\":\"Presses to make, one item each (default 1, max 50).\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "collect_station",
                "Collect what a station has ready, with the Use press a player makes: empty a smelter or " +
                "kiln's output, tap a ready fermenter, take every done or burnt item off a cooking station, " +
                "extract honey from a beehive or sap from a sap collector. The products drop at the station's " +
                "output as for a human (the player's auto-pickup takes them when close). The station must be " +
                "within interaction reach (about 5 m). Returns the same shape as feed_station, with action " +
                "empty | tap | take | extract and stopped completed | nothing_ready | no_change | .... " +
                "The result has stopKind: completed, owner, resource, budget, blocked or error.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"id\":{\"type\":\"string\",\"description\":\"Station id from get_nearby.\"}," +
                "\"x\":{\"type\":\"number\",\"description\":\"World X of the station (with y and z, instead of id).\"}," +
                "\"y\":{\"type\":\"number\",\"description\":\"World Y of the station.\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z of the station.\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "remove_piece",
                "Deconstruct a built piece as the hammer's remove click does: equips a carried hammer if " +
                "needed, then applies Player.RemovePiece's rules to the named piece (removable piece, not in " +
                "a no-build zone, ward access, the piece's build station in range, Piece.CanBeRemoved: chests " +
                "must be empty) and calls WearNTear.Remove, which drops the piece's resources as for a human; " +
                "stamina, tool durability, the remove delay and build-skill bookkeeping are paid like the " +
                "click. The piece must be within build reach (m_maxPlaceDistance, about 5 m, from the eye). " +
                "Pick it by id (get_nearby kind pieces) or x, y, z (nearest piece within 1.5 m). Returns " +
                "{ok, id, prefab, result:\"removed\", pos, tool, toolDurability, stamina, messages, " +
                "elapsedMs}; errors (ok:false, error, detail, messages?): not_found, not_loaded, no_tool, " +
                "too_far, no_stamina, wrong_tool, cannot_be_removed, no_build_zone, private_zone, missing_station, " +
                "cannot_remove_now, unsupported (also an id that is not a built piece: a grown vine, a pickable), " +
                "gone, timeout. With pickup:true it also picks up the resources " +
                "the removal dropped, pressing Use on each as it lands within interact reach (never moving the " +
                "player), for up to 1.5 s, and adds picked [{item, stack, by: use | auto (the game's 2 m auto " +
                "pickup)}] and left [{id, item, stack, pos, distance, reason: too_far | not_owner | not_picked " +
                "(inventory full)}]; pick a left one with interact by id after walking closer. Drops that were " +
                "already on the ground are not touched. Shares the action slot with move_to/swing/plant.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"id\":{\"type\":\"string\",\"description\":\"Piece id from get_nearby.\"}," +
                "\"x\":{\"type\":\"number\",\"description\":\"World X of the piece (with y and z, instead of id).\"}," +
                "\"y\":{\"type\":\"number\",\"description\":\"World Y of the piece.\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z of the piece.\"}," +
                "\"pickup\":{\"type\":\"boolean\",\"description\":\"Also pick up the resources the removal drops " +
                "within reach (default false).\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "repair_piece",
                "Repair a damaged built piece with the hammer's repair click, through the game's own " +
                "Player.Repair on the named piece: equips a carried hammer if needed; build station in range, " +
                "ward access, stamina, eitr and tool durability are the game's. A piece at full health is " +
                "not repaired. Same targeting and reach as remove_piece. Returns {ok, id, prefab, result " +
                "(repaired | not_repaired), healthBefore, healthAfter (0..1), tool, toolDurability, stamina, " +
                "messages, elapsedMs}; errors as remove_piece.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"id\":{\"type\":\"string\",\"description\":\"Piece id from get_nearby.\"}," +
                "\"x\":{\"type\":\"number\",\"description\":\"World X of the piece (with y and z, instead of id).\"}," +
                "\"y\":{\"type\":\"number\",\"description\":\"World Y of the piece.\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z of the piece.\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "craft",
                "Craft or upgrade an item at a crafting station (workbench, forge, cauldron, stonecutter, " +
                "artisan table, black forge, galdr table...) or, without a station, from the inventory, " +
                "through the crafting window's own code with no window: the station is opened as using it " +
                "does (use distance, roof, cover, fire), the recipe must be one the window lists for this " +
                "character there, each craft waits the window's progress time (2 s, shorter with the " +
                "station's skill) and then runs InventoryGui.DoCrafting, so requirements, station level, " +
                "quality, bonus yield, skill gain and resource use are the game's. upgrade:true raises the " +
                "lowest-quality copy of the item in the inventory by one (it is unequipped, as in the " +
                "window). Runs while the player has the crafting window of the target station open (opened " +
                "with Use; with no id/x,y,z it then crafts at that window's station; the window's list " +
                "refreshes as after a craft from it); refused while any other inventory window is open. " +
                "pull:true first moves what the inventory lacks for count crafts (or for as many as the " +
                "stock allows) from the containers craft_options counts (within 60 m, the player may open), " +
                "exact amounts, nearest first, as load_station pulls; a full inventory ends the pulls and the " +
                "crafts go on with what is there. Any real player input stops it. " +
                "Returns {ok, item, station, upgrade, requested, crafted, produced (units, bonus included) " +
                "| result (upgraded | failed | broke, upgrader stations), stopped (completed | requirements " +
                "| not_crafted | station_unusable | gui_open | human_input | timeout | cancelled | dead), " +
                "messages, pulled:[{container, item, amount}], elapsedMs}; errors (ok:false, error, detail, " +
                "pulled with pull:true): not_found, not_loaded, " +
                "station_unusable, unknown_recipe (lists what is craftable there), no_item, max_quality, " +
                "missing_requirements, inventory_full, gui_open; recipe (a craft_options row's recipe name) picks " +
                "that exact recipe, and an unknown one, or one that does not make item, is unknown_recipe. " +
                "multi:true is the window's Shift craft: InventoryGui.m_multiCrafting set for that one DoCrafting, " +
                "so one craft gives 5x the recipe's amount (m_multiCraftAmount) after one 6 s progress " +
                "(m_multiCraftDuration, shorter with the skill), consuming requirements and raising the skill x5; " +
                "count is ignored (requested 1), pull:true pulls for the x5 or nothing, short of x5 is " +
                "missing_requirements, and multi with upgrade is refused (the window multi-crafts new items only). " +
                "Shares the action slot with move_to/swing/plant. " +
                "The result has stopKind: completed, owner, resource, budget, blocked or error.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"item\":{\"type\":\"string\",\"description\":\"Recipe output: prefab id (ArrowFlint), name token ($item_arrow_flint) or shown name, case-insensitive. Required unless recipe is given.\"}," +
                "\"recipe\":{\"type\":\"string\",\"description\":\"Recipe asset name from craft_options (Recipe_Bronze5), case-insensitive: crafts that exact recipe where several share an output; with item too, it must make that item.\"}," +
                "\"id\":{\"type\":\"string\",\"description\":\"Crafting station id from get_nearby. Omit id and x/y/z for recipes that need no station.\"}," +
                "\"x\":{\"type\":\"number\",\"description\":\"World X of the station (with y and z, instead of id).\"}," +
                "\"y\":{\"type\":\"number\",\"description\":\"World Y of the station.\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z of the station.\"}," +
                "\"count\":{\"type\":\"integer\",\"description\":\"Crafts to make one after another (default 1, max 20); each gives the recipe's amount. Ignored with multi.\"}," +
                "\"upgrade\":{\"type\":\"boolean\",\"description\":\"Upgrade an inventory copy of the item instead of crafting a new one (default false).\"}," +
                "\"variant\":{\"type\":\"integer\",\"description\":\"Style variant for items that have several (shields, capes), 0-based (default 0).\"}," +
                "\"pull\":{\"type\":\"boolean\",\"description\":\"First pull the missing requirements from the containers within 60 m (default false).\"}," +
                "\"multi\":{\"type\":\"boolean\",\"description\":\"The window's Shift craft (default false): one craft of 5x the recipe (m_multiCraftAmount) in one 6 s progress, requirements and skill gain x5; count is ignored, pull pulls for x5, not with upgrade.\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "craft_options",
                "The new crafts the crafting window the player opened with Use offers, with how many of each " +
                "can be made: the window's craft tab for this character at that station and its current level " +
                "(known recipes only; no upgrade-only recipes, none above the station level, none at a station " +
                "without a craft tab), in the window's list order, only rows with craftable >= 1. " +
                "craftable = the most crafts the requirements the window checks there pay for, counting the " +
                "inventory plus every loaded container within 60 m the player may open (the set count_items " +
                "counts and craft pull:true pulls from); 999 when nothing is paid (no-cost world or cheat). " +
                "A read on the main thread, not a job: it never returns busy. Returns {ok, station:{prefab, " +
                "name, level} | null, recipes:[{item (output prefab), recipe (recipe asset name, unique per row: craft's recipe), " +
                "name (in-game), amount (units per craft), " +
                "craftable, multi (whether one multi:true craft, every requirement x5, is paid for from the same stock)}]}; station null and recipes [] when no station's crafting window is open (the " +
                "plain inventory counts as none); {ok:false, error:\"not_in_game\"} outside a world.",
                "{\"type\":\"object\",\"properties\":{}}");
            sb.Append(',');
            AppendTool(sb, "repair_items",
                "Repair every worn item in the local player's inventory that a crafting station can repair, " +
                "clicking the crafting window's Repair button once per item through its own RepairOneItem " +
                "(the item's recipe station and level decide, as in game). The station must be usable from " +
                "where the player stands (use distance, roof, fire). Returns {ok, station, repaired:[{prefab, " +
                "from, to}], stillWorn:[prefab], messages}; errors: not_found, not_loaded, unsupported, " +
                "station_unusable, gui_open. " +
                "The result has stopKind: completed, owner, resource, budget, blocked or error.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"id\":{\"type\":\"string\",\"description\":\"Crafting station id from get_nearby.\"}," +
                "\"x\":{\"type\":\"number\",\"description\":\"World X of the station (with y and z, instead of id).\"}," +
                "\"y\":{\"type\":\"number\",\"description\":\"World Y of the station.\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z of the station.\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "build",
                "Place any piece a carried build tool offers (hammer: walls, floors, roofs, doors, chests, " +
                "stations, torches...; hoe: level_ground, raise, paved_road...; cultivator: cultivate, " +
                "replant...) through the game's own build path, the one plant uses: equips the tool, " +
                "selects the piece (only pieces this character has unlocked), sets the build rotation in " +
                "the game's 22.5-degree steps, walks within reach of each point, aims the placement ray " +
                "straight down (or horizontally, with face) onto it and presses place once the ghost is valid, so snapping, structural " +
                "support, ward and no-build rules, material cost, stamina, tool durability and skill are " +
                "the game's. Each point is where the downward ray from 1.5 m above (x, y, z) hits: give y " +
                "to build on top of a floor or wall, omit it for the ground. For pieces hung on a side " +
                "(sign, piece_walltorch, itemstandh) give face: the ray then travels horizontally in that " +
                "compass direction, from 1.5 m before (x, y, z) to 1.5 m past it, and the piece is placed " +
                "against the first surface it hits, on the side the ray comes from; y is required. The " +
                "piece's yaw is still rotation, not turned by face: a sign reads outward with rotation = " +
                "face + 180. The ghost may snap to nearby " +
                "snap points; a ghost further than snapTolerance from the point is skipped. dryRun equips and " +
                "aims but does not place or move the player, reporting each point's verdict, the ghost position and " +
                "canAfford; a point out of placement reach from where the player stands is out_of_reach. " +
                "Blocks until done and returns {ok, dryRun, piece, stopped " +
                "(completed | out_of_materials | no_stamina | tool_broken | human_input | input_blocked | " +
                "stuck | timeout | cancelled | dead | error: ...; without stamina the job waits for it to regenerate, " +
                "no_stamina only after 15 s with no rise), staminaWaitMs, requested, placed | okPoints, skipped, " +
                "notAttempted, tool, toolDurability, results:[{x, y, z, rotation, result (placed | ok | " +
                "not_placed | snapped_away | no_space | blocked_by_player | private_zone | no_build_zone | " +
                "missing_station | out_of_reach | unreachable | invalid_placement:<status> | no_ghost | " +
                "no_ground | bad_anchor_snap | no_target_piece | bad_target_snap | target_snap_missed), face?, yaw?, anchorSnap?, " +
                "targetSnap?: {index, piecePosition, piece, snapName, snap, offset?, point?}, anchor?, detail?, ghost?, ghostYaw?}]}. An unknown piece name lists close names. Any real " +
                "player input stops it. Shares the action slot with move_to/swing/plant. " +
                "Each results row has state (done, infeasible, blocked with cause, pending); the result has states counts and stopKind.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"piece\":{\"type\":\"string\",\"description\":\"Piece prefab, e.g. wood_floor, wood_wall, piece_chest_wood, piece_workbench, piece_groundtorch_wood, cultivate_v2, mud_road_v2.\"}," +
                "\"x\":{\"type\":\"number\",\"description\":\"World X of a single placement.\"}," +
                "\"y\":{\"type\":\"number\",\"description\":\"World Y of the surface to build on (default: ground height).\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z of a single placement.\"}," +
                "\"rotation\":{\"type\":\"number\",\"description\":\"Piece yaw in compass degrees, rounded to 22.5-degree steps (default 0).\"}," +
                "\"face\":{\"type\":\"number\",\"description\":\"Aim horizontally instead of down: compass degrees the ray travels (0 north/+z, 90 east/+x), toward the side of the piece to hang on; needs y. Default for points that omit it (default: straight down).\"}," +
                "\"yaw\":{\"type\":\"number\",\"description\":\"Free piece yaw in compass degrees, any angle; overrides rotation. Default for points that omit it.\"}," +
                "\"anchorSnap\":{\"type\":\"integer\",\"description\":\"Index of the new piece's snap point pinned to the aim point (the game's manual snap point, TabLeft/TabRight); the snapTolerance check then measures that snap point. Default for points that omit it (default: the game's automatic choice).\"}," +
                "\"targetSnap\":{\"type\":\"object\",\"description\":\"Attach to an existing piece: id is its piece id (as inspect_pieces returns, e.g. '1592666420:24301'; use it when two pieces share a pivot), else x/y/z is its position (the piece nearest it within 0.3 m); index is its snap point. The result reports the resolved piece id. The aim point becomes that snap point (when no ray hits within 0.5 m of it, because other pieces enclose it, the snap point itself is the placement hit) and the new piece's anchorSnap point lands on it (within 0.02 m, else target_snap_missed); needs anchorSnap; replaces x/y/z. offset {x,y,z} (world metres, each within 1 m, default 0) shifts the placement point to the snap point + offset: the rays aim there, the enclosed fallback returns it, and the anchor must land on it (the result adds offset and point). Use with noSnap so nothing else pulls it away.\",\"properties\":{\"id\":{\"type\":\"string\"},\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"},\"index\":{\"type\":\"integer\"},\"offset\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}}}},\"required\":[\"index\"]}," +
                "\"points\":{\"type\":\"array\",\"description\":\"Several placements instead of x/y/z/rotation/face/yaw/anchorSnap/targetSnap (at most 50).\",\"items\":{\"type\":\"object\",\"properties\":{" +
                "\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"},\"rotation\":{\"type\":\"number\"},\"face\":{\"type\":\"number\"}," +
                "\"yaw\":{\"type\":\"number\"},\"anchorSnap\":{\"type\":\"integer\"},\"targetSnap\":{\"type\":\"object\",\"properties\":{\"id\":{\"type\":\"string\"},\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"},\"index\":{\"type\":\"integer\"},\"offset\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}}}},\"required\":[\"index\"]}}," +
                "\"anyOf\":[{\"required\":[\"x\",\"z\"]},{\"required\":[\"targetSnap\"]}]}}," +
                "\"snapTolerance\":{\"type\":\"number\",\"description\":\"Max XZ meters between the point and where the ghost lands after snapping, and max meters (3D, up and down included) the game's snapping may move the ghost (default 0.5, the game's snap radius; max 3).\"}," +
                "\"noSnap\":{\"type\":\"boolean\",\"description\":\"Place without snapping, as holding the game's AltPlace key does: no snap point pulls the ghost from where the game sets it on the ray hit, its lowest collider point resting there (default false).\"}," +
                "\"dryRun\":{\"type\":\"boolean\",\"description\":\"Aim and report without placing or moving; points out of reach report out_of_reach (default false).\"}," +
                "\"timeoutMs\":{\"type\":\"integer\",\"description\":\"Give up after this many milliseconds (default 8 s per point + 15 s, max 600000).\"}" +
                "},\"required\":[\"piece\"]}");
            sb.Append(',');
            AppendTool(sb, "inspect_pieces",
                "Read placed pieces live (no save needed), nearest first: {ok, center, radius, count, truncated, " +
                "pieces:[{id, prefab, distance, position (exact, 0.1 mm), yaw (compass degrees), rotation " +
                "{x, y, z, w} quaternion, material, support, maxSupport, minSupport, supportColor {tier (blue = " +
                "full support, green, yellow, orange, red), value (the game's support color value, -1 at full " +
                "support, else 0..1), rgb (the hammer highlight color)}, supports, noSupportWear, supportedBy, health, " +
                "maxHealth, snapPoints:[{index, name, position}]}]}. Snap point indexes are the ones build's " +
                "anchorSnap and targetSnap take. Support is the value the game keeps for the piece " +
                "(WearNTear.GetSupport); a piece below minSupport breaks unless noSupportWear is false. " +
                "supportedBy lists the ids of the neighbours the piece takes its support from, derived from a fresh " +
                "pass of the game's rule against their current support (the game keeps only the number): every " +
                "neighbour whose share reaches the piece's support within 0.01, or the two of a bridge; [\"ground\"] " +
                "when it touches terrain or a solid non-piece collider (rock, tree); [] when nothing holds it; null " +
                "when the game runs no support pass for it (noSupportWear false or outside the active area).",
                "{\"type\":\"object\",\"properties\":{" +
                "\"x\":{\"type\":\"number\",\"description\":\"World X of the search center (default: the player).\"}," +
                "\"y\":{\"type\":\"number\",\"description\":\"World Y of the search center (default: the player's).\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z of the search center (default: the player).\"}," +
                "\"radius\":{\"type\":\"number\",\"description\":\"Sphere radius in meters (default 20, max 50).\"}," +
                "\"name\":{\"type\":\"string\",\"description\":\"Only pieces whose prefab name contains this text (case-insensitive). Applied before the limit.\"}," +
                "\"limit\":{\"type\":\"integer\",\"description\":\"At most this many pieces (default 50, max 200).\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "predict_support",
                "Predict the structural support a piece would get if placed at x, y, z with yaw, by the game's " +
                "own rule (one pass of WearNTear.UpdateSupport over the piece's colliders at that pose), " +
                "without placing or spawning anything. Returns {ok, piece, position, yaw, material, support, " +
                "maxSupport, minSupport, wouldStand (support >= minSupport, or the piece never breaks for lack " +
                "of support), noSupportWear, source (terrain | static: touches ground or a rock/tree, full " +
                "support | neighbours | bridge: two supports at least 100 degrees apart | none), supportColor " +
                "{tier, value}, static?, bridge?: [id, id], outsideActiveArea?, neighbours:[{id, prefab, " +
                "position, support, distance, gives, below, supportPoint?}]}. The pose is taken as given: " +
                "build's snapping may land the piece elsewhere, so predict at the ghost position a build " +
                "dryRun reports.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"piece\":{\"type\":\"string\",\"description\":\"Piece prefab, e.g. wood_floor, wood_beam, stone_wall_2x1.\"}," +
                "\"x\":{\"type\":\"number\",\"description\":\"World X of the piece's origin.\"}," +
                "\"y\":{\"type\":\"number\",\"description\":\"World Y of the piece's origin.\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z of the piece's origin.\"}," +
                "\"yaw\":{\"type\":\"number\",\"description\":\"Piece yaw in compass degrees, any angle (default 0).\"}," +
                "\"exclude\":{\"type\":\"string\",\"description\":\"Id of a placed piece to ignore (from inspect_pieces), as the game ignores a piece's own colliders: predict an existing piece where it stands and compare with its support.\"}" +
                "},\"required\":[\"piece\",\"x\",\"y\",\"z\"]}");
            sb.Append(',');
            AppendTool(sb, "predict_removal",
                "Predict which placed pieces would fall if the pieces ids were removed, without removing anything: " +
                "the support of the placed pieces within 40 m of them is recomputed with predict_support's rule (one " +
                "pass of WearNTear.UpdateSupport per piece per round) until no value changes; a piece that ends a " +
                "round under its minSupport falls and is gone for the next rounds. Returns {ok, removed:[id], " +
                "wouldFall:[{id, prefab, position, support (when it fell), minSupport, round}], count, truncated, pinned}. " +
                "round counts the game's update sweeps (about one second each) and is an upper bound: the game " +
                "updates pieces in instance order, so a chain can come down within one sweep (rarely a fall comes one " +
                "sweep later, when a piece reads a neighbour destroyed in the same frame, which the game still counts " +
                "at full support for that frame). Pieces with noSupportWear false, pieces the game will not let be " +
                "removed (Piece.CanBeRemoved: chests holding items) and every piece under the NoBuildingFall world " +
                "key never fall. The simulated pieces are the 2000 nearest within 40 m; neighbours outside them keep " +
                "their live support. pinned: how many simulated pieces are held at their live support, because the game " +
                "runs no support pass for them or their own pass over live neighbours differs from their live support by " +
                "more than 0.01 (the rule does not model what holds them); neighbours outside the simulated pieces are not " +
                "counted. The same run with nothing removed (same pins) is the reference: a piece is reached when it " +
                "falls with the removal and not in the reference, or ends more than 0.01 from its reference value; " +
                "wouldFall lists only reached pieces. truncated: 1000 rounds without settling, or a reached piece within 8 m of the edge of the " +
                "simulated pieces (40 m, or the farthest of the 2000 nearest) lost more than 0.01 support. Only pieces " +
                "are removed: ground dug from under a piece is not simulated.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"ids\":{\"type\":\"array\",\"items\":{\"type\":\"string\"},\"description\":\"Ids of placed pieces to take out (from inspect_pieces), at most 50.\"}" +
                "},\"required\":[\"ids\"]}");
            sb.Append(',');
            AppendTool(sb, "build_plan",
                "Build a whole plan (docs/plan-schema.md: {name, origin?, pieces:[{id?, piece, x, y?, z, yaw | rotation, noSnap?, " +
                "anchorSnap?, targetSnap? | targetSnapRef?: {id, index}, face?}]}) unattended, through the build job, so every " +
                "placement is the game's (cost, stamina, reach, ward, no-build, station). Give 'name' for BepInEx/config/ValheimMCP/plans/<name>.json " +
                "or an inline 'plan' (saved there first). Each step marks pieces already standing at their pose (same prefab, within " +
                "0.05 m and 1 degree) done, predicts the support of the rest at their pose and builds the ones that would stand " +
                "(touching terrain first, then lower y, then nearer the player) in chunks of one prefab, at most 50; before each chunk it " +
                "takes the chunk's missing materials from nearby containers (walking to them) when fetchMaterials. Progress goes to " +
                "plans/<name>.state.json after every chunk; call again to continue after any stop. Blocks until it stops and returns " +
                "{ok, plan, dryRun, stopped (completed | stuck_support | failed_pieces | out_of_materials | missing_station | max_pieces | " +
                "timeout | cancelled | human_input | no_stamina | tool_broken | input_blocked | stuck | dead | not_in_game | main_thread_timeout | busy | error), " +
                "detail?, total, done, remaining, placedThisCall, foundThisCall, failedThisCall, chunks:[{piece, count, placed, stopped}], " +
                "fetched:[{item, name, amount, container}], missing?:[{item, name, need, have, short}], stuck?:[{id, piece, reason " +
                "(no_support | waiting_for | no_target_piece | bad_target_snap | no_ground | failed | error), detail?, support?, " +
                "minSupport?, position?}], failures:[{id, piece, reason, attempts, detail?}], stateFile, elapsedMs}. A piece is tried " +
                "at most once per call. dryRun moves and places nothing: it reports done pieces, the next chunk, the pieces that stand " +
                "now, the stuck ones and the remaining cost against the inventory and nearby containers. cancel_actions stops it. " +
                "Shares the action slot with build/move_to. " +
                "Each failures and stuck row has state (and cause when blocked); the result has states over the plan's pieces and stopKind.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"name\":{\"type\":\"string\",\"description\":\"Plan name: BepInEx/config/ValheimMCP/plans/<name>.json (letters, digits, _ - .).\"}," +
                "\"plan\":{\"type\":\"object\",\"description\":\"Inline plan (docs/plan-schema.md), written to plans/<plan.name>.json before running; replaces a file of the same name.\"}," +
                "\"dryRun\":{\"type\":\"boolean\",\"description\":\"Report what would be built next and the cost, without moving or placing (default false).\"}," +
                "\"maxPieces\":{\"type\":\"integer\",\"description\":\"Attempt at most this many pieces in this call (default: no limit).\"}," +
                "\"fetchMaterials\":{\"type\":\"boolean\",\"description\":\"Take a chunk's missing materials from nearby containers before building it (default true).\"}," +
                "\"fetchRadius\":{\"type\":\"number\",\"description\":\"Containers within this many meters of the player are used (default 30, max 60).\"}," +
                "\"snapTolerance\":{\"type\":\"number\",\"description\":\"build's snapTolerance for every piece: XZ meters a snapped ghost may land from its point, and meters (3D) the game's snapping may move it (default 0.05, the done-detection distance; max 3).\"}," +
                "\"timeoutMs\":{\"type\":\"integer\",\"description\":\"Stop with timeout after this many milliseconds; call again to continue (default and max 600000).\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "plan_status",
                "Progress of a plan: while build_plan runs, live {ok, plan, running:true, step (planning | materials | fetching | " +
                "building), chunk?: {piece, count}, total, done, remaining, placedThisCall, foundThisCall, failedThisCall, failures, " +
                "elapsedMs}; otherwise from its state file {ok, plan, running:false, total, done, remaining, stopped, updated, failures, " +
                "stateFile}. Without name: the running plan, else every plan in BepInEx/config/ValheimMCP/plans with its counts. " +
                "Each failures row has state (and cause when blocked). verify adds missing and unchecked.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"name\":{\"type\":\"string\",\"description\":\"Plan name (default: the running plan, else all plans).\"}," +
                "\"verify\":{\"type\":\"boolean\",\"description\":\"With a single plan (named or running): add missing:[{id, piece, pos}], the done records with no piece of that prefab within 0.05 m and 1 degree of the recorded pose now (collapsed or removed since), and unchecked: how many done records could not be checked (pose outside the loaded area, objects there still being created, or a prefab the game does not know), so an empty missing far from the site does not mean all standing. On a server, a piece whose data has not arrived yet can still read as missing for a moment. Done hoe ops leave no piece and are in neither (default false).\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "preview_plan",
                "Show a plan (docs/plan-schema.md; same 'name' / inline 'plan' as build_plan, an inline plan is saved to " +
                "plans/<plan.name>.json) in the world as ghosts at each piece's pose, visible only to this player: local objects " +
                "made the way the game makes its placement ghost, with no network object, no colliders, no effects and nothing " +
                "saved; nothing is placed and no material is spent. Replaces the previous preview (plan or plant preview); clear_preview, or leaving the " +
                "world, removes them. A targetSnapRef to a piece that is not built yet resolves from that piece's planned pose. " +
                "Each ghost is tinted by its predicted support at its pose against the world as it stands now (predict_support): " +
                "ready when it would stand, unsupported when it would not (usually it rests on plan pieces not built yet). At most " +
                "2000 ghosts. Returns {ok, plan, total, shown, ready, unsupported, unknownSupport, spawnFailed?, skipped:{done, " +
                "standing}, capped, notShown?, unresolvedCount, unresolved:[{id, piece, reason (no_target_piece | bad_target_snap | " +
                "no_ground | target_unresolved | ref_cycle), detail?}]}.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"name\":{\"type\":\"string\",\"description\":\"Plan name: BepInEx/config/ValheimMCP/plans/<name>.json.\"}," +
                "\"plan\":{\"type\":\"object\",\"description\":\"Inline plan (docs/plan-schema.md), written to plans/<plan.name>.json first; replaces a file of the same name.\"}," +
                "\"onlyRemaining\":{\"type\":\"boolean\",\"description\":\"Skip pieces the state file marks done and pieces already standing at their pose (same prefab within 0.05 m and 1 degree), as build_plan would (default true).\"}," +
                "\"color\":{\"description\":\"Tint: one colour for every ghost, or {ready?, unsupported?}. A colour is #RRGGBB or a Unity colour name; none keeps the plain ghost look. Default ready #66CCFF, unsupported #FFA633.\"," +
                "\"oneOf\":[{\"type\":\"string\"},{\"type\":\"object\",\"properties\":{\"ready\":{\"type\":\"string\"},\"unsupported\":{\"type\":\"string\"}}}]}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "clear_preview",
                "Remove the ghosts preview_plan or plant preview shows. With 'kind', only when the shown preview is of that " +
                "kind. Returns {ok, cleared, plan? (the shown plan), kind: plan | sow | null (what was shown)}.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"kind\":{\"type\":\"string\",\"enum\":[\"sow\",\"plan\"],\"description\":\"Clear only a preview of this kind: sow (plant preview) or plan (preview_plan). Default: whatever is shown.\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "level_area",
                "Bring the terrain of a rectangle to height y with the hoe and, where the hoe cannot cut, a carried pickaxe; the hoe " +
                "goes through the build job and the pickaxe through the swing job, so stamina, durability, stone cost, the workbench " +
                "rule, ward and no-build zones are the game's. Level ground (mud_road_v2) pulls every terrain vertex within 3 m the " +
                "fraction 1 - d/3 toward the placement ghost's height, at most 1 m in total per vertex; with AltPlace (build noSnap) " +
                "the ghost's height is the aimed terrain point's. Each op aims Level ground at a point whose terrain height is y (a " +
                "vertex within a few mm of y, or the y crossing between a vertex below and one above, within 4 m of the area), then " +
                "re-measures and repeats until every vertex of the cells covering the area is within tolerance. Ground more than " +
                "0.9 m below y (or that Level ground no longer moves) is raised with Raise ground (raise_v2: +1 m, 2 stone, workbench " +
                "in range) only at ground at least 1 m below y, so nothing it lifts ends above y, and never where it lifts ground " +
                "that started above y. Ground above y that " +
                "the hoe's remaining 1 m cannot reach (level and lowerOnly), or with no ground at or below y in reach, is dug with " +
                "the pickaxe (digg_v3: every vertex within 1.5 m of the swing's terrain hit goes to min(h, hit.y - 0.5 (1 - d/1.5)^0.5)): " +
                "the tool picks a stand and yaw whose predicted swing (Attack.DoMeleeAttack's sweep, run with the same physics " +
                "queries) digs those vertices, walks there, faces the yaw, swings, re-measures, and never swings where the hit is " +
                "below y, so dug ground ends at most 0.5 m below y; the hoe trims it. Ground that started below y is never cut and " +
                "ground that started above is never raised; a pass that does not reduce the open vertices' total |height - y| stops as " +
                "no_progress. A dig lowers the 8 vertices around the vertex nearest its hit; protected ground (protect [x, z, minY], and " +
                "ground outside the area that started above y at its own height) is never taken below its minimum: a swing is aimed only " +
                "when a dig at every centre within 0.05 m of its predicted hit, and at the hits of a 2° turn error, keeps every vertex at or above its minY, so a pit's walls and rim " +
                "stay as they are. A pit floor (most of the area starts more than 1 m above y, or pickaxeOnly) is finished by the pickaxe " +
                "alone within 3 m of protected ground, to ±0.3 m, choosing each swing by a search over simulated digs. 'goals' limits the target to some vertices. " +
                "Blocks until done and returns {ok, dryRun, stopped (completed | no_progress | max_ops | max_swings | " +
                "pickaxe_miss | out_of_materials | missing_station | no_stamina | tool_broken | human_input | input_blocked | stuck | " +
                "timeout | cancelled | dead | busy | error | dry_run), detail?, mode, y, tolerance, area, before and after {samples, " +
                "within, minDev, maxDev, meanDev, meanAbsDev, maxAbsDev} (dev = height - y), ops {level, raise, pickaxe, swings, " +
                "misses, passes}, pitFloor, floorTolerance, protected {vertices, belowMin}, reversals (vertices moved both ways > 0.1 m), trimReversals (pickaxe overshoot the hoe lifted back, " +
                "<= 0.5 m), tools {level, raise, pickaxe {carried, used, item, attack {type, range, height, offset, angle, rayWidth, " +
                "maxYAngle, hitPoint, pickaxeSpecial, stamina}, dig {piece, radius, delta, power}}}, stone {before, after}, " +
                "digTargets? and nextSwing? {stand, yaw, hit} (dryRun), nextPass? (dryRun: the first hoe pass's ops), ignoredByMode, " +
                "notReachedCount, notReached:[{x, z, y, dev, reason (open | cut_limit | no_lower_ground | no_seed | fill_needs_raise | " +
                "fill_overshoot | raise_reversal | clamp_8m | pickaxe_no_aim | protected_nearby | private_zone | no_build_zone | level_<build result> | " +
                "raise_<build result> | no_ground)}]}. dryRun measures and plans without moving, swinging or placing. cancel_actions " +
                "stops it. Shares the action slot with build/move_to. " +
                "Each notReached row has state (done, infeasible with limit, blocked with cause, pending); the result has states counts and stopKind (completed, owner, resource, budget, blocked, error).",
                "{\"type\":\"object\",\"properties\":{" +
                "\"x\":{\"type\":\"number\",\"description\":\"World X of the area's center (with z and size).\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z of the area's center.\"}," +
                "\"size\":{\"type\":\"number\",\"description\":\"Side of the square centered on x, z in meters (default 4, max 32).\"}," +
                "\"x1\":{\"type\":\"number\",\"description\":\"Rectangle instead of x/z/size: one corner X.\"}," +
                "\"z1\":{\"type\":\"number\",\"description\":\"Rectangle: one corner Z.\"}," +
                "\"x2\":{\"type\":\"number\",\"description\":\"Rectangle: opposite corner X (sides at most 32 m).\"}," +
                "\"z2\":{\"type\":\"number\",\"description\":\"Rectangle: opposite corner Z.\"}," +
                "\"y\":{\"type\":\"number\",\"description\":\"Target terrain height (world Y).\"}," +
                "\"mode\":{\"type\":\"string\",\"enum\":[\"level\",\"raiseOnly\",\"lowerOnly\"],\"description\":\"level: cut and fill (default). raiseOnly: work only on ground that started below y (plus trimming what it raised); never digs. lowerOnly: work only on ground that started above y (including trimming back what the pickaxe dug below y), never raise or spend stone. A hoe op still moves all ground within 3 m toward y, never past it.\"}," +
                "\"pickaxe\":{\"type\":\"boolean\",\"description\":\"Dig with a carried pickaxe where the hoe cannot cut (level and lowerOnly; default true). false keeps hoe-only behaviour.\"}," +
                "\"maxSwings\":{\"type\":\"integer\",\"description\":\"Swing the pickaxe at most this many times in this call (default 300, max 1000).\"}," +
                "\"pickaxeOnly\":{\"type\":\"boolean\",\"description\":\"Treat the area as a pit floor: within 3 m of protected ground only the pickaxe works, to ±0.3 m (default: automatic when most of the area starts more than 1 m above y).\"}," +
                "\"goals\":{\"type\":\"array\",\"description\":\"Only these vertices ([x, z], the nearest vertex) get the target; the rest of the area has none but may be lowered by digs. Default: every vertex of the area.\",\"items\":{\"type\":\"array\",\"items\":{\"type\":\"number\"}}}," +
                "\"protect\":{\"type\":\"array\",\"description\":\"Minimum heights: [x, z, minY] for the vertex nearest x, z (ground under a piece, a rim). No swing is aimed whose dig, at any centre its aim error can reach, takes a vertex below its minY, and no Level ground smooths one below it. A vertex in the area with minY above y ends at minY (+0.3 m). Ground outside the area that started above y gets minY = its height.\",\"items\":{\"type\":\"array\",\"items\":{\"type\":\"number\"}}}," +
                "\"tolerance\":{\"type\":\"number\",\"description\":\"Accepted |height - y| per vertex in meters (default 0.05, min 0.01, max 1).\"}," +
                "\"dryRun\":{\"type\":\"boolean\",\"description\":\"Measure and report the first pass without moving or placing (default false).\"}," +
                "\"maxOps\":{\"type\":\"integer\",\"description\":\"Place at most this many hoe ops in this call (default 100, max 1000).\"}," +
                "\"timeoutMs\":{\"type\":\"integer\",\"description\":\"Stop with timeout after this many milliseconds (default and max 600000).\"}" +
                "},\"required\":[\"y\"]}");
            sb.Append(',');
            AppendTool(sb, "run_job",
                "Run a job (docs/job-schema.md: BepInEx/config/ValheimMCP/jobs/<name>.json, written by hand or by any tool) phase by phase with the existing tools: phases in ascending n; in a phase its owner_before, then its " +
                "steps in order (level_area with the step's args, build_plan with the named plan, set_signs through set_sign, " +
                "remove_pieces through remove_piece). Progress goes to jobs/<name>.state.json after every step and item; call again " +
                "to continue after any stop. A phase's owner_before stops with waiting_owner and its message; the next call with " +
                "confirm:true marks it done and continues. A build_plan or level_area step is done only when the tool returned " +
                "stopped:completed. A remove_pieces item is looked for at its plan state's done[id] pose (else the item's pose): same " +
                "prefab within 0.1 m and 1 degree, never the nearest other piece; none and not marked removed stops with not_found " +
                "and the pose. It never walks: a sign or piece out of reach stops with too_far and the pose (move_to with y, then call " +
                "again). A job whose level_area steps overlap with opposite modes (3 m spill included) is refused (terrain_overlap) " +
                "unless it carries a 'simulated' block (its terrain steps were simulated). Blocks until it stops and returns {ok, job, dryRun, stopped " +
                "(completed | waiting_owner | max_steps | timeout | cancelled | busy | error | not_in_game | not_found | too_far | " +
                "<the step tool's stop reason or error>), detail?, confirmed?, step?: {id, kind, phase, title, done, stopped, ...}, " +
                "message? (waiting_owner), item?, pose? {x, y, z, yaw, source (plan_state | job)}, result? (the tool's JSON that " +
                "stopped the step), ran:[{id, kind, stopped}], done, total, stateFile, elapsedMs}; refused: {ok:false, error " +
                "(terrain_overlap with overlaps:[{a, aMode, b, bMode}], or a load/validation message)}. dryRun runs nothing and " +
                "lists the pending steps (wouldRun, remove poses) and overlaps. cancel_actions stops it. " +
                "ran rows and step have state; the result has states over the job's steps and stopKind.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"name\":{\"type\":\"string\",\"description\":\"Job name: BepInEx/config/ValheimMCP/jobs/<name>.json.\"}," +
                "\"confirm\":{\"type\":\"boolean\",\"description\":\"The player did what the waiting owner_before asked: mark it done and continue (default false).\"}," +
                "\"maxSteps\":{\"type\":\"integer\",\"description\":\"Run at most this many steps in this call (default: no limit; a confirm does not count).\"}," +
                "\"dryRun\":{\"type\":\"boolean\",\"description\":\"List what would run, without running anything (default false).\"}," +
                "\"timeoutMs\":{\"type\":\"integer\",\"description\":\"Shared by the steps: each gets what is left; stop with timeout after this many milliseconds and call again to continue (default and max 600000).\"}" +
                "},\"required\":[\"name\"]}");
            sb.Append(',');
            AppendTool(sb, "job_status",
                "A job's steps and state: {ok, job, running, current? (while run_job runs it), blueprint, site, jobHash, stopped, " +
                "updated, simulated?, next, message? (a waiting owner_before), overlaps, overlapsAllowed, steps:[{id, kind, phase, " +
                "title, done, stopped, detail?, plan? | mode, y, area | items, itemsDone}], done, total, stateFile}. Without name: " +
                "every job in BepInEx/config/ValheimMCP/jobs with its counts. " +
                "Each steps row has state (and cause when blocked); states counts the job's steps.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"name\":{\"type\":\"string\",\"description\":\"Job name (default: every job).\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "control",
                "Give one player input through the same input hook move_to steers with, handled by the game " +
                "as a key press: jump, crouch (toggles sneaking), dodge (a roll toward 'direction' relative " +
                "to the look, stamina permitting), block (raise the shield or weapon for holdMs; parries " +
                "need the timing of a real hit), attack / secondary (press and hold the primary or " +
                "secondary attack for holdMs, then release: draws and shoots a bow or crossbow, charges a " +
                "staff or a fishing cast). Aim first with look_at (and lock_target for bows with " +
                "BallisticLock). Blocks until done and returns {ok, action, stopped (completed | human_input " +
                "| timeout | cancelled | dead), heldMs, attacked, dodged, blocked, jumped (seen while it " +
                "ran), crouching, stamina, elapsedMs}. Any real player input stops it. Shares the action " +
                "slot with move_to/swing/plant.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"action\":{\"type\":\"string\",\"enum\":[\"jump\",\"crouch\",\"dodge\",\"block\",\"attack\",\"secondary\"]}," +
                "\"holdMs\":{\"type\":\"integer\",\"description\":\"block / attack / secondary: how long to hold before releasing (default 1000, max 10000). A bow is fully drawn after its draw time, about 1-2 s.\"}," +
                "\"direction\":{\"type\":\"string\",\"enum\":[\"forward\",\"back\",\"left\",\"right\"],\"description\":\"dodge: roll direction relative to where the player looks (default forward).\"}" +
                "},\"required\":[\"action\"]}");
            sb.Append(',');
            AppendTool(sb, "use_guardian_power",
                "Activate the chosen guardian power (Eikthyr, The Elder, Bonemass...) as the power key does " +
                "(Player.StartGuardianPower): refused while it cools down, while attacking or dodging, or when " +
                "none is chosen (pick one at its stone with interact). Returns {ok, power, name, messages}; " +
                "{ok:false, error:\"not_ready\", power, cooldown (seconds)} while it cools down.",
                "{\"type\":\"object\",\"properties\":{}}");
            sb.Append(',');
            AppendTool(sb, "use_portal",
                "Travel through a portal the way a player does: walks to a point in front of it on the " +
                "player's side, then into its opening, where the game's own trigger teleports (linked " +
                "portal, no-portal world settings, boss rule, ore and other blocked items), and waits until " +
                "the destination has loaded. Checked first: the portal is linked and the inventory may pass. " +
                "Pick it by id (get_nearby, station.type portal) or x, y, z; it must be within 60 m. Blocks " +
                "until the arrival and returns {ok, stopped (arrived | no_teleport | load_timeout | " +
                "walk_<move_to stop> | human_input | cancelled | dead), tag, from, to, elapsedMs}; errors " +
                "(ok:false, error, detail): not_found, not_loaded, not_connected, not_teleportable, too_far. " +
                "Shares the action slot with move_to/swing/plant. " +
                "The result has stopKind: completed, owner, resource, budget, blocked or error.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"id\":{\"type\":\"string\",\"description\":\"Portal id from get_nearby.\"}," +
                "\"x\":{\"type\":\"number\",\"description\":\"World X of the portal (with y and z, instead of id).\"}," +
                "\"y\":{\"type\":\"number\",\"description\":\"World Y of the portal.\"}," +
                "\"z\":{\"type\":\"number\",\"description\":\"World Z of the portal.\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "count_items",
                "Count items at hand: in the local player's inventory and in every loaded container within " +
                "60 m (the transfer radius) the player may open (private chests of others and warded ones are " +
                "left out), the set load_station pulls from. A read on the main thread, not a job: it never " +
                "returns busy. Returns {ok, radius, items:[{item, name (in-game), inventory, containers, " +
                "total, error?}]}; a prefab id ObjectDB does not know gives error \"unknown_item\" on its row; " +
                "{ok:false, error:\"not_in_game\"} outside a world.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"items\":{\"type\":\"array\",\"items\":{\"type\":\"string\"},\"description\":\"Item prefab ids, exact case (e.g. CopperOre, Coal, Softtissue).\"}" +
                "},\"required\":[\"items\"]}");
            sb.Append(',');
            AppendTool(sb, "load_station",
                "Load one material into the station input under the player's crosshair (what Use would hit): " +
                "the ore or fuel input of a smelter, blast furnace, charcoal kiln, eitr refinery (Soft Tissue " +
                "input, Sap fuel), windmill, spinning wheel, hot tub or frigid kiln; the fuel input of the " +
                "stone oven (Wood) or frost foundry (Liquid Frost); or a refillable fire as a whole (campfire, " +
                "hearth, bonfire, braziers, torches: their fuel item). Never picks another " +
                "station or input: an item the aimed input does not take is refused with where it goes. Fills " +
                "what the input can still take, first from the player's inventory, then by pulling the rest " +
                "from the nearest containers within 60 m that hold it (as transfer_items, chest to player, " +
                "without the reach limit), then feeding it one confirmed Use press at a time (as " +
                "feed_station). At most 60 s. Returns {ok, item, name, station:{id, prefab, name}, input " +
                "(ore | fuel), loaded, pulled:[{container, amount}], leftover (pulled into the inventory but " +
                "not fed), stopped (completed | full | out_of_items | refused | no_change = inventory full or " +
                "a press not confirmed | out_of_reach | cancelled | timeout), message (short text for a button), elapsedMs}; errors " +
                "(ok:false, error, message, detail, station?, input?): not_in_game, not_aiming, wrong_input " +
                "(expectedInput), wrong_station (expected:[{prefab, name, input}]), unsupported_station, " +
                "unknown_item, busy, in_use, no_ownership. Shares the action slot with move_to/swing/plant. " +
                "The result has stopKind: completed, owner, resource, budget, blocked or error.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"item\":{\"type\":\"string\",\"description\":\"Item prefab id, exact case (e.g. CopperOre, Coal, Wood).\"}" +
                "},\"required\":[\"item\"]}");
            sb.Append(',');
            AppendTool(sb, "load_options",
                "What load_station can load into the station input under the player's crosshair, resolved " +
                "as load_station does (what Use would hit, within interaction reach). A read on the main " +
                "thread, not a job: it never returns busy and never moves items. Returns {ok, station:{prefab, " +
                "name (in-game), input (ore | fuel)} | null, items:[{item (prefab, the value load_station " +
                "takes as item), name (in-game), total (inventory plus every loaded container within 60 m the " +
                "player may open, as count_items), room (how many that input still takes now, >= 0)}]}. " +
                "items: every item that input takes with total >= 1; fuel input: the station's fuel item " +
                "(ovens and fires too); ore input: its conversion inputs in the station's own order. station null and items [] when " +
                "the crosshair is not on a loadable input in reach; {ok:false, error:\"not_in_game\"} outside a world.",
                "{\"type\":\"object\",\"properties\":{}}");
            sb.Append(',');
            AppendTool(sb, "store_targets",
                "Where each storable item in the local player's inventory would be stored: one row per " +
                "Material or Trophy prefab, raw Consumable, or Misc item a recipe or piece consumes (equipment, ammo, " +
                "prepared food, meads, keys and quest items are never stored), in order of its first inventory slot (row-major), with the total over all its " +
                "stacks. Candidates are placed chests and barrels within 60 m the player may open (no carts, " +
                "tombstones, ships, obliterator). Target: the nearest one that already holds the item and has " +
                "room, then the next holder; only when none holds it, the nearest whose label sign names the " +
                "item's in-game name as a whole segment and has room. A read on the main thread, not a job: it " +
                "never returns busy. Returns {ok, radius, items:[{item, name, amount, target:{id, prefab, " +
                "sign} | null, reason (no_container | full, when target is null)}]}; {ok:false, " +
                "error:\"not_in_game\"} outside a world. " +
                "Each row also carries room: how many units of the item still fit in its target (0 when full, null when there is no container).",
                "{\"type\":\"object\",\"properties\":{}}");
            sb.Append(',');
            AppendTool(sb, "store_items",
                "Store every stack of the given storable items (or with all:true, of every storable item) " +
                "from the player's inventory into their targets as store_targets picks them, moved as " +
                "transfer_items does from \"player\" but within 60 m with no reach walk. A container that " +
                "fills up, is in use or cannot be opened passes the rest to the next candidate; what none " +
                "takes stays in the inventory. At most 60 s. Returns {ok, stored:[{item, name, amount, " +
                "container, sign}], kept:[{item, name, amount, reason (no_container | full | in_use | error), " +
                "detail?}], stopped (completed | partial | nothing_to_store | cancelled | timeout), message " +
                "(short text for a key), elapsedMs}; errors (ok:false, error, message, detail): not_in_game, " +
                "busy, unknown_item, not_storable, error. Shares the action slot with move_to/swing/plant. " +
                "Each kept row has state (and cause when blocked); the result has states per item and stopKind.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"items\":{\"type\":\"array\",\"items\":{\"type\":\"string\"},\"description\":\"Item prefab ids, exact case (e.g. Softtissue, CopperOre).\"}," +
                "\"all\":{\"type\":\"boolean\",\"description\":\"Store every storable item instead of a list.\"}" +
                "}}");
            sb.Append(',');
            AppendTool(sb, "safety_check",
                "Can ground mobs walk up to where the player stands? Samples the game's navmesh of each " +
                "agent type in the set (Humanoid plus the path agent of every non-tamed hostile within 80 m " +
                "that is not flying) on a ring 20-40 m around the player and asks Pathfinding.HavePath from " +
                "there to the player spot, waiting up to 10 s for the navmesh tiles to build. Shows one line " +
                "under the crosshair for 4 s and, when reachable, the path in the world. Returns {ok, verdict " +
                "(safe | caution | reachable | unknown), reason, message (the HUD text), reachers:[{agent, " +
                "names}], cautions:[{kind (ranged | melee_reach), name, detail}], agents:[{agent, status}], " +
                "height (m above the nearest reachable ground, or null), at:{x,y,z}, time (unix ms)}; " +
                "{ok:false, error:\"not_in_game\" | \"busy\"} (busy while a check runs). Flyers are not evaluated.",
                "{\"type\":\"object\",\"properties\":{}}");
            sb.Append(',');
            AppendTool(sb, "safety_state",
                "The safe-spot toggles and the last check shown: {ok, auto, route, cut, running, last " +
                "(as safety_check returns it) | null, cutPlan | null}. cutPlan (null while cut is off): {status " +
                "(ok | already_safe | no_cut | unknown), reason (no_cut: too_long | level_ground; unknown: computing, " +
                "navmesh_not_ready, no_check, ...), totalLength (m of wall, null unless ok or already_safe), " +
                "segments:[{a:{x,y,z}, b:{x,y,z}}] (wall lines on the ground), agents:[string]}. A main-thread read, never busy.",
                "{\"type\":\"object\",\"properties\":{}}");
            sb.Append(',');
            AppendTool(sb, "safety_set",
                "Switch the safe-spot toggles, in memory only (safeSpot.auto in valheimmcp.yml is read at " +
                "startup): auto (check by itself when standing still up high with enemies near), route (keep " +
                "the in-world path of a reachable result shown), cut (compute and draw the shortest walls, at most " +
                "60 m, that close every path of the last check's agent types to the player spot; recomputed after " +
                "each check). Returns the " +
                "safety_state payload.",
                "{\"type\":\"object\",\"properties\":{" +
                "\"auto\":{\"type\":\"boolean\"}," +
                "\"route\":{\"type\":\"boolean\"}," +
                "\"cut\":{\"type\":\"boolean\"}" +
                "}}");
            sb.Append("]}");
            return sb.ToString();
        }

        private static void AppendTool(StringBuilder sb, string name, string description, string schemaJson)
        {
            sb.Append("{\"name\":").Append(Json.Str(name))
                .Append(",\"description\":").Append(Json.Str(description))
                .Append(",\"inputSchema\":").Append(schemaJson).Append('}');
        }

        private static string ToolsCall(object id, Dictionary<string, object> req, int commandTimeoutMs)
        {
            if (!(req.TryGetValue("params", out var p) && p is Dictionary<string, object> pd))
                return ErrorResponse(id, -32602, "Invalid params");

            var name = pd.TryGetValue("name", out var n) ? n as string : null;
            var args = pd.TryGetValue("arguments", out var a) ? a as Dictionary<string, object> : null;
            if (string.IsNullOrEmpty(name)) return ErrorResponse(id, -32602, "Missing tool name");

            switch (name)
            {
                case "health":
                {
                    MainThreadDispatcher.RunBlocking(() => ConsoleBridge.IsReady, 2000, out var ready, out _);
                    return Result(id, ToolText(Json.Health(ready), false));
                }
                case "list_commands":
                {
                    var ok = MainThreadDispatcher.RunBlocking(
                        () => Json.Commands(ConsoleBridge.ListCommands()), 5000, out var listBody, out var err);
                    if (!ok) return Result(id, ToolText("timed out listing commands (game not ticking?)", true));
                    if (err != null) return Result(id, ToolText(err.Message, true));
                    return Result(id, ToolText(listBody, false));
                }
                case "run_command":
                {
                    var text = args != null && args.TryGetValue("text", out var t) ? t as string : null;
                    if (string.IsNullOrWhiteSpace(text)) return Result(id, ToolText("missing 'text' argument", true));

                    var ok = MainThreadDispatcher.RunBlocking(
                        () => ConsoleBridge.Run(text), commandTimeoutMs, out var result, out var err);
                    if (!ok)
                        return Result(id,
                            ToolText($"timed out after {commandTimeoutMs}ms (game paused or command hung?)", true));
                    if (err != null) return Result(id, ToolText(err.Message, true));

                    var joined = result.Output.Count > 0 ? string.Join("\n", result.Output) : "(no console output)";
                    if (!result.Ok)
                        joined = (result.Error ?? "command failed") +
                                 (result.Output.Count > 0 ? "\n" + string.Join("\n", result.Output) : "");
                    return Result(id, ToolText(joined, !result.Ok));
                }
                case "render_view":
                {
                    if (args == null ||
                        !(args.TryGetValue("x", out var xo) && xo is double xd) ||
                        !(args.TryGetValue("z", out var zo) && zo is double zd))
                        return Result(id, ToolText("render_view requires numeric 'x' and 'z'", true));

                    var x = (float)xd;
                    var z = (float)zd;
                    float? y = args.TryGetValue("y", out var yo) && yo is double yv ? (float)yv : null;
                    var yaw = (float)Num(args, "yaw", 45);
                    var pitch = (float)Num(args, "pitch", 35);
                    var dist = (float)Num(args, "dist", 12);
                    var size = (int)Num(args, "size", ModConfig.RenderDefaultSize);

                    var ok = MainThreadDispatcher.RunBlocking(
                        () => CameraRenderer.Render(x, z, y, yaw, pitch, dist, size), 20000, out var rr, out var err);
                    if (!ok) return Result(id, ToolText("render timed out (game not ticking?)", true));
                    if (err != null) return Result(id, ToolText("render threw: " + err.Message, true));
                    if (rr?.Png == null)
                        return Result(id, ToolText("render failed: " + (rr?.Error ?? "unknown"), true));
                    return Result(id, ToolImage(Convert.ToBase64String(rr.Png), "image/png"));
                }
                case "wait_for_log":
                    return Result(id, DoWaitForLog(args, null));
                case "get_log":
                    return Result(id, DoGetLog(args));
                case "get_player":
                    return Result(id, ReadGameState("player state", GameState.GetPlayer));
                case "get_inventory":
                    return Result(id, ReadGameState("inventory", GameState.GetInventory));
                case "get_world":
                    return Result(id, ReadGameState("world state", GameState.GetWorld));
                case "get_nearby":
                {
                    var radius = (float)Math.Min(Math.Max(Num(args, "radius", GameState.NearbyDefaultRadius), 1),
                        GameState.NearbyMaxRadius);
                    var kinds = new HashSet<string>(StringComparer.Ordinal);
                    if (args != null && args.TryGetValue("kinds", out var ko) && ko is List<object> kl)
                    {
                        foreach (var k in kl)
                        {
                            if (!(k is string ks) || Array.IndexOf(GameState.NearbyKinds, ks) < 0)
                                return Result(id, ToolText("unknown kind: " + k + " (valid: " +
                                                           string.Join(", ", GameState.NearbyKinds) + ")", true));
                            kinds.Add(ks);
                        }
                    }
                    if (kinds.Count == 0) kinds.UnionWith(GameState.NearbyKinds);
                    var nameFilter = args != null && args.TryGetValue("name", out var no) && no is string ns &&
                                     ns.Length > 0 ? ns : null;
                    return Result(id, ReadGameState("nearby entities", () => GameState.GetNearby(radius, kinds, nameFilter)));
                }
                case "swing":
                {
                    var count = (int)Num(args, "count", 1);
                    if (count < 1 || count > Actions.SwingMaxCount)
                        return Result(id, ToolText("'count' must be between 1 and " + Actions.SwingMaxCount, true));
                    var secondary = args != null && args.TryGetValue("secondary", out var so) && so is bool sv && sv;
                    // Blocks the HTTP thread until the job stops (Actions.Tick runs it on the main thread).
                    var body = Actions.Swing(count, secondary);
                    return Result(id, ToolText(body, body.StartsWith("{\"ok\":false")));
                }
                case "cancel_actions":
                    Jobs.Cancel();
                    Blueprint.Cancel();
                    TerrainLevel.Cancel();
                    return Result(id, ToolText(Actions.Cancel(), false));
                case "look_at":
                {
                    if (args == null ||
                        !(args.TryGetValue("x", out var lx) && lx is double lxd) ||
                        !(args.TryGetValue("y", out var ly) && ly is double lyd) ||
                        !(args.TryGetValue("z", out var lz) && lz is double lzd))
                        return Result(id, ToolText("look_at requires numeric 'x', 'y' and 'z'", true));
                    var body = ReadGameState("look direction", () => Actions.LookAt((float)lxd, (float)lyd, (float)lzd));
                    return Result(id, body);
                }
                case "move_to":
                {
                    var err = ParsePoint(args, "move_to", out var mxd, out var mzd);
                    if (err != null) return Result(id, ToolText(err, true));
                    var stopDistance = (float)Math.Max(Num(args, "stopDistance", Actions.MoveDefaultStopDistance), 0.1);
                    var run = args.TryGetValue("run", out var ro) && ro is bool rb && rb;
                    var timeoutMs = (int)Math.Min(Math.Max(Num(args, "timeoutMs", Actions.MoveDefaultTimeoutMs), 1000),
                        Actions.MoveMaxTimeoutMs);
                    Navigation.PathResult path = null;
                    float? my = args.TryGetValue("y", out var myo) && myo is double myd ? (float)myd : null;
                    if (my.HasValue || (args.TryGetValue("path", out var pao) && pao is bool pab && pab))
                    {
                        var pathErr = Navigation.Find((float)mxd, my, (float)mzd, Pathfinding.AgentType.Humanoid,
                            Navigation.DefaultWaitMs, out path, my.HasValue);
                        if (pathErr != null) return Result(id, ToolText(Json.Error(pathErr), true));
                        if (path.Waypoints.Count == 0) return Result(id, ToolText(Json.Error("no path"), true));
                    }
                    // Blocks the HTTP thread until the job stops (driven by Actions.Tick + the SetControls prefix).
                    var label = args.TryGetValue("pin", out var plo) ? plo as string : null;
                    var mjump = args.TryGetValue("jump", out var mjo) && mjo is bool mjb && mjb;
                    var body = Actions.MoveTo((float)mxd, (float)mzd, stopDistance, run, timeoutMs, path, label, mjump,
                        my.HasValue);
                    return Result(id, ToolText(body, body.StartsWith("{\"ok\":false")));
                }
                case "find_path":
                {
                    var err = ParsePoint(args, "find_path", out var fx, out var fz);
                    if (err != null) return Result(id, ToolText(err, true));
                    float? fy = args.TryGetValue("y", out var fyo) && fyo is double fyd ? (float)fyd : null;
                    var agentName = args.TryGetValue("agent", out var ao) ? ao as string : null;
                    if (!Navigation.TryParseAgent(agentName, out var agent))
                        return Result(id, ToolText("unknown agent: " + agentName + " (valid: " + Navigation.AgentNames() + ")", true));
                    var waitMs = (int)Math.Min(Math.Max(Num(args, "waitMs", Navigation.DefaultWaitMs), 0),
                        Navigation.MaxWaitMs);
                    var ping = args.TryGetValue("ping", out var pgo) && pgo is bool pgb && pgb;
                    // Blocks the HTTP thread while it retries (each attempt runs on the main thread).
                    var ladders = args.TryGetValue("ladders", out var lao) && lao is bool lab && lab;
                    var findErr = Navigation.Find((float)fx, fy, (float)fz, agent, waitMs, out var found, ladders);
                    if (findErr != null) return Result(id, ToolText(Json.Error(findErr), true));
                    var next = Navigation.NextWaypoint(found);
                    var pinged = false;
                    if (ping && next >= 0)
                    {
                        var np = found.Waypoints[next];
                        if (!MainThreadDispatcher.RunBlocking(() => Pins.Ping(np.x, np.z), 5000, out var pingBody, out var pex))
                            return Result(id, ToolText("timed out pinging (game not ticking?)", true));
                        if (pex != null) return Result(id, ToolText(pex.Message, true));
                        if (pingBody.StartsWith("{\"ok\":false")) return Result(id, ToolText(pingBody, true));
                        pinged = true;
                    }
                    return Result(id, ToolText(Navigation.ToJson(found, next, pinged), false));
                }
                case "plant":
                {
                    var err = ParsePlantRequest(args, out var plantReq);
                    if (err != null) return Result(id, ToolText(err, true));
                    string body;
                    if (plantReq.Preview)
                    {
                        // An old DLL ignores 'preview', so a caller must pair it with dryRun.
                        if (!plantReq.DryRun)
                            return Result(id, ToolText(Json.Error("bad_args: 'preview' requires 'dryRun': true"), true));
                        body = PlanPreview.PreviewSow(plantReq);
                    }
                    else if (plantReq.DryRun)
                    {
                        if (!MainThreadDispatcher.RunBlocking(() => Planting.DryRun(plantReq), 5000, out body, out var ex))
                            return Result(id, ToolText("timed out planning (game not ticking?)", true));
                        if (ex != null) return Result(id, ToolText(ex.Message, true));
                    }
                    else
                    {
                        // Blocks the HTTP thread until the job stops (Actions.Tick runs it on the main thread).
                        body = Actions.Plant(plantReq);
                    }
                    return Result(id, ToolText(body, body.StartsWith("{\"ok\":false")));
                }
                case "plant_capacity":
                {
                    var err = ParseCapacityArgs(args, out var kind, out var shape, out var size, out var cx,
                        out var cz, out var angle);
                    if (err != null) return Result(id, ToolText(Json.Error("bad_args: " + err), true));
                    if (!MainThreadDispatcher.RunBlocking(() => Planting.Capacity(kind, shape, size, cx, cz, angle),
                            5000, out var body, out var ex))
                        return Result(id, ToolText("timed out computing capacity (game not ticking?)", true));
                    if (ex != null) return Result(id, ToolText(ex.Message, true));
                    return Result(id, ToolText(body, body.StartsWith("{\"ok\":false")));
                }
                case "get_containers":
                {
                    var radius = (float)Math.Min(Math.Max(Num(args, "radius", Containers.DefaultRadius), 1),
                        Containers.MaxRadius);
                    var nameFilter = args != null && args.TryGetValue("name", out var no) && no is string ns &&
                                     ns.Length > 0 ? ns : null;
                    var itemFilter = args != null && args.TryGetValue("item", out var io) && io is string isv &&
                                     isv.Length > 0 ? isv : null;
                    var withItems = !(args != null && args.TryGetValue("items", out var wo) && wo is bool wb && !wb);
                    return Result(id, ReadGameState("containers",
                        () => Containers.GetContainers(radius, nameFilter, itemFilter, withItems)));
                }
                case "transfer_items":
                {
                    var from = args != null && args.TryGetValue("from", out var fo) ? fo as string : null;
                    var to = args != null && args.TryGetValue("to", out var too) ? too as string : null;
                    if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to))
                        return Result(id, ToolText("transfer_items requires string 'from' and 'to'", true));
                    HashSet<string> items = null;
                    if (args.TryGetValue("items", out var io) && io is List<object> il)
                    {
                        items = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var i in il)
                        {
                            if (!(i is string istr) || istr.Length == 0)
                                return Result(id, ToolText("'items' must be a list of prefab names", true));
                            items.Add(istr);
                        }
                        if (items.Count == 0) items = null;
                    }
                    var amount = (int)Num(args, "amount", 0);
                    if (args.ContainsKey("amount") && amount < 1)
                        return Result(id, ToolText("'amount' must be at least 1", true));
                    var mode = args.TryGetValue("mode", out var tmo) ? tmo as string ?? "" : "items";
                    if (mode != "items" && mode != "stackAll" && mode != "takeAll")
                        return Result(id, ToolText("'mode' must be items, stackAll or takeAll", true));
                    // Blocks the HTTP thread until the job stops (Actions.Tick runs it on the main thread).
                    var body = Actions.TransferItems(from, to, items, amount, mode);
                    return Result(id, ToolText(body, body.StartsWith("{\"ok\":false")));
                }
                case "get_signs":
                {
                    var radius = (float)Math.Min(Math.Max(Num(args, "radius", Signs.DefaultRadius), 1),
                        Signs.MaxRadius);
                    var contains = args != null && args.TryGetValue("contains", out var co) && co is string cs &&
                                   cs.Length > 0 ? cs : null;
                    return Result(id, ReadGameState("signs", () => Signs.GetSigns(radius, contains)));
                }
                case "set_sign":
                {
                    string body;
                    bool ok;
                    Exception ex;
                    if (args != null && args.TryGetValue("signs", out var slo))
                    {
                        if (!(slo is List<object> sl) || sl.Count == 0)
                            return Result(id, ToolText("'signs' must be a non-empty array", true));
                        if (sl.Count > Signs.MaxPerCall)
                            return Result(id, ToolText("'signs' is limited to " + Signs.MaxPerCall + " per call", true));
                        var edits = new List<Signs.Edit>();
                        foreach (var o in sl)
                        {
                            var perr = ParseSignEdit(o as Dictionary<string, object>, out var edit);
                            if (perr != null) return Result(id, ToolText("signs[" + edits.Count + "]: " + perr, true));
                            edits.Add(edit);
                        }
                        ok = MainThreadDispatcher.RunBlocking(() => Signs.SetMany(edits), 5000, out body, out ex);
                    }
                    else
                    {
                        var perr = ParseSignEdit(args, out var edit);
                        if (perr != null) return Result(id, ToolText("set_sign: " + perr, true));
                        ok = MainThreadDispatcher.RunBlocking(() => Signs.SetOne(edit), 5000, out body, out ex);
                    }
                    if (!ok) return Result(id, ToolText("timed out writing signs (game not ticking?)", true));
                    if (ex != null) return Result(id, ToolText(ex.Message, true));
                    return Result(id, ToolText(body, body.StartsWith("{\"ok\":false")));
                }
                case "get_pins":
                {
                    var nameFilter = args != null && args.TryGetValue("name", out var no) && no is string ns &&
                                     ns.Length > 0 ? ns : null;
                    float? px = args != null && args.TryGetValue("x", out var pxo) && pxo is double pxv ? (float)pxv : null;
                    float? pz = args != null && args.TryGetValue("z", out var pzo) && pzo is double pzv ? (float)pzv : null;
                    if (px.HasValue != pz.HasValue) return Result(id, ToolText("give both 'x' and 'z' or neither", true));
                    var radius = (float)Num(args, "radius", 0);
                    return Result(id, ReadGameState("pins", () => Pins.GetPins(nameFilter, px, pz, radius)));
                }
                case "add_pin":
                {
                    if (args == null || !(args.TryGetValue("pins", out var plo) && plo is List<object> pl) || pl.Count == 0)
                        return Result(id, ToolText("add_pin requires a non-empty 'pins' array", true));
                    if (pl.Count > Pins.MaxPinsPerCall)
                        return Result(id, ToolText("'pins' is limited to " + Pins.MaxPinsPerCall + " per call", true));
                    var specs = new List<Pins.PinSpec>();
                    foreach (var o in pl)
                    {
                        if (!(o is Dictionary<string, object> pin) ||
                            !(pin.TryGetValue("name", out var pn) && pn is string pns && pns.Length > 0) ||
                            !(pin.TryGetValue("x", out var pxo) && pxo is double pxd) ||
                            !(pin.TryGetValue("z", out var pzo) && pzo is double pzd))
                            return Result(id, ToolText("every pin needs a non-empty 'name' and numeric 'x' and 'z'", true));
                        var type = Minimap.PinType.Icon3;
                        if (pin.TryGetValue("type", out var pto) && !(pto is string pts && Pins.TryParseType(pts, out type)))
                            return Result(id, ToolText("unknown pin type: " + pto + " (valid: " +
                                                       string.Join(", ", Pins.TypeNames) + ")", true));
                        specs.Add(new Pins.PinSpec { Name = pns, X = (float)pxd, Z = (float)pzd, Type = type });
                    }
                    return Result(id, ReadGameState("pins", () => Pins.AddPins(specs)));
                }
                case "remove_pin":
                {
                    if (args == null || !(args.TryGetValue("names", out var nlo) && nlo is List<object> nl) || nl.Count == 0)
                        return Result(id, ToolText("remove_pin requires a non-empty 'names' array", true));
                    var names = new List<string>();
                    foreach (var o in nl)
                    {
                        if (!(o is string s) || s.Length == 0)
                            return Result(id, ToolText("'names' must be a list of pin names", true));
                        names.Add(s);
                    }
                    return Result(id, ReadGameState("pins", () => Pins.RemovePins(names)));
                }
                case "ping":
                {
                    var err = ParsePoint(args, "ping", out var px, out var pz);
                    if (err != null) return Result(id, ToolText(err, true));
                    return Result(id, ReadGameState("ping", () => Pins.Ping((float)px, (float)pz)));
                }
                case "draw_route":
                {
                    if (args == null || !(args.TryGetValue("name", out var rno) && rno is string rname && rname.Length > 0))
                        return Result(id, ToolText("draw_route requires a non-empty 'name'", true));
                    if (!(args.TryGetValue("points", out var plo) && plo is List<object> pl) || pl.Count < 2)
                        return Result(id, ToolText("draw_route requires a 'points' array of at least 2 points", true));
                    var xz = new float[pl.Count * 2];
                    for (var i = 0; i < pl.Count; i++)
                    {
                        if (!(pl[i] is Dictionary<string, object> pt) ||
                            !(pt.TryGetValue("x", out var pxo) && pxo is double pxd) ||
                            !(pt.TryGetValue("z", out var pzo) && pzo is double pzd))
                            return Result(id, ToolText("every point needs numeric 'x' and 'z'", true));
                        xz[2 * i] = (float)pxd;
                        xz[2 * i + 1] = (float)pzd;
                    }
                    var color = args.TryGetValue("color", out var co) ? co : null;
                    var label = args.TryGetValue("label", out var lo) ? lo : null;
                    if (color != null && !(color is string) || label != null && !(label is string))
                        return Result(id, ToolText("'color' and 'label' must be strings", true));
                    return Result(id, ReadGameState("routes", () => Routes.Draw(rname, xz, (string)color, (string)label)));
                }
                case "clear_route":
                {
                    var rno = args != null && args.TryGetValue("name", out var o) ? o : null;
                    if (rno != null && !(rno is string rns && rns.Length > 0))
                        return Result(id, ToolText("'name' must be a non-empty string", true));
                    var rname = (string)rno;
                    return Result(id, ReadGameState("routes", () => Routes.Clear(rname)));
                }
                case "list_routes":
                    return Result(id, ReadGameState("routes", Routes.List));
                case "consume_item":
                {
                    if (args == null || !(args.TryGetValue("item", out var io) && io is string item && item.Length > 0))
                        return Result(id, ToolText("consume_item requires a non-empty 'item'", true));
                    return Result(id, ReadGameState("inventory", () => Consume.ConsumeItem(item)));
                }
                case "get_resources":
                {
                    var radius = (float)Math.Min(Math.Max(Num(args, "radius", PinResources.DefaultRadius), 1),
                        PinResources.MaxRadius);
                    var x = (float)Num(args, "x", double.NaN);
                    var z = (float)Num(args, "z", double.NaN);
                    var filter = args != null && args.TryGetValue("filter", out var fo) && fo is string fs ? fs : null;
                    return Result(id, ReadGameState("resources", () => PinResources.Query(x, z, radius, filter)));
                }
                case "lock_target":
                {
                    if (args == null || !(args.TryGetValue("id", out var lo) && lo is string lid && lid.Length > 0))
                        return Result(id, ToolText("lock_target requires a non-empty 'id'", true));
                    return Result(id, ReadGameState("target", () => Targeting.Lock(lid)));
                }
                case "release_target":
                    return Result(id, ReadGameState("target", Targeting.Release));
                case "target_state":
                    return Result(id, ReadGameState("target", Targeting.State));
                case "drop_item":
                {
                    if (args == null || !(args.TryGetValue("item", out var dio) && dio is string ditem && ditem.Length > 0))
                        return Result(id, ToolText("drop_item requires a non-empty 'item'", true));
                    var damount = (int)Num(args, "amount", 1);
                    if (damount < 1) return Result(id, ToolText("'amount' must be at least 1", true));
                    var dx = (float)Num(args, "x", double.NaN);
                    var dz = (float)Num(args, "z", double.NaN);
                    var dtarget = args.TryGetValue("target", out var dto) && dto is string dts && dts.Length > 0 ? dts : null;
                    if (dtarget == null && (float.IsNaN(dx) || float.IsNaN(dz)))
                        return Result(id, ToolText("drop_item needs 'x' and 'z', or a 'target' id", true));
                    return Result(id, ReadGameState("inventory", () => Drop.DropItem(ditem, damount, dx, dz, dtarget)));
                }
                case "check_cover":
                {
                    var cr = (float)Math.Min(Math.Max(Num(args, "radius", CoverCheck.DefaultRadius), 0.5), CoverCheck.MaxRadius);
                    var cx = (float)Num(args, "x", double.NaN);
                    var cz = (float)Num(args, "z", double.NaN);
                    var cwd = (float)Math.Min(Math.Max(Num(args, "wallDistance", CoverCheck.DefaultWallDistance), 1), 20);
                    var cname = args != null && args.TryGetValue("name", out var cno) && cno is string cns && cns.Length > 0 ? cns : null;
                    return Result(id, ReadGameState("cover", () => CoverCheck.Check(cx, cz, cr, cname, cwd)));
                }
                case "get_terrain":
                    return Result(id, ReadGameState("terrain", () => TerrainSense.Read(args)));
                case "get_tools":
                    return Result(id, ReadGameState("tools", () => ToolState.Read(args)));
                case "get_threats":
                    return Result(id, ReadGameState("threats", () => Threats.Read(args)));
                case "repair_status":
                    return Result(id, ReadGameState("repair status", () => RepairStatus.Read(args)));
                case "probe_way":
                    return Result(id, ReadGameState("way", () => GroundProbe.Way(args)));
                case "probe_ground":
                    return Result(id, ReadGameState("ground", () => GroundProbe.Ground(args)));
                case "predict_removal":
                {
                    if (!MainThreadDispatcher.RunBlocking(() => PieceInspect.PredictRemoval(args), 5000, out var rbody, out var rex))
                        return Result(id, ToolText("timed out predicting removal (game not ticking?)", true));
                    if (rex != null) return Result(id, ToolText(rex.Message, true));
                    return Result(id, ToolText(rbody, rbody.StartsWith("{\"ok\":false")));
                }
                case "equip_item":
                case "unequip_item":
                {
                    if (args == null || !(args.TryGetValue("item", out var eio) && eio is string eitem && eitem.Length > 0))
                        return Result(id, ToolText(name + " requires a non-empty 'item'", true));
                    var equip = name == "equip_item";
                    return Result(id, ReadGameState("inventory", () => Equip.Toggle(eitem, equip)));
                }
                case "interact":
                {
                    var perr = ParseTarget(args, out var iid, out var ipt);
                    if (perr != null) return Result(id, ToolText("interact: " + perr, true));
                    var part = args.TryGetValue("part", out var ipo) && ipo is string ips && ips.Length > 0 ? ips : null;
                    var alt = args.TryGetValue("alt", out var iao) && iao is bool iab && iab;
                    var hold = args.TryGetValue("hold", out var iho) && iho is bool ihb && ihb;
                    var useItem = args.TryGetValue("item", out var iio) && iio is string iis && iis.Length > 0 ? iis : null;
                    return Result(id, ReadGameState("interaction", () => Interaction.Interact(iid, ipt, part, alt, hold, useItem)));
                }
                case "set_portal_tag":
                {
                    var perr = ParseTarget(args, out var tid, out var tpt);
                    if (perr != null) return Result(id, ToolText("set_portal_tag: " + perr, true));
                    if (!(args.TryGetValue("tag", out var tgo) && tgo is string tag))
                        return Result(id, ToolText("set_portal_tag requires string 'tag'", true));
                    return Result(id, ReadGameState("portal", () => Interaction.SetPortalTag(tid, tpt, tag)));
                }
                case "harvest":
                {
                    var hreq = new HarvestRequest
                    {
                        X = (float)Num(args, "x", double.NaN), Z = (float)Num(args, "z", double.NaN),
                        Radius = (float)Math.Min(Math.Max(Num(args, "radius", Actions.HarvestDefaultRadius), 0.5), Actions.HarvestMaxRadius),
                        Max = (int)Math.Min(Math.Max(Num(args, "max", Actions.HarvestDefaultMax), 1), Actions.HarvestMaxTargets)
                    };
                    if (float.IsNaN(hreq.X) != float.IsNaN(hreq.Z)) return Result(id, ToolText("give both 'x' and 'z' or neither", true));
                    hreq.Name = args != null && args.TryGetValue("name", out var hno) && hno is string hns && hns.Length > 0 ? hns : null;
                    if (args != null && args.TryGetValue("ids", out var hio))
                    {
                        if (!(hio is List<object> hil) || hil.Count == 0)
                            return Result(id, ToolText("'ids' must be a non-empty array of ids", true));
                        hreq.Ids = new List<string>();
                        foreach (var o in hil)
                        {
                            if (!(o is string hs) || hs.Length == 0) return Result(id, ToolText("'ids' must be a list of ids", true));
                            hreq.Ids.Add(hs);
                        }
                        if (hreq.Ids.Count > Actions.HarvestMaxTargets)
                            return Result(id, ToolText("'ids' is limited to " + Actions.HarvestMaxTargets + " per call", true));
                        hreq.Max = Actions.HarvestMaxTargets;
                    }
                    var planned = hreq.Ids?.Count ?? hreq.Max;
                    var hdflt = Math.Min(planned * Actions.HarvestDefaultMsPerTarget + 15000, PlantMaxTimeoutMs);
                    hreq.TimeoutMs = (int)Math.Min(Math.Max(Num(args, "timeoutMs", hdflt), 1000), PlantMaxTimeoutMs);
                    // Blocks the HTTP thread until the job stops (Actions.Tick runs it on the main thread).
                    var body = Actions.Harvest(hreq);
                    return Result(id, ToolText(body, body.StartsWith("{\"ok\":false")));
                }
                case "feed_station":
                case "collect_station":
                {
                    var perr = ParseTarget(args, out var sid, out var spt);
                    if (perr != null) return Result(id, ToolText(name + ": " + perr, true));
                    var collect = name == "collect_station";
                    var fuel = !collect && args.TryGetValue("fuel", out var sfo) && sfo is bool sfb && sfb;
                    var sitem = !collect && args.TryGetValue("item", out var sio) && sio is string sis && sis.Length > 0 ? sis : null;
                    var samount = collect ? 1 : (int)Num(args, "amount", 1);
                    if (samount < 1 || samount > Actions.StationMaxAmount)
                        return Result(id, ToolText("'amount' must be between 1 and " + Actions.StationMaxAmount, true));
                    // One press per 0.25 s or more, each confirmed within 3 s.
                    var stimeout = Math.Min(samount * 3500 + 5000, PlantMaxTimeoutMs);
                    var body = Actions.Station(sid, spt, collect, fuel, sitem, samount, stimeout);
                    return Result(id, ToolText(body, body.StartsWith("{\"ok\":false")));
                }
                case "remove_piece":
                case "repair_piece":
                {
                    var perr = ParseTarget(args, out var pid, out var ppt);
                    if (perr != null) return Result(id, ToolText(name + ": " + perr, true));
                    var ppick = name == "remove_piece" && args != null && args.TryGetValue("pickup", out var ppo) &&
                                ppo is bool ppb && ppb;
                    var body = Actions.PieceAction(pid, ppt, name == "repair_piece", ppick);
                    return Result(id, ToolText(body, body.StartsWith("{\"ok\":false")));
                }
                case "craft":
                {
                    var citem = args != null && args.TryGetValue("item", out var cio) && cio is string cis && cis.Length > 0 ? cis : null;
                    var crecipe = args != null && args.TryGetValue("recipe", out var cro) && cro is string crs && crs.Length > 0 ? crs : null;
                    if (citem == null && crecipe == null)
                        return Result(id, ToolText("craft requires a non-empty 'item' or 'recipe'", true));
                    string cid = null;
                    UnityEngine.Vector3? cpt = null;
                    if (args.ContainsKey("id") || args.ContainsKey("x"))
                    {
                        var perr = ParseTarget(args, out cid, out cpt);
                        if (perr != null) return Result(id, ToolText("craft: " + perr, true));
                    }
                    var cmulti = args.TryGetValue("multi", out var cmo) && cmo is bool cmb && cmb;
                    var ccount = cmulti ? 1 : (int)Num(args, "count", 1);
                    if (ccount < 1 || ccount > Actions.CraftMaxCount)
                        return Result(id, ToolText("'count' must be between 1 and " + Actions.CraftMaxCount, true));
                    var cupgrade = args.TryGetValue("upgrade", out var cuo) && cuo is bool cub && cub;
                    // InventoryGui.OnCraftPressed never multi-crafts an upgrade.
                    if (cmulti && cupgrade)
                        return Result(id, ToolText("craft: 'multi' does not apply to upgrades (the window multi-crafts new items only)", true));
                    var cvariant = (int)Num(args, "variant", 0);
                    var cpull = args.TryGetValue("pull", out var cpo) && cpo is bool cpb && cpb;
                    // The upgrader takes up to ~13 s; ordinary crafts 2 s each, a multi-craft 6 s; pulls one transfer's budget.
                    var ctimeout = (cupgrade ? 20000 : cmulti ? 7500 : ccount * 2500) + 5000 + (cpull ? Actions.TransferTimeoutMs : 0);
                    var body = Actions.Craft(cid, cpt, citem, crecipe, cupgrade, cvariant, ccount, cpull, cmulti, ctimeout);
                    return Result(id, ToolText(body, body.StartsWith("{\"ok\":false")));
                }
                case "craft_options":
                    return Result(id, ReadGameState("craft options", CraftOptions.Get));
                case "repair_items":
                {
                    var perr = ParseTarget(args, out var rid, out var rpt);
                    if (perr != null) return Result(id, ToolText("repair_items: " + perr, true));
                    return Result(id, ReadGameState("repair", () => Actions.RepairItems(rid, rpt)));
                }
                case "build":
                {
                    if (args == null || !(args.TryGetValue("piece", out var bpo) && bpo is string bpiece && bpiece.Length > 0))
                        return Result(id, ToolText("build requires a non-empty 'piece'", true));
                    var breq = new BuildRequest
                    {
                        Piece = bpiece,
                        DryRun = args.TryGetValue("dryRun", out var bdo) && bdo is bool bdb && bdb,
                        SnapTolerance = (float)Math.Min(Math.Max(Num(args, "snapTolerance", 0.5), 0.05), 3),
                        NoSnap = args.TryGetValue("noSnap", out var bns) && bns is bool bnsb && bnsb
                    };
                    var bpoints = new List<Dictionary<string, object>>();
                    if (args.TryGetValue("points", out var bplo))
                    {
                        if (!(bplo is List<object> bpl) || bpl.Count == 0)
                            return Result(id, ToolText("'points' must be a non-empty array", true));
                        foreach (var o in bpl) bpoints.Add(o as Dictionary<string, object>);
                    }
                    else bpoints.Add(args);
                    if (bpoints.Count > Actions.BuildMaxTargets)
                        return Result(id, ToolText("'points' is limited to " + Actions.BuildMaxTargets + " per call", true));
                    var bface = Num(args, "face", double.NaN);
                    var byaw = Num(args, "yaw", double.NaN);
                    var banchor = Num(args, "anchorSnap", -1);
                    foreach (var bp in bpoints)
                    {
                        if (bp == null)
                            return Result(id, ToolText("every placement needs numeric 'x' and 'z'", true));
                        Dictionary<string, object> bts = null;
                        if (bp.TryGetValue("targetSnap", out var btso))
                        {
                            bts = btso as Dictionary<string, object>;
                            if (bts != null && bts.TryGetValue("id", out var tido) && !(tido is string tids && tids.Length > 0))
                                return Result(id, ToolText("'targetSnap.id' must be a piece id string (\"<userID>:<id>\", from inspect_pieces)", true));
                            if (bts == null || !(bts.ContainsKey("id") || (bts.TryGetValue("x", out var tx) && tx is double && bts.TryGetValue("y", out var ty) && ty is double &&
                                bts.TryGetValue("z", out var tz) && tz is double)))
                                return Result(id, ToolText("'targetSnap' needs an 'id' (piece id) or numeric x, y, z (the existing piece's position), and index", true));
                        }
                        double bx, bz;
                        if (bts != null)
                        {
                            bx = Num(bts, "x", 0);
                            bz = Num(bts, "z", 0);
                        }
                        else if (!(bp.TryGetValue("x", out var bxo) && bxo is double bxd) ||
                                 !(bp.TryGetValue("z", out var bzo) && bzo is double bzd))
                            return Result(id, ToolText("every placement needs numeric 'x' and 'z'", true));
                        else
                        {
                            bx = bxd;
                            bz = bzd;
                        }
                        var bt = new BuildTarget
                        {
                            X = (float)bx, Z = (float)bz, Y = (float)Num(bp, "y", double.NaN), Rotation = (float)Num(bp, "rotation", 0),
                            Face = (float)Num(bp, "face", bface)
                        };
                        var yaw = Num(bp, "yaw", byaw);
                        if (!double.IsNaN(yaw))
                        {
                            if (double.IsInfinity(yaw)) return Result(id, ToolText("'yaw' must be a finite number of degrees", true));
                            bt.Yaw = (float)((yaw % 360 + 360) % 360);
                        }
                        var anchor = Num(bp, "anchorSnap", banchor);
                        if (anchor != -1)
                        {
                            if (anchor < 0 || anchor != Math.Floor(anchor) || anchor > 1000)
                                return Result(id, ToolText("'anchorSnap' must be a snap point index (integer >= 0)", true));
                            bt.AnchorSnap = (int)anchor;
                        }
                        if (bts != null)
                        {
                            var tidx = Num(bts, "index", double.NaN);
                            if (double.IsNaN(tidx) || tidx < 0 || tidx != Math.Floor(tidx) || tidx > 1000)
                                return Result(id, ToolText("'targetSnap.index' must be a snap point index (integer >= 0)", true));
                            if (bt.AnchorSnap < 0)
                                return Result(id, ToolText("'targetSnap' needs 'anchorSnap': which snap point of the new piece to attach", true));
                            var tby = (float)Num(bts, "y", 0);
                            bt.TargetPiece = new UnityEngine.Vector3((float)bx, tby, (float)bz);
                            bt.TargetSnap = (int)tidx;
                            bt.Y = tby;
                            if (bts.TryGetValue("id", out var tidv)) bt.TargetId = (string)tidv;
                            if (bts.TryGetValue("offset", out var tofo) && tofo != null)
                            {
                                var tof = tofo as Dictionary<string, object>;
                                if (tof == null)
                                    return Result(id, ToolText("'targetSnap.offset' must be an object {x, y, z} in world metres", true));
                                var ox = Num(tof, "x", 0);
                                var oy = Num(tof, "y", 0);
                                var oz = Num(tof, "z", 0);
                                if (!(Math.Abs(ox) <= 1) || !(Math.Abs(oy) <= 1) || !(Math.Abs(oz) <= 1))
                                    return Result(id, ToolText("'targetSnap.offset' x, y and z must be numbers within 1 m of 0", true));
                                bt.TargetOffset = new UnityEngine.Vector3((float)ox, (float)oy, (float)oz);
                            }
                        }
                        if (!float.IsNaN(bt.Face) && float.IsNaN(bt.Y) && bt.TargetId == null)
                            return Result(id, ToolText("a placement with 'face' needs 'y' (the height the horizontal ray is cast at)", true));
                        breq.Targets.Add(bt);
                    }
                    var bdflt = Math.Min(breq.Targets.Count * Actions.BuildDefaultMsPerTarget + 15000, PlantMaxTimeoutMs);
                    breq.TimeoutMs = (int)Math.Min(Math.Max(Num(args, "timeoutMs", bdflt), 1000), PlantMaxTimeoutMs);
                    // Blocks the HTTP thread until the job stops (Actions.Tick runs it on the main thread).
                    var body = Actions.Build(breq);
                    return Result(id, ToolText(body, body.StartsWith("{\"ok\":false")));
                }
                case "inspect_pieces":
                {
                    var iradius = (float)Math.Min(Math.Max(Num(args, "radius", PieceInspect.DefaultRadius), 1), PieceInspect.MaxRadius);
                    var ilimit = (int)Math.Min(Math.Max(Num(args, "limit", PieceInspect.DefaultLimit), 1), PieceInspect.MaxLimit);
                    var ix = Num(args, "x", double.NaN);
                    var iy = Num(args, "y", double.NaN);
                    var iz = Num(args, "z", double.NaN);
                    if (double.IsNaN(ix) != double.IsNaN(iz))
                        return Result(id, ToolText("give both 'x' and 'z' (or neither, to search around the player)", true));
                    var iname = args != null && args.TryGetValue("name", out var ino) && ino is string ins && ins.Length > 0 ? ins : null;
                    float? fx = double.IsNaN(ix) ? (float?)null : (float)ix;
                    float? fy = double.IsNaN(iy) ? (float?)null : (float)iy;
                    float? fz = double.IsNaN(iz) ? (float?)null : (float)iz;
                    if (!MainThreadDispatcher.RunBlocking(() => PieceInspect.Inspect(fx, fy, fz, iradius, iname, ilimit), 5000, out var ibody, out var iex))
                        return Result(id, ToolText("timed out reading pieces (game not ticking?)", true));
                    if (iex != null) return Result(id, ToolText(iex.Message, true));
                    return Result(id, ToolText(ibody, ibody.StartsWith("{\"ok\":false")));
                }
                case "predict_support":
                {
                    var spiece = args != null && args.TryGetValue("piece", out var spo) && spo is string sps && sps.Length > 0 ? sps : null;
                    if (spiece == null) return Result(id, ToolText("missing 'piece' (prefab name)", true));
                    var sx = Num(args, "x", double.NaN);
                    var sy = Num(args, "y", double.NaN);
                    var sz = Num(args, "z", double.NaN);
                    var syaw = Num(args, "yaw", 0);
                    if (double.IsNaN(sx) || double.IsNaN(sy) || double.IsNaN(sz) || double.IsInfinity(sx) || double.IsInfinity(sy) ||
                        double.IsInfinity(sz))
                        return Result(id, ToolText("'x', 'y' and 'z' must be finite numbers", true));
                    if (double.IsNaN(syaw) || double.IsInfinity(syaw)) return Result(id, ToolText("'yaw' must be a finite number of degrees", true));
                    var sexclude = args != null && args.TryGetValue("exclude", out var seo) && seo is string ses && ses.Length > 0 ? ses : null;
                    var spos = new UnityEngine.Vector3((float)sx, (float)sy, (float)sz);
                    var fyaw = (float)((syaw % 360 + 360) % 360);
                    if (!MainThreadDispatcher.RunBlocking(() => PieceInspect.Predict(spiece, spos, fyaw, sexclude), 5000, out var sbody, out var sex))
                        return Result(id, ToolText("timed out predicting support (game not ticking?)", true));
                    if (sex != null) return Result(id, ToolText(sex.Message, true));
                    return Result(id, ToolText(sbody, sbody.StartsWith("{\"ok\":false")));
                }
                case "build_plan":
                {
                    var pname = args != null && args.TryGetValue("name", out var pno) && pno is string pns && pns.Length > 0 ? pns : null;
                    Dictionary<string, object> pinline = null;
                    if (args != null && args.TryGetValue("plan", out var plo) && plo != null)
                    {
                        pinline = plo as Dictionary<string, object>;
                        if (pinline == null) return Result(id, ToolText("'plan' must be a plan object (docs/plan-schema.md)", true));
                    }
                    var pmax = Num(args, "maxPieces", 0);
                    if (pmax < 0 || pmax != Math.Floor(pmax)) return Result(id, ToolText("'maxPieces' must be a positive integer", true));
                    var pbody = Blueprint.BuildPlan(pname, pinline,
                        args != null && args.TryGetValue("dryRun", out var pdo) && pdo is bool pdb && pdb,
                        (int)Math.Min(pmax, int.MaxValue),
                        !(args != null && args.TryGetValue("fetchMaterials", out var pfo) && pfo is bool pfb && !pfb),
                        (float)Math.Min(Math.Max(Num(args, "fetchRadius", Blueprint.DefaultFetchRadius), 1), Containers.MaxRadius),
                        (float)Math.Min(Math.Max(Num(args, "snapTolerance", Blueprint.DefaultSnapTolerance), 0.01), 3),
                        (int)Math.Min(Math.Max(Num(args, "timeoutMs", Blueprint.MaxTimeoutMs), 1000), Blueprint.MaxTimeoutMs));
                    return Result(id, ToolText(pbody, pbody.StartsWith("{\"ok\":false")));
                }
                case "plan_status":
                {
                    var sname = args != null && args.TryGetValue("name", out var sno) && sno is string sns && sns.Length > 0 ? sns : null;
                    var sverify = args != null && args.TryGetValue("verify", out var svo) && svo is bool svb && svb;
                    // Not on the main thread: verify waits on it itself.
                    var stbody = Blueprint.Status(sname, sverify);
                    return Result(id, ToolText(stbody, stbody.StartsWith("{\"ok\":false")));
                }
                case "preview_plan":
                {
                    var vname = args != null && args.TryGetValue("name", out var vno) && vno is string vns && vns.Length > 0 ? vns : null;
                    Dictionary<string, object> vinline = null;
                    if (args != null && args.TryGetValue("plan", out var vlo) && vlo != null)
                    {
                        vinline = vlo as Dictionary<string, object>;
                        if (vinline == null) return Result(id, ToolText("'plan' must be a plan object (docs/plan-schema.md)", true));
                    }
                    var cerr = PlanPreview.ParseColors(args != null && args.TryGetValue("color", out var vco) ? vco : null, out var vready, out var vunsup);
                    if (cerr != null) return Result(id, ToolText(cerr, true));
                    var vbody = PlanPreview.Preview(vname, vinline,
                        !(args != null && args.TryGetValue("onlyRemaining", out var voo) && voo is bool vob && !vob), vready, vunsup);
                    return Result(id, ToolText(vbody, vbody.StartsWith("{\"ok\":false")));
                }
                case "clear_preview":
                {
                    var ckind = args != null && args.TryGetValue("kind", out var cko) ? cko : null;
                    if (ckind != null && !"sow".Equals(ckind) && !"plan".Equals(ckind))
                        return Result(id, ToolText(Json.Error("bad_args: 'kind' must be sow or plan"), true));
                    var cbody = PlanPreview.Clear(ckind as string);
                    return Result(id, ToolText(cbody, cbody.StartsWith("{\"ok\":false")));
                }
                case "level_area":
                {
                    var lerr = ParseLevelArea(args, out var lreq);
                    if (lerr != null) return Result(id, ToolText(lerr, true));
                    var lbody = TerrainLevel.LevelArea(lreq);
                    return Result(id, ToolText(lbody, lbody.StartsWith("{\"ok\":false")));
                }
                case "run_job":
                {
                    var jname = args != null && args.TryGetValue("name", out var jno) && jno is string jns && jns.Length > 0 ? jns : null;
                    var jmax = Num(args, "maxSteps", 0);
                    if (jmax < 0 || jmax != Math.Floor(jmax)) return Result(id, ToolText("'maxSteps' must be a positive integer", true));
                    var jbody = Jobs.RunJob(jname,
                        args != null && args.TryGetValue("confirm", out var jco) && jco is bool jcb && jcb,
                        (int)Math.Min(jmax, int.MaxValue),
                        args != null && args.TryGetValue("dryRun", out var jdo) && jdo is bool jdb && jdb,
                        (int)Math.Min(Math.Max(Num(args, "timeoutMs", Jobs.MaxTimeoutMs), 1000), Jobs.MaxTimeoutMs));
                    return Result(id, ToolText(jbody, jbody.StartsWith("{\"ok\":false")));
                }
                case "job_status":
                {
                    var jsname = args != null && args.TryGetValue("name", out var jso) && jso is string jss && jss.Length > 0 ? jss : null;
                    var jsbody = Jobs.Status(jsname);
                    return Result(id, ToolText(jsbody, jsbody.StartsWith("{\"ok\":false")));
                }
                case "control":
                {
                    var action = args != null && args.TryGetValue("action", out var cao) ? cao as string : null;
                    if (Array.IndexOf(new[] { "jump", "crouch", "dodge", "block", "attack", "secondary" }, action) < 0)
                        return Result(id, ToolText("'action' must be jump, crouch, dodge, block, attack or secondary", true));
                    var holdMs = (int)Math.Min(Math.Max(Num(args, "holdMs", 1000), 50), Actions.ControlMaxHoldMs);
                    var dir = args.TryGetValue("direction", out var cdo) ? cdo as string ?? "" : "forward";
                    UnityEngine.Vector3 move;
                    switch (dir)
                    {
                        case "forward": move = UnityEngine.Vector3.forward; break;
                        case "back": move = UnityEngine.Vector3.back; break;
                        case "left": move = UnityEngine.Vector3.left; break;
                        case "right": move = UnityEngine.Vector3.right; break;
                        default: return Result(id, ToolText("'direction' must be forward, back, left or right", true));
                    }
                    var body = Actions.Control(action, holdMs, move);
                    return Result(id, ToolText(body, body.StartsWith("{\"ok\":false")));
                }
                case "use_guardian_power":
                    return Result(id, ReadGameState("guardian power", Actions.UseGuardianPower));
                case "use_portal":
                {
                    var perr = ParseTarget(args, out var uid, out var upt);
                    if (perr != null) return Result(id, ToolText("use_portal: " + perr, true));
                    var body = Actions.UsePortal(uid, upt);
                    return Result(id, ToolText(body, body.StartsWith("{\"ok\":false")));
                }
                case "count_items":
                {
                    if (args == null || !(args.TryGetValue("items", out var cio) && cio is List<object> cil) || cil.Count == 0)
                        return Result(id, ToolText("count_items requires a non-empty 'items' list of prefab ids", true));
                    var citems = new List<string>();
                    foreach (var o in cil)
                    {
                        if (!(o is string cs) || cs.Length == 0)
                            return Result(id, ToolText("'items' must be a list of prefab ids", true));
                        citems.Add(cs);
                    }
                    return Result(id, ReadGameState("items", () => StationLoad.CountItems(citems)));
                }
                case "load_station":
                {
                    if (args == null || !(args.TryGetValue("item", out var lio) && lio is string litem && litem.Length > 0))
                        return Result(id, ToolText("load_station requires a non-empty 'item'", true));
                    // Blocks the HTTP thread until the job stops (Actions.Tick runs it on the main thread).
                    var body = Actions.LoadStation(litem);
                    return Result(id, ToolText(body, body.StartsWith("{\"ok\":false")));
                }
                case "load_options":
                    return Result(id, ReadGameState("load options", StationLoad.LoadOptions));
                case "store_targets":
                    return Result(id, ReadGameState("store targets", Storage.StoreTargets));
                case "store_items":
                {
                    var sall = args != null && args.TryGetValue("all", out var sao) && sao is bool sab && sab;
                    var sitems = new List<string>();
                    if (!sall)
                    {
                        if (args == null || !(args.TryGetValue("items", out var sio) && sio is List<object> sil) || sil.Count == 0)
                            return Result(id, ToolText("store_items requires a non-empty 'items' list of prefab ids or all:true", true));
                        foreach (var o in sil)
                        {
                            if (!(o is string ss) || ss.Length == 0)
                                return Result(id, ToolText("'items' must be a list of prefab ids", true));
                            sitems.Add(ss);
                        }
                    }
                    // Blocks the HTTP thread until the job stops (Actions.Tick runs it on the main thread).
                    var body = Actions.StoreItems(sitems, sall);
                    return Result(id, ToolText(body, body.StartsWith("{\"ok\":false")));
                }
                case "safety_check":
                {
                    // Blocks the HTTP thread while the check waits for navmesh tiles (at most ~10 s).
                    var body = SafeSpot.CheckBlocking();
                    return Result(id, ToolText(body, body.StartsWith("{\"ok\":false")));
                }
                case "safety_state":
                    return Result(id, ReadGameState("safety state", SafeSpot.State));
                case "safety_set":
                {
                    bool? sauto = null, sroute = null, scut = null;
                    foreach (var key in new[] { "auto", "route", "cut" })
                    {
                        if (args == null || !args.TryGetValue(key, out var so)) continue;
                        if (!(so is bool sb)) return Result(id, ToolText("'" + key + "' must be a boolean", true));
                        if (key == "auto") sauto = sb;
                        else if (key == "route") sroute = sb;
                        else scut = sb;
                    }
                    return Result(id, ReadGameState("safety state", () => SafeSpot.Set(sauto, sroute, scut)));
                }
                default:
                    return ErrorResponse(id, -32602, "Unknown tool: " + name);
            }
        }

        // Validate and convert plant arguments; returns an error message or null.
        private static string ParsePlantRequest(Dictionary<string, object> args, out PlantRequest req)
        {
            req = new PlantRequest();
            if (args == null) return "plant requires 'piece' and 'mode'";
            req.Piece = args.TryGetValue("piece", out var po) ? po as string : null;
            req.Mode = args.TryGetValue("mode", out var mo) ? mo as string : null;
            if (string.IsNullOrEmpty(req.Piece)) return "plant requires 'piece' (e.g. sapling_onion)";
            req.X = (float)Num(args, "x", double.NaN);
            req.Z = (float)Num(args, "z", double.NaN);
            req.Angle = (float)Num(args, "angle", double.NaN);
            req.Radius = (float)Num(args, "radius", 0);
            req.Rows = (int)Num(args, "rows", 0);
            req.Cols = (int)Num(args, "cols", 0);
            req.Count = (int)Num(args, "count", 0);
            req.Spacing = (float)Num(args, "spacing", double.NaN);
            req.RowSpacing = (float)Num(args, "rowSpacing", double.NaN);
            req.DryRun = args.TryGetValue("dryRun", out var dro) && dro is bool drb && drb;
            req.Preview = args.TryGetValue("preview", out var pvo) && pvo is bool pvb && pvb;
            var maxTargets = req.Preview ? Planting.PreviewMaxTargets : Planting.MaxTargets;
            if (req.Rows < 0 || req.Cols < 0 || req.Count < 0) return "'rows', 'cols' and 'count' must not be negative";
            if (req.Count > maxTargets) return "'count' is limited to " + maxTargets + " per call";

            int planned;
            switch (req.Mode)
            {
                case "grid":
                    if (float.IsNaN(req.X) || float.IsNaN(req.Z)) return "grid mode requires 'x' and 'z' (first plant)";
                    if (req.Rows < 1) return "grid mode requires 'rows' >= 1";
                    if (req.Cols < 1 && req.Count < 1) return "grid mode requires 'cols' or 'count'";
                    var cells = req.Cols > 0 ? (long)req.Rows * req.Cols : req.Count;
                    if (req.Count > 0) cells = Math.Min(cells, req.Count);
                    if (cells > maxTargets)
                        return "grid has " + cells + " plants; the limit per call is " + maxTargets;
                    planned = (int)cells;
                    break;
                case "fill":
                    if (float.IsNaN(req.X) || float.IsNaN(req.Z)) return "fill mode requires 'x' and 'z' (circle centre)";
                    if (!(req.Radius > 0) || req.Radius > Planting.FillMaxRadius)
                        return "fill mode requires 0 < 'radius' <= " + Planting.FillMaxRadius;
                    if (req.Count < 1) return "fill mode requires 'count' >= 1";
                    planned = req.Count;
                    break;
                case "points":
                    if (!(args.TryGetValue("points", out var pts) && pts is List<object> pl) || pl.Count == 0)
                        return "points mode requires a non-empty 'points' array";
                    if (pl.Count > maxTargets) return "'points' is limited to " + maxTargets + " per call";
                    foreach (var o in pl)
                    {
                        if (!(o is Dictionary<string, object> pd) ||
                            !(pd.TryGetValue("x", out var px) && px is double pxd) ||
                            !(pd.TryGetValue("z", out var pz) && pz is double pzd))
                            return "every point needs numeric 'x' and 'z'";
                        req.Points.Add(new UnityEngine.Vector2((float)pxd, (float)pzd));
                    }
                    planned = req.Points.Count;
                    break;
                case "field":
                case "circle":
                case "square":
                    var areaErr = ParseArea(args, req.Mode, out req.Size);
                    if (areaErr != null) return areaErr;
                    planned = req.Count > 0 ? req.Count : Planting.MaxTargets;
                    break;
                default:
                    return "plant requires 'mode': grid | fill | points | field | circle | square";
            }
            if (!Planting.IsAreaMode(req.Mode) && float.IsNaN(req.Angle)) req.Angle = 0f;

            var dflt = Math.Min(planned * Actions.PlantDefaultMsPerTarget + 15000, PlantMaxTimeoutMs);
            req.TimeoutMs = (int)Math.Min(Math.Max(Num(args, "timeoutMs", dflt), 1000), PlantMaxTimeoutMs);
            return null;
        }

        private const int PlantMaxTimeoutMs = 600000;

        // The area arguments plant_capacity and plant's field/circle/square modes share; the anchor and
        // angle default (NaN) to the player's position and yaw on the main thread.
        private static string ParseArea(Dictionary<string, object> args, string shape, out float size)
        {
            size = (float)Num(args, "size", double.NaN);
            var hasX = !double.IsNaN(Num(args, "x", double.NaN));
            var hasZ = !double.IsNaN(Num(args, "z", double.NaN));
            if (hasX != hasZ) return "'x' and 'z' go together";
            if (shape == "field") return null;
            if (!(size >= SowLattice.MinSize && size <= SowLattice.MaxSize))
                return shape + " requires 'size' between " + SowLattice.MinSize + " and " + SowLattice.MaxSize + " m";
            return null;
        }

        private static string ParseCapacityArgs(Dictionary<string, object> args, out string kind, out string shape,
            out float size, out float x, out float z, out float angle)
        {
            kind = args != null && args.TryGetValue("kind", out var ko) ? ko as string : null;
            shape = args != null && args.TryGetValue("shape", out var so) ? so as string : null;
            x = (float)Num(args, "x", double.NaN);
            z = (float)Num(args, "z", double.NaN);
            angle = (float)Num(args, "angle", double.NaN);
            size = float.NaN;
            if (kind != "crops" && kind != "trees") return "'kind' must be crops or trees";
            if (shape == null) shape = kind == "crops" ? "field" : "circle";
            if (!Planting.IsAreaMode(shape)) return "'shape' must be field, circle or square";
            return ParseArea(args, shape, out size);
        }

        // A target point from numeric 'x'/'z' or from the saved map pin named by 'pin';
        // returns an error message or null.
        private static string ParsePoint(Dictionary<string, object> args, string tool, out double x, out double z)
        {
            x = z = 0;
            if (args != null && args.TryGetValue("pin", out var po) && po is string pin && pin.Length > 0)
            {
                var resolveErr = "";
                var pos = UnityEngine.Vector3.zero;
                if (!MainThreadDispatcher.RunBlocking(() => Pins.Resolve(pin, out pos), 5000, out resolveErr, out var ex))
                    return "timed out reading pins (game not ticking?)";
                if (ex != null) return ex.Message;
                if (resolveErr != null) return resolveErr;
                x = pos.x;
                z = pos.z;
                return null;
            }
            if (args == null ||
                !(args.TryGetValue("x", out var xo) && xo is double xd) ||
                !(args.TryGetValue("z", out var zo) && zo is double zd))
                return tool + " requires numeric 'x' and 'z', or 'pin'";
            x = xd;
            z = zd;
            return null;
        }

        // An object picked by string 'id' or numeric 'x','y','z'; returns an error message or null.
        private static string ParseTarget(Dictionary<string, object> a, out string oid, out UnityEngine.Vector3? point)
        {
            oid = null;
            point = null;
            if (a == null) return "needs 'id' or 'x','y','z'";
            if (a.TryGetValue("id", out var io))
            {
                if (!(io is string sid) || sid.Length == 0) return "'id' must be a non-empty string";
                oid = sid;
                return null;
            }
            if (!(a.TryGetValue("x", out var xo) && xo is double x) ||
                !(a.TryGetValue("y", out var yo) && yo is double y) ||
                !(a.TryGetValue("z", out var zo) && zo is double z))
                return "needs 'id' or numeric 'x', 'y' and 'z'";
            point = new UnityEngine.Vector3((float)x, (float)y, (float)z);
            return null;
        }

        // level_area's arguments, as the tool and run_job's level_area steps take them. Error or null.
        internal static string ParseLevelArea(Dictionary<string, object> args, out LevelAreaRequest lreq)
        {
            lreq = null;
            var ly = Num(args, "y", double.NaN);
            if (double.IsNaN(ly) || double.IsInfinity(ly)) return "level_area needs a finite 'y' (target height)";
            lreq = new LevelAreaRequest { Y = (float)ly };
            var lx1 = Num(args, "x1", double.NaN);
            var lz1 = Num(args, "z1", double.NaN);
            var lx2 = Num(args, "x2", double.NaN);
            var lz2 = Num(args, "z2", double.NaN);
            if (!double.IsNaN(lx1) || !double.IsNaN(lz1) || !double.IsNaN(lx2) || !double.IsNaN(lz2))
            {
                if (double.IsNaN(lx1) || double.IsNaN(lz1) || double.IsNaN(lx2) || double.IsNaN(lz2))
                    return "a rectangle needs all of 'x1', 'z1', 'x2', 'z2'";
                lreq.X1 = (float)Math.Min(lx1, lx2);
                lreq.X2 = (float)Math.Max(lx1, lx2);
                lreq.Z1 = (float)Math.Min(lz1, lz2);
                lreq.Z2 = (float)Math.Max(lz1, lz2);
            }
            else
            {
                var lx = Num(args, "x", double.NaN);
                var lz = Num(args, "z", double.NaN);
                if (double.IsNaN(lx) || double.IsNaN(lz))
                    return "give the area as 'x', 'z' (+ 'size') or 'x1', 'z1', 'x2', 'z2'";
                var lsize = Num(args, "size", 4);
                if (!(lsize > 0)) return "'size' must be positive";
                lreq.X1 = (float)(lx - lsize / 2);
                lreq.X2 = (float)(lx + lsize / 2);
                lreq.Z1 = (float)(lz - lsize / 2);
                lreq.Z2 = (float)(lz + lsize / 2);
            }
            if (lreq.X2 - lreq.X1 > TerrainLevel.MaxSide || lreq.Z2 - lreq.Z1 > TerrainLevel.MaxSide)
                return "the area's sides are limited to " + TerrainLevel.MaxSide + " m";
            var lmode = args != null && args.TryGetValue("mode", out var lmo) && lmo is string lms ? lms : "level";
            if (lmode != "level" && lmode != "raiseOnly" && lmode != "lowerOnly")
                return "'mode' must be level, raiseOnly or lowerOnly";
            lreq.Mode = lmode;
            lreq.Tolerance = (float)Math.Min(Math.Max(Num(args, "tolerance", 0.05), 0.01), 1);
            lreq.DryRun = args != null && args.TryGetValue("dryRun", out var ldo) && ldo is bool ldb && ldb;
            lreq.MaxOps = (int)Math.Min(Math.Max(Num(args, "maxOps", TerrainLevel.DefaultMaxOps), 1), TerrainLevel.MaxOpsCap);
            lreq.Pickaxe = !(args != null && args.TryGetValue("pickaxe", out var lpo) && lpo is bool lpb && !lpb);
            lreq.MaxSwings = (int)Math.Min(Math.Max(Num(args, "maxSwings", LevelLoop.DefaultMaxSwings), 1), LevelLoop.MaxSwingsCap);
            lreq.PickaxeOnly = args != null && args.TryGetValue("pickaxeOnly", out var lpoo) && lpoo is bool lpob && lpob;
            if (args != null && args.TryGetValue("protect", out var lpro) && lpro != null)
            {
                if (!(lpro is List<object> lprl)) return "'protect' must be an array of [x, z, minY]";
                foreach (var item in lprl)
                {
                    double px = double.NaN, pz = double.NaN, pm = double.NaN;
                    if (item is List<object> pl && pl.Count == 3)
                    {
                        px = pl[0] is double dx ? dx : double.NaN;
                        pz = pl[1] is double dz ? dz : double.NaN;
                        pm = pl[2] is double dm ? dm : double.NaN;
                    }
                    else if (item is Dictionary<string, object> pd)
                    {
                        px = Num(pd, "x", double.NaN);
                        pz = Num(pd, "z", double.NaN);
                        pm = Num(pd, "minY", double.NaN);
                    }
                    if (double.IsNaN(px) || double.IsNaN(pz) || double.IsNaN(pm) || double.IsInfinity(pm))
                        return "each 'protect' item is [x, z, minY] (or {x, z, minY}) with finite numbers";
                    lreq.Protect.Add(new[] { (float)px, (float)pz, (float)pm });
                }
            }
            if (args != null && args.TryGetValue("goals", out var lgo) && lgo != null)
            {
                if (!(lgo is List<object> lgl)) return "'goals' must be an array of [x, z]";
                foreach (var item in lgl)
                {
                    double gx = double.NaN, gz = double.NaN;
                    if (item is List<object> gl && gl.Count == 2)
                    {
                        gx = gl[0] is double dgx ? dgx : double.NaN;
                        gz = gl[1] is double dgz ? dgz : double.NaN;
                    }
                    else if (item is Dictionary<string, object> gd)
                    {
                        gx = Num(gd, "x", double.NaN);
                        gz = Num(gd, "z", double.NaN);
                    }
                    if (double.IsNaN(gx) || double.IsNaN(gz)) return "each 'goals' item is [x, z] (or {x, z})";
                    lreq.Goals.Add(new[] { (float)gx, (float)gz });
                }
            }
            lreq.TimeoutMs = (int)Math.Min(Math.Max(Num(args, "timeoutMs", TerrainLevel.MaxTimeoutMs), 1000), TerrainLevel.MaxTimeoutMs);
            return null;
        }

        // One set_sign edit: 'id' or numeric 'x','y','z', plus string 'text'.
        private static string ParseSignEdit(Dictionary<string, object> a, out Signs.Edit edit)
        {
            edit = null;
            if (a == null) return "needs 'id' or 'x','y','z', and 'text'";
            if (!(a.TryGetValue("text", out var to) && to is string text)) return "needs string 'text'";
            if (a.TryGetValue("id", out var io))
            {
                if (!(io is string sid) || sid.Length == 0) return "'id' must be a non-empty string";
                edit = new Signs.Edit { Id = sid, Text = text };
                return null;
            }
            if (!(a.TryGetValue("x", out var xo) && xo is double x) ||
                !(a.TryGetValue("y", out var yo) && yo is double y) ||
                !(a.TryGetValue("z", out var zo) && zo is double z))
                return "needs 'id' or numeric 'x', 'y' and 'z'";
            edit = new Signs.Edit { Pos = new UnityEngine.Vector3((float)x, (float)y, (float)z), Text = text };
            return null;
        }

        // Run a GameState reader on the main thread and wrap its JSON as a tool result.
        private static string ReadGameState(string what, Func<string> read)
        {
            var ok = MainThreadDispatcher.RunBlocking(read, 5000, out var body, out var err);
            if (!ok) return ToolText("timed out reading " + what + " (game not ticking?)", true);
            if (err != null) return ToolText(err.Message, true);
            return ToolText(body, false);
        }

        private static double Num(Dictionary<string, object> args, string key, double dflt)
        {
            return args != null && args.TryGetValue(key, out var v) && v is double d ? d : dflt;
        }

        // ---- wait_for_log ----

        // True when req is a tools/call for wait_for_log that carries an id (needed to
        // reply on the stream). Also extracts the arguments and params._meta.progressToken.
        private static bool IsWaitForLogCall(
            Dictionary<string, object> req, out object id, out Dictionary<string, object> args,
            out object progressToken)
        {
            id = null;
            args = null;
            progressToken = null;
            if (req == null) return false;
            if (!(req.TryGetValue("method", out var m) && m as string == "tools/call")) return false;
            if (!req.TryGetValue("id", out id)) return false;
            if (!(req.TryGetValue("params", out var p) && p is Dictionary<string, object> pd)) return false;
            if ((pd.TryGetValue("name", out var n) ? n as string : null) != "wait_for_log") return false;

            args = pd.TryGetValue("arguments", out var a) ? a as Dictionary<string, object> : null;
            if (pd.TryGetValue("_meta", out var meta) && meta is Dictionary<string, object> md &&
                md.TryGetValue("progressToken", out var tok))
                progressToken = tok;
            return true;
        }

        // Blocks until a log line matches, returning a tool-result payload. onLine, if
        // given, is invoked for every observed line while waiting (used for SSE progress).
        private static string DoWaitForLog(Dictionary<string, object> args, Action<string> onLine)
        {
            var pattern = args != null && args.TryGetValue("pattern", out var po) ? po as string : null;
            if (string.IsNullOrEmpty(pattern)) return ToolText("missing 'pattern' argument", true);

            var isRegex = args.TryGetValue("regex", out var ro) && ro is bool rb && rb;
            var timeoutMs = ModConfig.ClampWaitTimeout((int)Num(args, "timeoutMs", ModConfig.WaitDefaultTimeoutMs));

            Func<string, bool> predicate;
            if (isRegex)
            {
                Regex rx;
                try
                {
                    rx = new Regex(pattern);
                }
                catch (Exception ex)
                {
                    return ToolText("invalid regex: " + ex.Message, true);
                }

                predicate = line => rx.IsMatch(line);
            }
            else
            {
                predicate = line => line.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0;
            }

            var matched = LogWatch.Wait(predicate, timeoutMs, onLine, out var timedOut);
            if (timedOut) return ToolText($"timed out after {timeoutMs}ms waiting for log match: {pattern}", true);
            return ToolText("matched: " + matched, false);
        }

        // ---- get_log ----

        // Returns a tool-result payload: a header line with the cursor/counts, then the
        // matching log lines. Reads the LogWatch ring buffer directly (no main thread).
        private static string DoGetLog(Dictionary<string, object> args)
        {
            var since = (long)Num(args, "since", -1);
            var maxLines = ModConfig.ClampLogLines((int)Num(args, "maxLines", ModConfig.LogDefaultLines));
            var contains = args != null && args.TryGetValue("contains", out var co) ? co as string : null;
            var isRegex = args != null && args.TryGetValue("regex", out var ro) && ro is bool rb && rb;

            Func<string, bool> filter = null;
            if (!string.IsNullOrEmpty(contains))
            {
                if (isRegex)
                {
                    Regex rx;
                    try
                    {
                        rx = new Regex(contains);
                    }
                    catch (Exception ex)
                    {
                        return ToolText("invalid regex: " + ex.Message, true);
                    }

                    filter = line => rx.IsMatch(line);
                }
                else
                {
                    var needle = contains;
                    filter = line => line.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }

            var lines = LogWatch.GetLog(since, maxLines, filter, out var cursor, out var matching, out var dropped);
            var sb = new StringBuilder();
            sb.Append("cursor=").Append(cursor.ToString(CultureInfo.InvariantCulture))
                .Append(" returned=").Append(lines.Count.ToString(CultureInfo.InvariantCulture))
                .Append(" matching=").Append(matching.ToString(CultureInfo.InvariantCulture))
                .Append(" dropped=").Append(dropped.ToString(CultureInfo.InvariantCulture))
                .Append('\n');
            sb.Append(lines.Count > 0 ? string.Join("\n", lines) : "(no matching log lines)");
            return ToolText(sb.ToString(), false);
        }

        // SSE variant: stream progress (each observed line, plus periodic heartbeats so
        // the client's request timeout keeps resetting) while blocked, then the final
        // tool result, then close the stream.
        private static void StreamWaitForLog(
            object id, Dictionary<string, object> args, object progressToken, IMcpTransport tx)
        {
            tx.BeginSse();
            var counter = 0;

            void Emit(string message)
            {
                var n = Interlocked.Increment(ref counter);
                tx.SendSse(ProgressNotification(progressToken, n, message));
            }

            System.Threading.Timer heartbeat = null;
            try
            {
                heartbeat = new System.Threading.Timer(
                    _ =>
                    {
                        try
                        {
                            Emit("waiting…");
                        }
                        catch
                        {
                            /* transport closed */
                        }
                    }, null, ModConfig.WaitHeartbeatMs, ModConfig.WaitHeartbeatMs);

                var resultText = DoWaitForLog(args, line =>
                {
                    try
                    {
                        Emit(line);
                    }
                    catch
                    {
                        /* transport closed */
                    }
                });

                heartbeat.Dispose();
                heartbeat = null;
                tx.SendSse(Result(id, resultText));
            }
            catch (Exception ex)
            {
                tx.SendSse(Result(id, ToolText("wait_for_log threw: " + ex.Message, true)));
            }
            finally
            {
                heartbeat?.Dispose();
                tx.EndSse();
            }
        }

        // A notifications/progress message (a JSON-RPC notification — no id).
        private static string ProgressNotification(object progressToken, int progress, string message)
        {
            var sb = new StringBuilder();
            sb.Append("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\",\"params\":{");
            sb.Append("\"progressToken\":").Append(FormatId(progressToken));
            sb.Append(",\"progress\":").Append(progress.ToString(CultureInfo.InvariantCulture));
            if (message != null) sb.Append(",\"message\":").Append(Json.Str(message));
            sb.Append("}}");
            return sb.ToString();
        }

        // ---- JSON-RPC envelope helpers ----

        private static string ToolText(string text, bool isError)
        {
            return "{\"content\":[{\"type\":\"text\",\"text\":" + Json.Str(text) + "}],\"isError\":" +
                   (isError ? "true" : "false") + "}";
        }

        private static string ToolImage(string base64, string mimeType)
        {
            return "{\"content\":[{\"type\":\"image\",\"data\":" + Json.Str(base64) +
                   ",\"mimeType\":" + Json.Str(mimeType) + "}],\"isError\":false}";
        }

        private static string Result(object id, string resultJson)
        {
            return "{\"jsonrpc\":\"2.0\",\"id\":" + FormatId(id) + ",\"result\":" + resultJson + "}";
        }

        private static string ErrorResponse(object id, int code, string message)
        {
            return "{\"jsonrpc\":\"2.0\",\"id\":" + FormatId(id) +
                   ",\"error\":{\"code\":" + code.ToString(CultureInfo.InvariantCulture) +
                   ",\"message\":" + Json.Str(message) + "}}";
        }

        // Echo the request id with its original JSON type (int vs string).
        private static string FormatId(object id)
        {
            if (id == null) return "null";
            if (id is string s) return Json.Str(s);
            if (id is bool b) return b ? "true" : "false";
            if (id is double d)
            {
                if (!double.IsInfinity(d) && !double.IsNaN(d) && Math.Abs(d - Math.Floor(d)) < double.Epsilon &&
                    Math.Abs(d) < 9.2e18)
                    return ((long)d).ToString(CultureInfo.InvariantCulture);
                return d.ToString("R", CultureInfo.InvariantCulture);
            }

            return Json.Str(id.ToString());
        }
    }
}
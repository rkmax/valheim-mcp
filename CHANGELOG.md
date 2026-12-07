# Changelog

All notable changes to this project are documented here.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).


## [1.0.0] - 2026-12-07

First release of this fork, built on upstream ValheimMCP 0.2.2.

### Fixed
- `plant` / `plant_capacity` `field` stops at fences, walls and beams standing on cultivated ground
  (ground cultivated before building stays cultivated under them), so it no longer sows behind them.
- `plant` spacing and checks count each crop at its grown size (Seed Kale, seed onions and carrots,
  Jotun Puffs, Magecap grow wider than their sapling), so a slower sapling no longer loses its room
  to a neighbour that grew first and is destroyed at its own grow time. Trees are unchanged.
- `plant` area modes with fewer seeds than room sow a compact block around the anchor (a square
  spiral out of it, walked in serpentine rows) instead of whole rows across the area.
- Container label signs (`get_containers` `sign`, `store_targets`, `store_items`) no longer take the
  sign of the container below in a stacked rack: a label must sit at least 0.25 m above the pivot.
- `load_station` reports why a run pulled nothing when a container pull failed for another reason
  (`too_far`, `teleporting`, `not_loaded`): the first failure is in `detail` and `message` says why.

### Added
- `load_station` and `load_options` load the fuel input of fuelled cooking stations (stone oven
  Wood, frost foundry Liquid Frost) and refillable fires (campfire, hearth, braziers, torches), so
  station loading works on them too.
- `check_cover` covers windmills: rays from the propeller, with `power` (1 - cover, the grinding
  speed factor) and the live `powerOutput`.
- `load_options` MCP tool: the items the station input under the crosshair takes that are at
  hand, with how many and the room left in that input, resolved as `load_station` aims.
- `craft` takes `multi`: the crafting window's own Shift multi-craft (5x the recipe in one 6 s
  craft, requirements and skill gain x5); `craft_options` rows gain `multi` (whether the stock
  pays one).
- `craft_options` rows gain `food` (`{health, stamina, eitr}` of the output item, `null` when
  it is not a food).
- `craft_options` MCP tool: the new crafts the crafting window the player opened with Use
  offers, in the window's order, with how many of each the inventory plus the containers within
  60 m pay for.
- `craft` takes `pull`: it first moves the missing requirements from those containers into the
  inventory, and the result gains `pulled`.
- `craft` takes `recipe` (the recipe asset name `craft_options` rows carry) to craft that exact
  recipe where several make the same item, such as `Recipe_Bronze5`; `item` becomes optional
  with it.
- `get_terrain`, `get_tools`, `get_threats`, `repair_status`, `probe_way`, `probe_ground` and
  `predict_removal` MCP tools: per-vertex terrain with the hoe's remaining budgets, uses left on
  carried tools, hostiles and the last damage taken, the station that repairs each worn item,
  what the body meets along a line and where it can stand, and which pieces fall when some are
  removed. `get_player` gains `velocity`, `onGround` and `groundSlopeDeg`; `get_nearby` crafting
  stations gain `station`; `store_targets` rows gain `room`; `inspect_pieces` rows gain
  `supportedBy`; `plan_status` takes `verify` (`missing`, `unchecked`); `find_path` gains
  `reachable` and `creatures`.
- Result states: every row `build`, `plant`, `harvest`, `level_area`, `build_plan`, `run_job`,
  `store_items`, `plan_status` and `job_status` return carries `state` (`done`, `infeasible`,
  `blocked`, `pending`) with `cause` or `limit`, the loops' results carry `states` counts, and
  `stopKind` (`completed`, `owner`, `resource`, `budget`, `blocked`, `error`) is on those results and on
  `feed_station`, `collect_station`, `load_station`, `craft`, `repair_items`, `move_to` and `use_portal`.
- `plant_capacity` MCP tool: for each carried crop or sapling seed, how many plants fit in the
  cultivated field around the player (stopping at raised walls) or in a circle or square, on a
  lattice of the piece's growing distance + 0.01 m, counting only points that pass `plant`'s
  checks on ground with a normal y of at least 0.8.
- `plant` modes `field`, `circle` and `square` plant on that lattice, up to the seeds carried,
  continuing where the last call with the same anchor stopped; every per-point result gains `y`
  and `slope`.
- `plant` `preview` (with `dryRun`): shows a local ghost of the piece at every point the sow
  would plant, up to 2000 and the seeds carried, in the same slot as `preview_plan`; the reply
  adds `preview: {shown, capped}`.
- `clear_preview` `kind` (`sow` | `plan`) clears only a preview of that kind, and the reply
  names what was shown in `kind`.
- `safety_check`, `safety_state` and `safety_set` MCP tools: whether ground mobs can walk up to
  the player's spot, from the game's navmesh of each nearby hostile's agent type, with a 4 s line
  under the crosshair, an in-world route line for reachable results and an auto check when
  standing still up high with enemies near (`safeSpot.auto`). The check waits for the navmesh
  within 64 m (10 s of real time), runs its path queries a few milliseconds per frame, and
  answers `not_in_game` out of the world.
- `safety_set {cut}`: the shortest walls (minimum cut over the agents' navmesh, at most 60 m)
  that close every path of the last check to the player spot, drawn in the world with the total
  under the crosshair and served as `safety_state.cutPlan`. The plan is `unknown` unless every
  agent type of the check was evaluated (`navmesh_not_ready`) and the graph holds every layer
  (`graph_incomplete`); ground under an overhang of the same rock is a layer, and only local
  navmesh paths join neighbouring cells. A check that throws answers `error` instead of leaving
  every later check `busy`.
- `safety_set {cut}` no longer answers `ok` when a real navmesh route of the check crosses no wall of
  the plan: the plan is `unknown` with reason `model_missed_path`.
- `store_targets` / `store_items` store Misc items that a recipe or piece consumes (Barrel Hoops);
  keys and other Misc items stay in the inventory.
- `build` takes `face` (per point or as a default): the placement ray travels horizontally in
  that compass direction instead of straight down, so signs, wall torches and item stands can
  hang on the side of a beam or wall.
- `store_targets` and `store_items` MCP tools: where each storable item (Material, Trophy or
  raw Consumable such as berries; not cooked food, meads or potions) in the
  inventory goes (the nearest chest within 60 m that already holds it and has room, else one whose
  sign names it), and a job that stores whole items there without walking.
- `transfer_items` takes `"player"` as either side (the player's inventory, from interaction
  reach) and `mode: "stackAll"` / `"takeAll"`, the chest window's Place stacks and Take all.
- `equip_item` and `unequip_item` MCP tools: the inventory screen's equip toggle for weapons,
  tools, armour, utility items and ammo.
- `get_nearby`: an `id` on every entity, `hover` text, piece `healthRatio`, and `station` state
  for smelters, fermenters, beehives, cooking stations, fires and portals.
- `interact` MCP tool: Use or use-item on doors, beds, levers, item stands, wards, ladders,
  carts, tames and other interactables from the player's reach, returning the game's messages.
- `set_portal_tag` MCP tool: a portal's tag through `TeleportWorld.SetText`.
- `harvest` MCP tool: walk to and pick every ready pickable in an area or by id.
- `feed_station` and `collect_station` MCP tools: feed and empty smelters, kilns, fermenters,
  cooking stations, fires, beehives and sap collectors through their own Use inputs.
- `remove_piece` and `repair_piece` MCP tools: the hammer's remove and repair clicks on a piece.
- `craft` and `repair_items` MCP tools: craft, upgrade and repair items at a station through the
  crafting window's own `DoCrafting` and `RepairOneItem`.
- `build` MCP tool: place any unlocked hammer, hoe or cultivator piece with rotation through the
  plant tool's build path, with a dry run.
- `control` MCP tool (jump, crouch, dodge, block, held primary/secondary attack such as drawing a
  bow) and `use_guardian_power`; `move_to` takes `jump`, and `get_player` reports `guardianPower`.
- `use_portal` MCP tool: walk through a portal and wait for the destination to load.
- `load_station` and `count_items` MCP tools and `GET /icon`: load the aimed station input from
  nearby containers, count a material at hand, and serve item icons as PNG.
- `check_cover` MCP tool: why a piece is exposed or roofless, ray by ray, and where to
  close it, with the game's own cover rays and thresholds.
- `plant` MCP tool: grid / fill / points planting through the game's build path, with
  growth-space pre-checks and a dry-run mode.
- `get_nearby`: `name` filter and `plantStatus` / `growRadius` on plant pieces.
- `get_containers` MCP tool: loaded containers near the player with their items and
  label sign.
- `transfer_items` MCP tool: move item stacks between two containers through the
  game's open/ownership protocol, with partial results when the target fills.
- `get_signs` and `set_sign` MCP tools: list loaded signs with their text and write sign
  text (one or a batch) through the game's `Sign.SetText`, synced and persisted.
- `get_pins`, `add_pin`, `remove_pin` MCP tools: the local player's saved map pins, read
  and edited live through the game's minimap.
- `ping` MCP tool: the map ping, at a point or a saved pin; `move_to` accepts `pin`.
- `find_path` MCP tool: waypoints from the player to a point over the game's navmesh
  (`Pathfinding.GetPath`), working inside dungeon interiors; `ping` map-pings the next
  waypoint. `move_to` accepts `path: true` to walk those waypoints instead of a
  straight line, slowing into sharp turns and only cutting a corner when the
  player's capsule clears it. A partial path reports the mud pile, root or piece it
  ends against as `blocker`; each query also requests the navmesh tiles between the
  endpoints, not only those around them. When the path runs out or the player gets
  stuck, the job replans from the player's position (bounded, reported as
  `path.replans`) and stops as `blocked` when the path ends at a named blocker.
- `move_to` runs on ground steeper than 38°, where a walking player slides back, while
  stamina lasts.
- `draw_route`, `clear_route`, `list_routes` MCP tools: route lines on the large map and
  minimap through the RouteLines mod, a soft dependency looked up at call time.
- `consume_item` MCP tool: eat a food or drink a mead from the inventory through the
  game's own use path and limits.
- `get_resources` MCP tool: the ResourcePins mod's resource and place pins around a point, a
  soft dependency looked up at call time.
- `lock_target`, `release_target`, `target_state` MCP tools: the BallisticLock mod's target lock
  (a soft dependency), so `swing` aims spears, staffs and bombs; `get_nearby` characters carry an
  `id` to name them.
- `drop_item` MCP tool: drop an inventory item at a point, or beside a creature to feed it,
  through the PreciseDrop mod (a soft dependency) and the game's own drop; reports whether the
  creature eats it and is hungry.
- On-screen agent status: a top-centre line saying what the running `move_to`, `plant`,
  `swing` or `transfer_items` job is doing and, for a few seconds, why it ended. Off with
  `hud.agentStatus: false` in `valheimmcp.yml`.

### Changed
- `craft` runs while the target station's crafting window is open, and with no station given
  crafts at that window's station, instead of refusing with `gui_open`.
- `plant_capacity` and `plant` `field` without `angle` lay their rows along the existing crops on
  the parcel (and, without `x,z`, on their grid), else along the parcel's straight edges, and use
  the player yaw only as the fallback, picking the heading mod 90 closest to it.

## [0.2.2] - 2026-09-25

- Bump bepinex dep for 5.4.2351

## [0.2.1] - 2026-09-09

- Bump bepinex dependencies for Valheim 1.0 release


## [0.2.0] - 2026-06-19

### Added
- `get_log` MCP tool (and `GET /log` route): fetch recent lines from an in-memory
  log ring buffer on demand — tail the log, including on a dedicated server whose
  `LogOutput.log` isn't directly accessible. Supports incremental polling via a
  `cursor`/`since` and filtering via `contains`/`regex`. Complements the blocking
  `wait_for_log`.
- `LogWatch` now retains a bounded ring buffer of recent formatted log lines
  (configurable via `log.bufferCapacity` / `log.defaultLines` / `log.maxLines`).

## [0.1.0] - 2026-05-29

### Added
- Standalone BepInEx plugin exposing a localhost HTTP endpoint for driving
  Valheim's in-game console.
- Plain HTTP routes for scripting: `GET /health`, `GET /commands`,
  `POST /command`.
- Native in-process MCP transport (`POST /mcp`, Streamable-HTTP / JSON-RPC 2.0)
  with tools: `run_command`, `list_commands`, `health`, `render_view`.
- Off-screen camera rendering (`render_view`) returning a PNG inline, without
  touching the player's view.
- Dependency-free config at `BepInEx/config/valheimmcp.yml`, including an
  `allow`/`deny` command access-control list.

### Known limitations
- Output from commands that print asynchronously (coroutines, e.g. screenshot
  capture) is not captured — only output printed synchronously during the call.

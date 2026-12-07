# ValheimMCP

Let an AI assistant play Valheim with you. With this mod, an assistant like Claude Code can see your game and do things in it while you watch: walk you to the nearest portal, ping where an ore vein is, plant a whole field, move a cart's load into the right chests, craft, build from a plan, or check why your fermenter says "Exposed".

The assistant talks to the game through MCP, the standard way AI tools use outside tools. The mod runs only on your machine and nothing goes on the server. Everything the assistant does goes through the game's normal rules: it uses your items, stamina and tools like you would.

The rest of this README is the reference for the assistant and for developers: every tool and what it returns.

## ⚠️ Security

This mod opens an **unauthenticated** HTTP endpoint that runs **arbitrary Valheim
console commands** (including anything `devcommands` unlocks). There is no token, no
password, no per-request check beyond the optional allow/deny list below.

- It binds **IPv4 loopback (`127.0.0.1`) only** by default, so it is not reachable
  from other machines. Treat any change to `server.host` as exposing full console
  control to whoever can reach that address — don't bind it to `0.0.0.0` or a LAN IP.
- A request that carries an `Origin` header other than `http://127.0.0.1:<port>` or
  `http://localhost:<port>` is rejected with 403, so a web page you visit cannot drive the game.
  A request whose `Host` header is not `127.0.0.1:<port>`, `localhost:<port>` or the configured
  `host:port` is also rejected with 403, which blocks DNS rebinding.
- Any process on your own machine can still drive the game while the listener is up.
  If that matters to you, lock it down with the `commands.allow` / `commands.deny`
  list (see [Config](#config)) so only the commands you intend can run.
- This is a development/automation tool. Don't run it on a shared or public host.

## Compatibility

Built and tested against **Valheim** (BepInEx pack
`denikson-BepInExPack_Valheim-5.4.2350`, BepInEx 5.4.x). It only depends on
Valheim's own `Console`/`Terminal`, so it should be resilient across game patches,
but it is not tied to any specific game build.

## Design

- Ships into `BepInEx/plugins/ValheimMCP/` (loaded once, **not** hot-reloaded), so the
  listener stays up across F6 reloads of the mods you're iterating on and never fights
  for its port.
- A background `HttpListener` thread accepts requests and marshals each onto Unity's
  main thread (`MainThreadDispatcher`) before touching any Valheim API.
- Console output is captured with a Harmony postfix on `Terminal.AddString` while a
  command runs — no private-field reflection.
- Zero dependency on any other mod: it drives Valheim's `Console`/`Terminal`, which
  already has every registered command.

## Routes

| Method | Path        | Body / Query              | Returns |
|--------|-------------|---------------------------|---------|
| POST   | `/mcp`      | JSON-RPC 2.0 (MCP)        | MCP response (`application/json`) |
| GET    | `/health`   | —                         | `{ok, inGame}` |
| GET    | `/commands` | —                         | `{ok, commands:[{name,description}]}` |
| POST   | `/command`  | raw command line, or `?text=` | `{ok, ran, output:[...], error?}` |
| GET    | `/log`      | `?since=` `?maxLines=` `?contains=` `?regex=` | `{ok, cursor, matching, dropped, lines:[...]}` |
| GET    | `/icon`     | `?item=<prefab>`          | the item's inventory icon (`image/png`); 404 unknown item, 503 not in game |
| GET    | `/sse`      | —                         | `501 Not Implemented` (no SSE transport) |

The plain `/health`, `/commands`, `/command` routes are for `curl`/scripting.
`/mcp` speaks the protocol Claude Code consumes.

## MCP (native, no bridge)

The plugin implements the MCP Streamable-HTTP transport (JSON-RPC 2.0) directly,
with no external dependencies — a hand-rolled JSON parser/writer and stateless
`application/json` responses (no SSE). Tools:

- `run_command(text)` — run a console command, return captured output.
- `list_commands()` — all registered console commands.
- `health()` — is a world loaded.
- `render_view(x, z, [y, yaw, pitch, dist, size])` — render the location with an
  **independent off-screen camera** (never touches the player's view) and return
  the PNG inline. The off-screen camera is named `valheimmcp_render_cam`, so a mod
  that can draw debug overlays into a named camera can target it to render those
  overlays into *only* this view, leaving the player's screen untouched.
- `wait_for_log(pattern, [regex, timeoutMs])` — block until a log line matches,
  then return it (streams observed lines as progress when the client sends a
  progressToken). For waiting on an async event (e.g. a mod hot-reload finishing).
- `get_log([since, maxLines, contains, regex])` — tail recent log lines from an
  in-memory ring buffer (the MCP server, the game, and every other mod), returning
  immediately. Omit `since` for the latest lines; pass back the `cursor` from the
  result header to poll only what's new. Filter with `contains`/`regex`. Lets you
  read logs even on a dedicated server whose `LogOutput.log` isn't reachable.
- `plant(piece, mode, ...)` — plant crops or saplings in a `grid` (rows × cols from a
  first point, rows along compass heading `angle`), a `fill` (N plants inside a circle)
  or explicit `points`. Spacing defaults to the piece's minimum growing distance
  (`Plant.m_growRadius` + its collider); every point is pre-checked against the same
  rules the game uses to decide whether a plant grows (cultivated ground, biome, ward,
  roof, obstacles, crowding a healthy neighbour). Placement then goes through the
  game's own build path, so seeds, stamina, tool durability and Farming skill behave as
  if placed by hand. `dryRun: true` returns the layout and per-point verdicts without
  moving. `get_nearby` accepts `name` (e.g. `sapling_`) and reports `plantStatus` for
  plants, which is the way to confirm the result. Modes `field`, `circle` and `square` plant
  on the `plant_capacity` lattice below, the first `min(count or 300, seeds)` points that pass
  the checks along a square spiral out of the anchor (a compact block around it, walked in
  serpentine rows), so repeated calls with the same anchor grow the block outward.
  Every per-point result carries the ground `y` and `slope` (the ground normal's y).
  `preview: true` (only with `dryRun: true`, else `bad_args`) also shows a local ghost of the
  piece at each point that would be planted, made like the [Plan preview](#plan-preview) ghosts
  and replacing whatever preview is shown; its cap is `min(count or seeds, seeds, 2000)` instead
  of 300, and the reply adds `preview: {shown, capped}`.
- `plant_capacity(kind, [shape, size, x, z, angle])` — how many plants of each carried crop
  (`kind: crops`, needs cultivated ground) or sapling (`trees`) seed fit in an area, without
  planting or moving: one row per piece with `seeds` carried and `capacity`. The lattice is
  anchored at `x,z` (default: the player), rows along compass `angle` (default: player yaw; for
  `field`, see below), spacing the piece's growing distance + 0.01 m, and keeps points whose
  ground normal y is at least 0.8 and that pass `plant`'s checks. `field` (default for crops) is the cultivated
  ground 4-connected to the anchor within 25 m, never stepping more than 0.3 m between
  neighbours or across a construction (fence, wall, beam), so it stops at raised walls and at
  dividers built on cultivated ground; `circle` (default for trees) and `square` take
  `size` (diameter / side, 1..60 m). A `field` without `angle` takes its rows from the existing
  crops on the parcel (the heading to each crop's nearest neighbour; with no `x,z` the returned
  `center` also moves onto their grid, so the new lattice continues it), else from the parcel's
  straight edges (a round or blob parcel has none), else from the player yaw; of the four
  equivalent headings (mod 90), the one closest to the yaw. Pass the returned `center` and
  `angle` to `plant` to plant on the same lattice.
- `get_nearby([radius, name, kinds])` — entities around the player, nearest first. Every entry
  carries an `id` (the handle `interact`, `harvest` and the piece tools take) and, when the
  object has one, `hover`: the text the game shows under the crosshair. Buildable pieces add
  `healthRatio`; smelters and kilns, fermenters, beehives, cooking stations, fires and portals
  add `station` with their queue, fuel, status, slots or tag. A death's tombstone comes as kind
  `tombstones` with `owner`, `yours` and `items`; `interact` on its id recovers it.
  `loadedRadius` is how far every object is loaded: the game only instantiates the zones near
  the player, so an empty answer past it does not mean the thing is not there.
- `harvest([x, z, radius, name, ids, max, timeoutMs])` — walk to every ready pickable in an
  area (grown crops, berries, mushrooms, flax, stones and branches), nearest next, and press
  Use on it (`Pickable.Interact`), so the drop, auto-pickup and skill gain are the game's own.
  Returns one result per pickable (`picked`, `already_picked`, `unreachable`...).
- `feed_station(id | x, y, z, [item, fuel, amount])`, `collect_station(id | x, y, z)` — the Use
  presses a player makes on a processing station, one at a time through its own inputs:
  ore or fuel into smelters, kilns, blast furnaces, windmills, spinning wheels and refineries;
  a base into a fermenter; raw food or fuel into cooking stations and ovens; fuel into fires.
  `collect_station` empties a smelter's output, taps a ready fermenter, takes done food off a
  cooking station and extracts honey or sap. Each press waits until the station's synced state
  shows it, so a full queue stops it where the game would. From interaction reach only.
- `load_station(item)` — load one material into the station input under the crosshair (what
  Use would hit; a smelter-type station's ore or fuel input, the fuel input of a stone oven or frost
  foundry, or a refillable fire): fills what that input can still take, first from the player's inventory, then
  from the nearest accessible containers within 60 m (pulled to the player as `transfer_items`
  does, without the reach limit), fed one confirmed press at a time as `feed_station`. An item
  the aimed input does not take is refused with where it goes (`wrong_input` with
  `expectedInput`, or `wrong_station` with the stations that take it), never redirected.
  Returns `loaded`, `pulled` per container, `leftover` and a short `message`.
- `load_options()` — what `load_station` can load into the station input under the crosshair,
  resolved as `load_station` resolves it (same hover object, same reach). Returns
  `{ok, station: {prefab, name, input} | null, items: [{item, name, total, room}]}`: `input` is
  `ore` or `fuel`, `item` the prefab `load_station` takes, `name` the in-game name, `total` the
  inventory plus the containers `count_items` counts, `room` how many that input still takes now
  (0 when full). `items` holds every item the input takes with `total` of at least 1: the fuel
  input's fuel item, or the ore input's conversion inputs in the station's own order. Covers
  every station `load_station` loads. `station: null` and `items: []` when the crosshair is not
  on a loadable input in reach. A main-thread read, never `busy`; it moves nothing.
- `count_items(items)` — how many of each item prefab are at hand: the player's inventory plus
  the loaded containers within 60 m the player may open (what `load_station` pulls from).
  Crafting stations carry `station` `{type:'crafting', name, level, canRepair, usable, reason}`.
  A main-thread read, never `busy`.
- `store_targets()` — one row per storable item (Material, Trophy, a raw Consumable that no recipe, cooking station or fermenter produces, or a Misc item a recipe or piece consumes, such as Barrel Hoops) in the inventory, in slot
  order, with its total and target: the nearest placed chest or barrel within 60 m the player may
  open that already holds it and has room, then the next holder; only when none holds it, the
  nearest whose label sign names the in-game name as a whole segment and has room. `target: null`
  with `reason` `no_container` or `full`. Each row also carries `room`: how many units still
  fit in its target (0 when full, `null` with no container). A main-thread read, never `busy`.
- `store_items(items | all)` — store every stack of those items (or of every storable item) into
  their targets, moved as `transfer_items` from `"player"` but within 60 m without the reach
  limit; a container that fills up or is in use passes the rest to the next candidate, and what
  none takes stays in the inventory. Returns `stored` per container, `kept` with a reason,
  `stopped` and a short `message`.
- `remove_piece(id | x, y, z, [pickup])`, `repair_piece(id | x, y, z)` — the hammer's remove and repair
  clicks on a named piece, equipping a carried hammer first. Repair is the game's own
  `Player.Repair`; removal applies `Player.RemovePiece`'s rules (removable, ward, build station
  in range, empty chest) and calls `WearNTear.Remove`, which drops the resources, and pays the
  stamina, durability and delay the click pays. From build reach (about 5 m) only.
  `pickup: true` also presses Use on each resource the removal drops as it lands within
  interact reach, for up to 1.5 s and without moving the player, and returns `picked` and
  `left` (id, distance and reason: too far, not owned yet, inventory full) for the rest.
- `craft(item | recipe, [id | x, y, z], [count, upgrade, variant, pull, multi])`, `repair_items(id | x, y, z)` — the
  crafting window without the window: the station is opened as using it does (distance, roof,
  fire), the recipe must be one the window lists there, each craft waits the window's progress
  time and then runs the window's own `InventoryGui.DoCrafting`, so requirements, station level,
  quality, bonus yield and skill gain are the game's. `upgrade: true` raises an inventory copy
  by one quality. `repair_items` clicks Repair (`RepairOneItem`) until nothing the station can
  fix is worn and refuses while the inventory window is open. `craft` also runs while the
  player has the target station's crafting window open (opened with Use); with no `id` or
  `x, y, z` it then crafts at that window's station, and the window's list refreshes as after a
  craft from it. Any other open inventory window (another station's, or the plain inventory)
  still gives `gui_open`. `pull: true` first moves what the inventory lacks for `count` crafts,
  or for as many as the stock allows, from the containers `craft_options` counts, in exact
  amounts and nearest container first, as `load_station` pulls; a full inventory ends the pulls
  and the crafts go on with what is there. The result adds `pulled: [{container, item, amount}]`
  (`[]` without pull); with `pull: true` an error body carries `pulled` too. `recipe` (a
  `craft_options` row's `recipe`, e.g. `Recipe_Bronze5`) crafts that exact recipe where several
  make the same item (`Recipe_Bronze` and `Recipe_Bronze5` both make Bronze); with `item` too,
  the recipe must make it. An unknown recipe, or one that does not make `item`, is
  `unknown_recipe`. `multi: true` is the window's Shift craft: it sets the window's own
  `m_multiCrafting` for that one `DoCrafting`, as pressing Craft with Shift held does, so one
  craft gives `m_multiCraftAmount` (5) times the recipe's amount after one
  `m_multiCraftDuration` (6 s, shorter with the station's skill) progress, and the game
  consumes the requirements and raises the skill x5. `count` is ignored (`requested: 1`);
  with `pull: true` it pulls the requirements for x5, or nothing when the stock cannot pay
  x5; short of x5 is `missing_requirements`. `multi` with `upgrade: true` is refused, as the
  window never multi-crafts an upgrade.
- `craft_options()` — the new crafts the crafting window the player opened with Use offers, with
  how many of each can be made. Returns `{ok, station: {prefab, name, level} | null,
  recipes: [{item, recipe, name, amount, craftable, multi, food}]}`: `item` is the output prefab, `recipe` the
  recipe asset name (unique per row, what `craft` takes as `recipe`), `name` the in-game
  name, `amount` the units one craft gives, `food` `{health, stamina, eitr}` (the output item's food stats, rounded) or `null` when it is
  not a food, `craftable` (at least 1) the most crafts the
  requirements the window checks there pay for, counting the inventory plus the containers
  `count_items` counts (999 when nothing is paid: a no-cost world or the cheat), `multi`
  whether the same stock pays one `craft` `multi: true` (every requirement x5; a
  one-ingredient recipe pays it from a single requirement, as the game does). The rows are
  the window's craft tab for this character at that station and its current level (known
  recipes only, no upgrade-only recipes, none above the station level, none at a station
  without a craft tab), in the window's list order. `station: null` and `recipes: []` when no
  station's crafting window is open (the plain inventory counts as none). A main-thread read,
  never `busy`.
- `build(piece, x, [y], z, [rotation, face, yaw, anchorSnap, targetSnap] | points, [face, yaw, anchorSnap, snapTolerance, noSnap, dryRun, timeoutMs])` — place
  any piece a carried hammer, hoe or cultivator offers (walls, floors, chests, stations,
  torches, level ground, cultivate...) through the same build path as `plant`: the piece is
  selected with `SetSelectedPiece` (unlocked pieces only), the rotation set in the game's
  22.5° steps, the placement ray aimed straight down onto each point and place pressed once the
  ghost is valid, so snapping, support, cost, stamina and durability are the game's. `y` picks
  the surface to build on (default the ground). `face` (compass degrees, 0 = north/+z, per
  point or as the default for all) casts the ray horizontally instead, in that direction from
  1.5 m before the point at its `y`, so signs, wall torches and item stands hang on the first
  side it hits; `rotation` still sets the yaw (a sign reads outward at `face + 180`). `dryRun`
  aims without placing and never moves the player: a point out of placement reach from where
  the player stands reports `out_of_reach`. `noSnap` places as if AltPlace were held: no snapping. The game sets
  the ghost on the ray hit by its lowest collider point (a wall's pivot ends up about 1 m
  above the hit), not by its pivot. `snapTolerance` (default 0.5 m, the game's snap radius;
  max 3) is checked twice: the ghost must land within it of the point in XZ, and the game's
  snapping may move the ghost at most that far in 3D. An explicit `snapTolerance` below 0.5
  therefore also skips, as `snapped_away`, a point the game snaps up or down (a floor on a
  slope pulled onto a neighbour's edge), even when it lands right over the point in XZ.
  Three options control placement exactly. Each can be set per point; `yaw` and `anchorSnap`
  also work as defaults for all points:
  - `yaw` (degrees, any value) replaces `rotation`'s 22.5° steps. The ghost is built at that
    yaw, so snapping, overlap, clipping, ward and no-build checks all use it, and the placed
    piece keeps the ghost's rotation.
  - `anchorSnap` (snap point index) picks which snap point of the new piece sits on the aim
    point. It is the game's manual snap point (TabLeft/TabRight). `snapTolerance` then
    measures that snap point instead of the piece's origin. An index the piece lacks returns
    `bad_anchor_snap`.
  - `targetSnap` `{id | x, y, z, index}` attaches the new piece to an existing one. `id` is the
    piece id `inspect_pieces` returns (e.g. `1592666420:24301`) and picks that exact instance,
    which matters when two pieces share a pivot; without `id`, `x, y, z` is the existing piece's
    position and the nearest piece within 0.3 m is used. `index` picks one
    of its snap points, and that point becomes the aim point in place of the point's
    `x/y/z`. It needs `anchorSnap`. The result reports `targetSnap: {id, piece, snapName, snap,
    piecePosition}` and `anchor` (where the anchor snap point landed). If the anchor ends up
    more than 0.02 m from the target snap point, the point is skipped as `target_snap_missed`.
    When no ray (down or along `face`, then horizontal toward the piece) hits within 0.5 m of
    the snap point, because other pieces enclose it, the snap point itself is the placement hit
    (normal up, on the target piece), as the game's snapping would end the ghost there;
    support, cost, ward, no-build and reach are still the game's.
    `offset` `{x, y, z}` (world metres, each within 1 m, default 0) moves the placement point
    to the snap point plus the offset, for pieces designed a centimetre or two off their
    neighbour's snap: the rays aim at that point, the enclosed fallback returns it, and the
    anchor must land on it within 0.02 m. The result then adds `offset` and `point` to
    `targetSnap`. Without `offset` nothing changes.
    With `noSnap`, no other snap point can pull the piece away. Use this to hang arches and
    beams exactly on a piece's side.
- `build` waits for stamina: when it cannot afford the next placement it rests until it can
  (bounded by `timeoutMs`) and reports the total in `staminaWaitMs`. It stops with `no_stamina`
  only if stamina does not rise for 15 s (for example when encumbered).
- `inspect_pieces([x, y, z, radius, name, limit])` — placed pieces within `radius` (default 20,
  max 50 m) of a point (default: the player), nearest first, read live from the loaded objects:
  `id`, prefab, exact `position`, `yaw` and the `rotation` quaternion, `material`, `support`
  (`WearNTear.GetSupport`, the value the game keeps for the piece), `maxSupport`, `minSupport`,
  `supportColor` and `health`/`maxHealth`. `supportColor.value` and `rgb` are the game's own
  (`GetSupportColorValue`, `Highlight`). The game's highlight is a continuous red-to-green
  gradient. `tier` names its hue: `blue` at full support, then `red`, `orange`, `yellow`,
  `green`. `snapPoints` lists each snap point's `index`, `name` and world `position` in
  `Piece.GetSnapPoints` order, the index `build`'s `anchorSnap` and `targetSnap` take.
  `supportedBy` lists the ids of the neighbours the support comes from (`["ground"]` on terrain
  or a rock or tree, `null` when the game runs no support pass for the piece).
- `predict_removal(ids)` — which placed pieces would fall if the pieces `ids` (at most 50) were
  removed, without removing anything: the support of the pieces within 40 m is recomputed with
  `predict_support`'s rule until nothing changes. Returns `wouldFall` with `round` (an upper
  bound on the game's update sweeps) and `truncated`. Dug ground is not simulated.
- `predict_support(piece, x, y, z, [yaw, exclude])` — the support a piece would get at that pose,
  computed the way `WearNTear.UpdateSupport` computes it for a newly placed piece, without
  placing or spawning anything. The piece's collider boxes come from its prefab. Touching
  terrain, a rock or a tree gives full support (`source` `terrain` or `static`). Otherwise each
  overlapping piece hands over its support minus the loss over the distance, interpolated from
  horizontal to vertical loss by the angle (`neighbours`). Two supports at least 100° apart give
  their average (`bridge`). The result is capped at `maxSupport`, and `wouldStand` is
  `support >= minSupport`. `neighbours` lists what was weighed and what each one `gives`.
  `exclude` ignores one placed piece, so `predict_support` at an existing piece's own pose with
  `exclude: <its id>` should reproduce its `support`. The pose is taken as given: predict at the
  `ghost` position a `build` dryRun reports, since snapping can move the piece.
- `build_plan([name | plan, dryRun, maxPieces, fetchMaterials, fetchRadius, snapTolerance, timeoutMs])`
  — build a whole plan file unattended, bottom-up by predicted support, through the `build` job.
  See [Blueprints](#blueprints).
- `plan_status([name, verify])` — a plan's progress: live while `build_plan` runs, else from its state
  file; without `name`, every plan in the plans directory. `verify` adds `missing` (done
  records with no piece at the recorded pose now) and `unchecked`.
- `preview_plan([name | plan, onlyRemaining, color])` — show a plan as local ghosts at each
  piece's pose, tinted by predicted support. See [Plan preview](#plan-preview).
- `clear_preview([kind])` — remove the preview ghosts (`preview_plan` or `plant` preview); with
  `kind` (`sow` | `plan`) only when the shown preview is of that kind. Returns
  `{ok, cleared, plan?, kind}`, `kind` being what was shown (`null` for nothing).
- `level_area(y, x, z [size] | x1, z1, x2, z2, [mode, tolerance, dryRun, maxOps, pickaxe, maxSwings, pickaxeOnly, protect, goals, timeoutMs])` —
  bring the terrain of a square or rectangle to height `y` with the hoe, through the `build` job, and
  a carried pickaxe where the hoe cannot cut. See
  [Terrain to a height](#terrain-to-a-height).
- `run_job(name, [confirm, maxSteps, dryRun, timeoutMs])` — run a job file phase by phase with
  `level_area`, `build_plan`, `set_sign` and `remove_piece`, stopping at a phase's `owner_before`. See
  [Jobs](#jobs).
- `job_status([name])` — a job's steps and state; without `name`, every job in the jobs directory.
- `control(action, [holdMs, direction])` — one more player input through the same
  `SetControls` hook `move_to` uses: `jump`, `crouch` (toggle), `dodge` (roll toward a direction
  relative to the look), `block` held for `holdMs`, and `attack` / `secondary` pressed, held and
  released, which draws and shoots a bow or crossbow and charges staffs. `move_to` takes
  `jump: true` to hop over a step or root when it stops making progress.
- `use_guardian_power()` — the power key (`Player.StartGuardianPower`); `get_player` now reports
  the chosen `guardianPower` and its cooldown.
- `use_portal(id | x, y, z)` — walk into a portal's opening so the game's own trigger teleports,
  then wait until the destination has loaded. Checks first that the portal is linked and the
  inventory may pass (no ore or bars).
- `get_containers([radius, name, item, items])` — every loaded container (chests, carts,
  tombstones) within `radius` (default 20, max 60 m), nearest first: `id`, prefab,
  display name, position, `inUse`, slots used/total, the text of the label `sign`
  mounted above it (or null), and its items (prefab, name, stack, quality). A base of
  full chests passes the MCP output limit even at radius 10: `item` keeps only the
  containers holding an item whose prefab or name contains that text, listing only those
  items; `items=false` leaves every items list empty.
- `transfer_items(from, to, [items, amount, mode])` — move stacks between two containers by
  `id`, optionally only some item prefabs and at most `amount` per prefab. Each
  container is taken the way opening it in game takes it: the current owner hands over
  ownership and refuses while another player has it open or pulls the cart. Both are
  locked while moving and released after. Items stack onto existing stacks first and
  keep quality, durability and crafter. When the target fills, the result lists what
  is `left`. Either side can be `"player"`, the player's own inventory; the container
  then has to be within interaction reach (about 5 m), as for opening it by hand.
  Equipped items leave the player only when named in `items`. `mode: "stackAll"` is the
  chest window's Place stacks button (player to container, only items the container
  already holds) and `mode: "takeAll"` its Take all button (container to player).
- `get_signs([radius, contains])` — every loaded sign within `radius` (default 20, max
  60 m), nearest first: `id`, position, distance, `text` as written (rich-text tags kept)
  and `textStripped`. `contains` filters on the stripped text.
- `set_sign(id | x, y, z, text)` or `set_sign(signs)` — write a sign's text through the
  game's own `Sign.SetText`, the call the sign dialog makes: the sign is claimed, its text
  and author set, and the change syncs to the server and other players and persists like a
  hand edit. `x, y, z` picks the nearest sign within 0.5 m. Text longer than the sign's
  limit (50 characters, tags included) is rejected, not truncated; the sign must be within
  60 m and not under a ward the player cannot use. Returns `old` and `new`; the batch form
  `signs: [{id | x, y, z, text}]` (at most 50) returns one result per item.
- `get_pins([name, x, z, radius])`, `add_pin(pins)`, `remove_pin(names)` — read and edit
  the local player's saved map pins through the game's own `Minimap.AddPin` /
  `RemovePin`: changes show up on the map at once and the game saves them with the
  character, so no restart and no editing of the `.fch` while playing. `add_pin` skips a
  pin with the same name and type within 1 m; `type` is the map icon (`fire`, `house`,
  `hammer`, `dot`, `portal`).
- `get_terrain(x1, z1, x2, z2 | x, z, [size])` — the terrain of a rectangle (each side at most
  64 m) per vertex, read live with the measurement `level_area` plans with: `height`, `base`
  (before player edits), `lowerLeft`/`raiseLeft` (metres before the engine's 8 m clamp) and
  `levelDownLeft`/`levelUpLeft` (what the hoe's Level ground can still move), as row-major
  arrays (index `k*nx+i`). A main-thread read.
- `get_tools()` — the uses left on every carried tool by the game's durability rules: per
  `attack`, `secondary` and `place`, `{perUse, left, note}`, plus `lowest`. A main-thread read.
- `get_threats([radius])` — hostile creatures around the player (the game's own enemy test;
  default 40 m, max 100) nearest first, `lastDamage`, `targeted` and `underAttack`. Records the
  last hit with a Harmony postfix on `Player.OnDamaged`. A main-thread read.
- `repair_status()` — for each carried item below full durability, the crafting station that
  repairs it, the level it needs, the one within use distance (`here`) and the nearest loaded
  one within 300 m (`nearest`, `levelOk`). Read-only.
- `probe_way(x, z)` — what the player's body meets walking straight to a point (at most 64 m)
  without moving: `clear`, `blocker`, `ahead` samples past it, `drops` and `water`.
- `probe_ground(points)` — where the body can stand at up to 200 points `[x, z]` or `[x, z, y]`:
  feet `y`, `slopeDeg`, `standable` and the `reason` when not.
- `ping(x, z | pin)` — the map ping every player sees, at a point or at a saved pin.
  `move_to` also takes `pin` in place of `x`/`z`.
- `find_path(x, z | pin, [y, agent, ladders, ping, waitMs])` — a walkable path from the player to
  a point over the game's own navmesh (`Pathfinding.GetPath`, the query creature AI
  runs), so it routes around walls where a straight line fails, dungeon interiors such
  as Sunken Crypts included. Returns the waypoints, the path `length`, `found` (full
  path) or `partial`, and `next`, the waypoint to head for; `ping: true` map-pings
  `next`. A partial path names its `blocker` when it ends against a mud pile, root or
  other mineable or breakable object (Sunken Crypt mud piles are solid on the navmesh). `y` defaults to the player's level inside a dungeon and to the ground height
  outside. The game builds navmesh tiles on demand, so the call retries for up to
  `waitMs` (default 5 s) over an area nobody walked recently. `move_to` takes
  `path: true` to walk the same waypoints instead of a straight line. When that path runs
  out short of the target or the player gets stuck, the job queries the navmesh again from
  where the player stands and keeps walking, up to 8 times within `timeoutMs`; it stops
  as `blocked` when the path ends at a named blocker, and as `stuck` when a replan gains
  under 1 m on the target. The result's `path.replans` counts them. On ground steeper
  than 38° a walking player slides back down (only a running player keeps footing), so
  `move_to` runs there until stamina drops to 10% and resumes once it is back to half.
- Upper floors. Built pieces are part of that navmesh (the game bakes colliders on the
  `piece` layer), so floors and stairs (`wood_stair`, `stone_stair`,
  `piece_grausten_stonestair`, `piece_dvergr_spiralstair`) bake as walkable surfaces at
  their own height wherever their slope and steps fit the Humanoid agent (0.3 m climb,
  85° slope), and a `find_path` `y` on an upper floor snaps the target to that floor
  instead of the ground below. Ladders (`wood_stepladder`, `Piece_grausten_stone_ladder`)
  are not on the navmesh (0.66 m rungs); the game climbs them with jump triggers that hop
  a player walking into them. `find_path` with `ladders: true` tries, when no direct full
  path exists, routes that walk to a ladder's foot, climb it by walking forward and
  continue from its top (or go down it); the result lists `ladders: [{name, x, y, z, up,
  waypoint}]`. `move_to` with `y` walks to that level: path mode with ladders, arriving
  only within `stopDistance` (XZ) and 1 m of the height the path ends at, and replans keep
  the level; its `path.ladders` counts the climbs. Without `y` (or `ladders`) both tools
  behave exactly as before. A `build` target out of placement reach over a built floor more
  than 1 m above the ground (the first piece surface up to 6 m under it) is built from that
  floor: the player walks there this way when the navmesh has a full path and the job's
  `timeoutMs` leaves at least 5 s for it after keeping 18 s for the straight walk it falls
  back to (15 s) and for placing (3 s); a one-point `build` therefore needs `timeoutMs` of
  about 24000 or more for it. Otherwise, and if that walk does not bring the target into
  reach, the player walks straight as before. A
  target already in reach is placed from where the player stands. A `dryRun` walks nowhere.
- `draw_route(name, points, [color, label])`, `clear_route([name])`, `list_routes()` — draw
  a named route as a line through world points on the large map and the minimap (a sea or
  land route to follow), remove one or all, and list them. Drawing a name again replaces
  that route. Routes are not pins: they are not saved and last until cleared or until the
  player leaves the world. Needs the separate
  [RouteLines](https://github.com/rkmax/valheim-route-lines) mod in `BepInEx/plugins`;
  without it ValheimMCP loads as usual and these tools return an error.
- `consume_item(item)` — eat a food or drink a mead from the inventory by prefab id, name
  token or shown name. It goes through `Humanoid.UseItem` like the inventory screen, so the
  game's limits hold: three food slots, the same food again only after half its time, no
  second mead of a kind while one is active. A refusal says how many seconds are left.
- `equip_item(item)`, `unequip_item(item)` — equip or unequip an inventory item (matched like
  `consume_item`) through the inventory screen's right-click toggle (`Humanoid.UseItem` ->
  `Player.ToggleEquipped`), so `swing` can switch between axe, pickaxe and weapon. Armour with
  an equip time is queued as the same timed action a player gets (`pending: true`).
- `interact(id | x, y, z, [part, alt, hold, item])` — press Use on an object the way the Use
  key does (`Interactable.Interact`, then the interact animation): doors, beds, chairs, levers,
  item stands, guardian stones, wards (`alt` for permissions), ladders, carts, tames,
  the vegvisir, altars, tombstones, dungeon entrances, the ship's helm. With `item` it uses an
  inventory item on the object (`Interactable.UseItem`). The object must be within the
  player's interaction reach (about 5 m), and the player not attacking or dodging; everything
  else (wards, ownership, costs) is the object's own rule. The game's center-screen messages
  come back in `messages`. Objects whose Use opens a window (signs, portal tags, chests,
  crafting stations, traders, runestones) are refused with the tool that covers them.
- `set_portal_tag(id | x, y, z, tag)` — write a portal's tag through `TeleportWorld.SetText`,
  what the tag dialog calls, from interaction reach and outside foreign wards; at most 10
  characters, as in the dialog.
- `get_resources([x, z, radius, filter])` — the resource and place pins the
  [ResourcePins](https://github.com/rkmax/valheim-resource-pins) mod keeps (ore, bushes,
  trees, crypts, camps), nearest first, around a point (default the player, radius 100,
  max 500); `filter` matches the prefab or shown name. Needs that mod in `BepInEx/plugins`;
  without it ValheimMCP loads as usual and the tool returns an error.
- `lock_target(id)`, `release_target()`, `target_state()` — lock the creature `get_nearby`
  lists under `id` so the [BallisticLock](https://github.com/rkmax/valheim-ballistic-lock)
  mod aims at it; `swing` then throws spears, shoots staffs and throws bombs at it. Bows
  need drawing, which `swing` does not do. The lock holds until `release_target`, the
  target dies or unloads, or the player presses the lock key. Needs that mod; without it
  the tools return an error.
- `drop_item(item, [amount], x, z | target)` — drop an inventory item (matched like
  `consume_item`) exactly at a point, or by a creature's `id` from `get_nearby` on the
  player's side of it inside its eat range, to feed it. The drop is the game's own, placed by
  the [PreciseDrop](https://github.com/rkmax/valheim-precise-drop) mod, so a point beyond its
  `MaxDistance` is refused and nothing is dropped. With a target the result says whether the
  creature eats that item, is hungry and so will take it. Needs that mod; without it the tool
  returns an error.
- `check_cover([x, z], [radius], [name], [wallDistance])` — why a fermenter, crafting
  station, bed, fire, smelter or beehive says it is exposed or has no roof. Replays the game's
  17 cover rays and roof sphere cast live, lists what blocks each ray, how many more rays must
  be blocked, and the world points on each side (a wall plane `wallDistance` m away) where a
  piece would block the open ones. Default target: the piece under the crosshair. For a
  windmill it measures at the propeller and adds `power` (1 - cover, the factor its grinding
  speed is multiplied by) and the live `powerOutput`.
- `safety_check()`, `safety_state()`, `safety_set([auto, route, cut])` — can ground mobs walk
  up to where the player stands; see [Safe spot](#safe-spot).

While a `move_to`, `plant`, `build`, `harvest`, `craft`, `swing` or `transfer_items` job runs, one line at the top centre
of the screen says what the agent is doing (`Agent: walking to Portal casa, 42 m`), then for
a few seconds why the job ended (`Agent: arrived`, `Agent: cancelled by you`). It uses the
game's message font but stays out of the message log. In Spanish it reads `Agente: caminando hacia ...`, `Agente: cancelado por ti`. Turn it off with `hud.agentStatus: false`.

Register it with Claude Code (game can be launched after; the connector reconnects):

```sh
claude mcp add --transport http valheim http://127.0.0.1:8731/mcp
```

### Safe spot

`safety_check` answers whether ground mobs can walk up to the player's spot, with the
game's own navmesh:

- **Agents.** Humanoid always, plus the path agent type (`BaseAI.m_pathAgentType`) of every
  non-tamed hostile within 80 m that is not flying. Each agent type has its own navmesh.
- **Reach test.** Ground points on a ring 20-40 m around the player, sampled on that agent's
  navmesh, then `Pathfinding.HavePath` from each to the player spot. The spot must be on the
  agent's navmesh within 1 m of the feet; otherwise that agent cannot stand there.
- **Navmesh tiles** build in the background, one at a time, only where something asked in
  the last 30 s. The check asks for every tile within 64 m of the player (a route can leave
  the ring) and waits up to 10 s of real time for them, paused or not; past that the answer is
  `unknown` (`navmesh_not_ready`), never `safe`. The path queries then run a few milliseconds
  per frame, so the game does not stall.
- **Verdicts.** `reachable` (red): some agent type has a path; `reachers` lists the types and
  the in-game names of nearby creatures of each. `caution` (yellow): no path, but a ranged
  hostile within 60 m has line of sight, or the nearest reachable ground within a nearby
  creature's melee range (`m_aiAttackRange`; 3 m with no creature near) is less than that
  range below the feet. `safe` (green): neither. `unknown` (grey): not on the ground,
  swimming, in a dungeon, or the navmesh is not ready.
- **Flyers** (Deathsquito, Drake, Gjall, bats, Fallen Valkyrie) are not evaluated.

Each result shows one line under the crosshair for 4 s (`SAFE`, `NO PATH - <reason>`,
`REACHABLE - <names>`, `UNKNOWN - <reason>`; in Spanish `SEGURO`, `SIN CAMINO`, `ALCANZABLE`, `DESCONOCIDO`). A `reachable` result also draws the path in the
world, from where the mobs start to the player, for 4 s; with `route` on it stays until the
next check.

With `cut` on, the mod computes where walls would close every path to the spot, for the agent
types of the last check shown (again after each new check), and draws them in the world with
the total under the check line (`WALLS 12 m`; in Spanish `MUROS 12 m`). One wall closes every agent type:

- **Model.** A 1 m grid over the 40 m disk around the spot, one node per walkable layer of each
  column (the union of the agents' navmeshes, every collider surface down the column, including
  ground under an overhang of the same rock), joined to its four neighbours when some agent's
  navmesh connects them by a path that stays within 1.5 m of the line between the two (a longer
  detour crosses other cells, which carry it). Each connection is 1 m of wall on the border
  between the two cells.
- **Sources and sink.** Mobs start at the outer edge of the disk and at the check's ring
  points. The player side is the level area joined to the spot within 1 m of the feet height.
- **Minimum cut.** The shortest set of cell borders that leaves no route in that graph (max flow,
  Dinic). Walls follow cell borders, so a diagonal run shows as steps and counts its stepped
  length. Terrain edits are not proposed: the navmesh climbs slopes up to 85 degrees.
- **Plan** (`safety_state.cutPlan`): `ok` with `segments` and `totalLength`; `already_safe`
  when the last check found no path; `no_cut` over 60 m of wall (`too_long`) or when the level
  area reaches the edge of the disk (`level_ground`); `unknown` while computing, before any
  check, after an `unknown` check, when the navmesh of any agent type of the check is not ready
  (`navmesh_not_ready`: every agent type is cut or none), or when a column has more layers than
  the graph holds (`graph_incomplete`: over 8 per column, or more surfaces than one cast reads). Navmesh queries run a
  few milliseconds per frame and the max flow on a worker thread, so the game does not stall.
- **Guard.** Before `ok`, the plan is checked against the real navmesh route from every ring point of each
  agent: if any route crosses no wall (within 2 m of the wall's height), the plan is `unknown`
  (`model_missed_path`) instead of a cut that is too small.
- **Limits.** The cut is minimal for the graph, not for the world: mobs already on the player
  side and features under 1 m are not modelled (a gap or passage narrower than a cell between
  two samples, a second navmesh region beside another in the same 1 m column with no collider
  surface of its own, layers of different agent types within 0.75 m, which share a node). Built
  walls change the navmesh; run a new check to confirm.

With `auto` on (default, `safeSpot.auto`), one check runs by itself when the player has stood
still for 2 s, at least 1.5 m above the terrain under the feet, with a hostile within 40 m or
in combat. A result other than `reachable` stays quiet when the check finds reachable ground
less than 1.5 m below the feet. The spot is not checked again until the
player moves more than 5 m away; a manual check uses up the spot too. An `unknown` result is
not shown and does not use up the spot. `safety_set` changes the toggles in memory only.

Out of the world (main menu, after logout) the three tools answer
`{ok:false, error:"not_in_game"}`, and the last check and cut plan are dropped. A check that
fails inside the mod answers `{ok:false, error:"error", message}`, shows nothing and uses up
the spot; later checks are not blocked.

### Blueprints

`build_plan` builds a plan of many pieces, as described in [docs/plan-schema.md](docs/plan-schema.md).
Plans live in `BepInEx/config/ValheimMCP/plans/<name>.json`. You can also pass one inline as
`plan`, which saves it there first. Each piece takes the fields of one `build` point (`piece`,
`x`, `y`, `z`, `yaw` or `rotation`, `noSnap`, `anchorSnap`, `targetSnap`, `face`).
`targetSnapRef: {id, index}` attaches a piece to another piece of the same plan.

Each step marks done the pieces that already stand at their pose, predicts the support of the
rest (`predict_support`) and builds the ones that would stand. Pieces touching terrain go
first, then lower `y`, then nearer the player. One `build` job builds up to 50 pieces of one
prefab, so cost, stamina, reach, ward, no-build and station rules are the game's. Before each
chunk, with `fetchMaterials` (default true), it walks to the nearest containers within
`fetchRadius` (default 30 m) that hold a missing material and takes the shortfall with
`transfer_items`. If materials are still short it stops with `out_of_materials` and `missing`,
listing items by their in-game names. A chunk's `build` job gets `build`'s default time (8 s a
piece + 15 s) and, for each piece over a built floor more than 1 m up (which the job walks onto
when it is out of reach), 30 s more for that walk, plus once 18 s for the straight walk it
falls back to and for placing, all within what is left of `timeoutMs`.

The call blocks until it stops (at most `timeoutMs`, default and max 10 minutes). Reasons
include `completed`, `stuck_support` (pieces remain, none would stand; listed in `stuck`),
`failed_pieces`, `out_of_materials`, `missing_station`, `max_pieces`, `timeout`, `cancelled`
(`cancel_actions`), `human_input`, `no_stamina` and `main_thread_timeout` (a single planning
read held the game's main thread for more than 5 s). Planning runs on the main thread about
25 ms per frame, so a large plan takes more frames instead of freezing one; planning that
outlasts `timeoutMs` stops with `timeout`. Progress is saved to
`plans/<name>.state.json` after every chunk. Calling `build_plan` again with the same name
continues from there, and pieces found standing at their pose count as done. Editing a plan
keeps the done records of pieces whose definition did not change, also when the edit renumbers
them (default ids are positions), so hoe operations are not run again. The pose includes the
game's own snapping, and a piece the game would snap further than `snapTolerance` (default
0.05 m, in 3D) fails with `snapped_away`. `dryRun` moves and places nothing. It reports what is done, the
next chunk, what stands now, what is stuck and the remaining cost against the inventory and
nearby containers. `plan_status` reports progress from another call while a plan runs.

A small plan: four floors on the ground, then a pole on each outer corner, attached to the
floor's corner snap point. Read the snap indexes from `inspect_pieces` on a placed floor and
pole; `2` and `0` below are placeholders. The floors are `noSnap`, so each one sits on the
ground at its own point: on uneven ground the game would otherwise snap `f2`, `f3` and `f4`
up or down onto a neighbour's edge, which the default `snapTolerance` (0.05 m) rejects as `snapped_away`.
For a flush deck on uneven ground, drop `noSnap` from the floors and run with
`snapTolerance: 0.5` to accept the game's snapping.

```json
{"name": "deck", "origin": {"x": 100, "y": 32.5, "z": -40},
 "pieces": [
  {"id": "f1", "piece": "wood_floor", "x": 0, "z": 0, "noSnap": true},
  {"id": "f2", "piece": "wood_floor", "x": 2, "z": 0, "noSnap": true},
  {"id": "f3", "piece": "wood_floor", "x": 0, "z": 2, "noSnap": true},
  {"id": "f4", "piece": "wood_floor", "x": 2, "z": 2, "noSnap": true},
  {"id": "p1", "piece": "wood_pole2", "anchorSnap": 0, "noSnap": true, "targetSnapRef": {"id": "f1", "index": 2}},
  {"id": "p2", "piece": "wood_pole2", "anchorSnap": 0, "noSnap": true, "targetSnapRef": {"id": "f2", "index": 2}},
  {"id": "p3", "piece": "wood_pole2", "anchorSnap": 0, "noSnap": true, "targetSnapRef": {"id": "f3", "index": 2}},
  {"id": "p4", "piece": "wood_pole2", "anchorSnap": 0, "noSnap": true, "targetSnapRef": {"id": "f4", "index": 2}}
 ]}
```

`build_plan(plan: <the object above>, dryRun: true)`, then `build_plan(name: "deck")`.

### Plan preview

`preview_plan` shows a plan in the world as ghosts at the pose each piece would take
([Pose](docs/plan-schema.md#pose)). It takes the same `name` or inline `plan` as `build_plan`
(an inline plan is saved to `plans/<plan.name>.json`). Nothing is placed and nothing is spent.
The ghosts are local objects that only this player sees, made the way the game makes its
placement ghost: no network object, no colliders, no lights, sounds or effects, and nothing
saved. A new preview replaces the old one, and `clear_preview` or leaving the world removes it.
Poses and ghosts are made on the main thread about 25 ms per frame, at most 2 minutes in all.

- `onlyRemaining` (default true) skips pieces the state file marks done and pieces already
  standing at their pose, as `build_plan` would.
- A `targetSnapRef` to a piece that is not built yet resolves from that piece's planned pose.
- Each ghost is tinted by `predict_support` against the world as it stands now: `ready` when it
  would stand, `unsupported` when it would not, usually because it rests on plan pieces not
  built yet. `color` takes one colour for all ghosts or `{ready, unsupported}`, as `#RRGGBB`, a
  Unity colour name or `none` for the plain ghost look. Defaults: `#66CCFF` and `#FFA633`.
- At most 2000 ghosts. Past that the result has `capped: true` and `notShown`.

The result counts `shown`, `ready`, `unsupported`, `skipped` (`done`, `standing`) and lists
`unresolved` pieces with a reason (`no_target_piece`, `bad_target_snap`, `no_ground`,
`target_unresolved`, `ref_cycle`).

### Terrain to a height

`level_area` levels a rectangle (sides up to 32 m) to an exact `y` with hoe placements made by
the `build` job and pickaxe swings made by the swing job, so stamina, durability, stone, the
workbench rule, ward and no-build zones are the game's. Nothing writes terrain directly.

The game's height rule (`Player.UpdatePlacementGhost`, `TerrainComp.InternalDoOperation`):

- A hoe piece is a `TerrainOp` spawned at the placement ghost's position.
- Level ground (`mud_road_v2`) only smooths (`SmoothTerrain`, radius 3, power 1). Every terrain
  vertex within 3 m moves the fraction `1 - d/3` of the way to the ghost's y. The total a vertex
  can move this way is clamped to ±1 m (`Heightmap.c_SmoothMaxDelta`).
- The ghost's y is the terrain height under the player's feet
  (`ZoneSystem.GetGroundHeight(player position)`). With AltPlace held (`build` `noSnap`) it is
  the height of the aimed terrain point instead.
- Raise ground (`raise_v2`, 2 stone, workbench in range) runs `RaiseTerrain` at the aimed point P,
  radius 2, delta 1, power 0.1. Each vertex within 2 m goes to `min(P.y + f, h + f)` with
  `f = (1 - d/2)^0.1`, and only if `P.y + f >= h`. A raise also renews the vertex's ±1 m
  smoothing range.
- A height is clamped to ±8 m from the generated terrain (`TerrainComp.ApplyToHeightmap`).
- The hoe has no lowering op. The pickaxe's primary attack spawns `digg_v3` where it hits terrain
  (`Attack.DoMeleeAttack`, `Attack.SpawnOnHitTerrain`): `RaiseTerrain` with delta -0.5, radius
  1.5, power 0.5 at the vertex nearest the hit, so every vertex within 1.5 m goes to
  `min(h, hit.y - 0.5 (1 - d/1.5)^0.5)`. A dig also renews the smoothing range.

So the hoe levels toward a height that already exists on the ground. Each op aims Level ground
with AltPlace at a point whose terrain height is `y`: a vertex within 0.4 × `tolerance` of `y`, or
the `y` crossing found by bisection between a vertex below and one above, searched within 4 m of
the area. The op pulls the ground around it toward `y`, and the flattened patch holds the next
point. Ops in one pass are at least 6.5 m apart, so one op does not move another's aim point.
After each pass the tool re-measures and repeats until every vertex of the terrain cells covering
the area is within `tolerance` (default 0.05 m).

Each vertex moves one way only in a call: ground that started below `y` is never cut, ground that
started above is never raised. The one exception is the pickaxe's overshoot (at most 0.5 m below
`y`), which the hoe lifts back once.

- Fill: ground more than 0.9 m below `y`, ground Level ground no longer lifts, or an area with no
  ground at `y` within reach is raised (`raiseOnly` and `level` only), aimed only at a vertex
  within 1.5 m that is at least 1 m below `y` and only where the raise lifts no ground that
  started above `y`. Nothing it lifts ends above `y`. Ground with no such point stops as
  `fill_overshoot` (or `raise_reversal`).
- Cut with the pickaxe (`level` and `lowerOnly`, `pickaxe` true by default, a carried pickaxe):
  a vertex the hoe cannot bring to `y` (`y` below `h - smoothDelta - 1`, read from the vertex's
  `TerrainComp`, or a stalled hoe) is dug to `y + 0.5`. A vertex whose nearest ground at or below
  `y` is more than 2 m away gets a seed dug to `y` first, since Level ground barely moves it from
  farther. The hoe then trims.
- Aiming (`Attack.GetMeleeAttackDir`, `Attack.DoMeleeAttack`, values read at run time from the
  carried pickaxe and reported in `tools.pickaxe`): with `m_attackOriginJoint` empty the swing
  starts at the feet plus `m_attackHeight` (1 m) up. With `m_maxYAngle` 0 it goes along the
  body's forward, which turns to the look yaw while standing. A sphere of `m_attackRayWidth`
  (0.2 m) is cast `m_attackRange - width` (1.6 m) every 4° from 60° up to 60° down
  (`m_attackAngle` 120, vertical sweep). The dig point is the first terrain hit
  (`m_hitPointtype` First). With `m_pickaxeSpecial`, nothing digs if another object was hit
  first. On flat ground that is 1.29 m ahead. The deepest reach is about 0.6 m below the feet,
  so a pit is dug standing in it. For each swing the tool scores stands 0.8-1.7 m from the
  worst goal vertices over 16 yaws, plus where the player stands, by running that sweep with the
  game's physics queries. It never swings where the hit is below `y`. It walks there, faces the
  yaw and swings, then re-measures. A swing that lowered nothing near the planned hit is a miss,
  and 5 in a row stop the call as `pickaxe_miss`.
- `mode`: `level` cuts and fills. `raiseOnly` works only on ground that started below `y`, plus
  trimming what it raised, and never digs. `lowerOnly` works only on ground that started above
  `y`, plus trimming what the pickaxe dug below it, and never spends stone. A hoe op still moves
  all ground within 3 m of its point toward `y`, never past it, including ground just outside the
  area. A dig lowers ground within 1.5 m of its hit, including outside the area (a pit's walls).
- Protected ground has a minimum height: `protect: [[x, z, minY], ...]` (the vertex nearest x, z:
  ground under a piece, a rim), and every vertex outside the area that started above `y` at its
  own height. A dig lowers the 8 vertices around the vertex nearest its hit
  (`TerrainComp.RaiseTerrain` after `Heightmap.WorldToVertex`), so a swing is aimed only when a
  dig at every centre within 0.05 m of its predicted hit, and at the hits of a 2° turn error,
  keeps every vertex at or above its `minY`. A pit's walls and rim stay vertical. A vertex in
  the area whose `minY` is above `y` ends at `minY` (to +0.3 m).
- A pit floor (most of the area starts more than 1 m above `y`, or `pickaxeOnly: true`) is
  finished by the pickaxe alone within 3 m of protected ground, to ±0.3 m. No Level ground op
  is placed whose smoothing would take protected ground below its `minY`. Edges and corners
  next to protected ground are reached only from the vertex next to them further in (a corner
  from its diagonal, a quarter of the dig), and only while that vertex can still be hit
  (0.2 m above `y` or higher). So on a pit floor the stand search lists every allowed swing
  and a beam search over simulated digs (`PitOrder`, off the main thread) picks the one whose
  outcome leads closest to every goal done. It plans again after each swing, and falls back to
  the greedy choice when the search finds nothing better.
  The tool aims at ±0.3 m (`floorTolerance`). In a pit floor only two or three dig centres wide,
  edges and corners can only be finished from a narrow band of heights, and a few centimetres of
  aim error decide it: such floors reach ±0.35 m, and the call may end `no_progress` with those
  vertices listed. Callers that do not need a corner pass `goals` without it.
- Game limit: a protected vertex in the area with `minY` above `y` (ground under a piece) blocks
  the dig centres next to it (any dig there lowers it by at least 0.12 m below the hit), so the
  floor vertices reached only from those centres stay near `minY` too. Next to a rim, that is
  the edge vertices beside the piece and the corners beyond them.
- `goals: [[x, z], ...]` limits the target to those vertices (the nearest vertex of each). The
  rest of the area has no target but may be lowered by digs. Default: the whole area.
- A vertex whose `y` is more than 8 m from its generated height stops as `clamp_8m`.
- A pass that does not reduce the open vertices' total deviation (the sum of `|height - y|` over
  the tolerance) stops the call as `no_progress`.

The call blocks and returns `stopped` (`completed`, `no_progress`, `max_ops`, `max_swings`,
`pickaxe_miss`, `out_of_materials`, `missing_station`, `no_stamina`, `tool_broken`,
`human_input`, `timeout`, `cancelled`...), `before` and `after` deviation stats
(`dev = height - y`: `minDev`, `maxDev`, `meanDev`, `meanAbsDev`, `maxAbsDev`, `within`), `ops`
(`level`, `raise`, `pickaxe`, `swings`, `misses`, `passes`), `reversals` (vertices moved both
ways by more than 0.1 m) and `trimReversals` (the allowed pickaxe overshoot), `tools` (radii, the
pickaxe's attack and dig values), stone before and after, and `notReached` vertices with a
reason. `dryRun` measures and lists the first hoe pass's ops (`nextPass`, with `levelTo`) and
the first swing (`nextSwing`: stand, yaw, predicted hit) without moving, swinging or placing.
`pickaxe: false` keeps the hoe-only behaviour.

The planning code (`src/ValheimMCP/TerrainPlan.cs`) has no Unity types. Its tests run it against
a heightmap with the game's `TerrainComp` math:
`dotnet run -c Release --project tests/TerrainPlanTests` (set `SEED=n` to vary the simulated walk
and aim error).

### Jobs

`run_job` runs a job, as described in [docs/job-schema.md](docs/job-schema.md): a site's
terrain steps, plans, signs and pieces to remove, phase by phase. Jobs live in
`BepInEx/config/ValheimMCP/jobs/<name>.json`; you write them by hand (or with any tool),
following the schema, with their plans. Phases run in ascending `n`. A phase's `owner_before` stops the call with
`waiting_owner` and its `message`; after doing it, call `run_job(name, confirm: true)` to mark it
done and go on. Then the phase's steps run in order with the existing tools' code:

- `level_area` with the step's arguments, and `build_plan` with the named plan. The step is done
  only when the tool returned `stopped: completed`; any other stop ends the call with the tool's
  own reason (`stopped`) and its JSON (`result`).
- `set_signs` writes each sign through `set_sign` by position. `remove_pieces` removes each
  piece through `remove_piece`, looked for at its plan state's `done[id]` pose (else the item's
  pose): same prefab within 0.1 m and 1°. A piece that is not there and not marked removed stops
  with `not_found` and the pose, never counted done.
- Signs and removes never walk. Out of reach stops with `too_far` and the `pose`; walk there
  (`move_to` with `y`) and call again.

`timeoutMs` (default and max 10 minutes) is shared by the steps: each gets what is left, and
`timeout` stops resumably. `maxSteps` caps the steps run in one call. `cancel_actions` stops the
running step's tool and the job. Progress is saved to `jobs/<name>.state.json` after every step
and item, so the next call continues where the last one stopped. An edited job keeps the
done records of the steps whose hash did not change; a `build_plan` step's hash includes its plan
file, so a changed plan runs again.

Before running, `run_job` refuses a job whose `level_area` steps overlap with opposite modes on
the same vertices (3 m spill included) unless the job carries a terrain simulation
(a `simulated` block, any reversal count: reversals are information, not a refusal). `dryRun`
runs nothing and lists the pending steps, the poses removes would look at, and the overlaps.
`job_status` reports every step with its state, the next step and the `owner_before` message waiting.

The job logic (`src/ValheimMCP/JobPlan.cs`) has no Unity types. Its tests run it against a
sample job: `dotnet run -c Release --project tests/JobPlanTests` (set
`CONFIG_DIR=<game>/BepInEx/config/ValheimMCP` to use the installed job instead of the fixture copy).

### Examples

Use `127.0.0.1`, not `localhost` — the server binds IPv4 loopback only, and
`localhost` may resolve to IPv6 `::1` first (which isn't bound). This IPv4-only
bind is intentional: it keeps the endpoint strictly local.

```sh
curl -s 127.0.0.1:8731/health
curl -s 127.0.0.1:8731/commands
curl -s -X POST 127.0.0.1:8731/command --data 'pos'
```

## Config

`BepInEx/config/valheimmcp.yml` (written with defaults on first run; parsed by the
dependency-free `MiniYaml` reader):

```yaml
server:
  host: 127.0.0.1          # loopback only — endpoint is unauthenticated
  port: 8731
  commandTimeoutMs: 15000

render:
  defaultSize: 768         # render_view size when 'size' is omitted
  minSize: 256
  maxSize: 1280

wait:
  defaultTimeoutMs: 120000 # wait_for_log timeout when 'timeoutMs' is omitted
  maxTimeoutMs: 600000
  heartbeatMs: 5000        # SSE progress heartbeat while a wait is pending

log:
  bufferCapacity: 2000     # in-memory ring of recent log lines retained for get_log
  defaultLines: 200        # get_log lines returned when 'maxLines' is omitted
  maxLines: 1000

hud:
  agentStatus: true        # top-centre line showing what a move_to/plant/swing job is doing

safeSpot:
  auto: true               # check by itself when standing still up high with enemies near (read at startup)

# Access control for run_command (and POST /command). 'deny' always wins; if
# 'allow' is non-empty, ONLY matching commands run. Match by command name;
# trailing '*' is a prefix wildcard (e.g. "spawn*").
commands:
  allow: []
  deny: []
```

## Install

1. Install [BepInExPack Valheim](https://thunderstore.io/c/valheim/p/denikson/BepInExPack_Valheim/).
2. Download `ValheimMCP-v<version>.zip` from [Releases](../../releases), then:
   - **r2modman / Thunderstore Mod Manager:** Settings > Import local mod, pick the zip.
   - **Manual:** copy `plugins/ValheimMCP/ValheimMCP.dll` from the zip into `BepInEx/plugins/ValheimMCP/` of your Valheim folder.
3. Start the game once to create `BepInEx/config/valheimmcp.yml`.
4. Tell your assistant where to find it. For Claude Code:

```sh
claude mcp add --transport http valheim http://127.0.0.1:8731/mcp
```

The assistant can only use the tools while you are in a world.

## Build

```sh
dotnet build ValheimMCP.csproj -c Release
```

Output goes straight into `BepInEx/plugins/ValheimMCP/` of the default Steam install, so close the game first. With the game running, add `-p:OutputPath=$PWD/out/` and copy the DLL later. Set `-p:ValheimDir=<path to Valheim>` if Valheim is somewhere else. `scripts/package.sh` needs bash (Linux, macOS or WSL).

## Releasing

CI can't compile this — it needs Valheim's (non-redistributable) managed
assemblies — so releases are built locally. The version lives in **one place**,
`<Version>` in `ValheimMCP.csproj`: it flows into the assembly version, the
generated `PluginInfo` constants (used by `Plugin.cs` / `McpServer.cs`), and the
packaged `manifest.json` (synced by `scripts/package.sh`). Bump it there, add a
`CHANGELOG.md` entry, then:

```sh
./scripts/package.sh                       # -> dist/ValheimMCP-<version>.zip
gh release create v<version> dist/ValheimMCP-<version>.zip --generate-notes
```

Upload the same zip to [Thunderstore](https://thunderstore.io/c/valheim/). The
GitHub Actions workflow (`.github/workflows/release.yml`) can publish the release
for you on a `v*` tag if you `git add -f` the built zip onto the tagged commit.

## Status / roadmap

- **Done:** plain HTTP routes + native in-process MCP (`/mcp`), capturing synchronous
  console output. Usable via `curl` or as Claude Code MCP tools.
- **Known limitation:** output from commands that print asynchronously (coroutines, e.g.
  screenshot capture) is not captured — only what's printed synchronously during the call.
- **Possible next:** a `GET /file` route (and/or inlining `written: <path>` contents) so
  commands that dump to disk return their payload too; typed introspection tools for
  live game state.

## More mods

Part of [NO fun mods](https://rkmax.github.io/valheim-no-fun-mods/), the index of my Valheim mods: each one removes something the game makes you suffer.

## Credits

Based on [ValheimMCP](https://github.com/myrcutio/ValheimMCP) by myrcutio (MIT). This fork keeps its HTTP/MCP server, console bridge, log capture, camera render and config, and adds the game tools: player, world, containers, building, farming, combat, jobs and the rest of the tools listed above.

## License

[MIT](LICENSE) © 2026 myrcutio, © 2026 Julian Reyes

# Job file schema

A job is a site's build, phase by phase: terrain steps, plans for `build_plan`, signs, pieces to
remove, and what the player must do by hand before a phase. `run_job` runs it and `job_status`
reports it. Jobs are JSON files written by hand or by any tool; this file is the schema.

## Location and names

- Job: `BepInEx/config/ValheimMCP/jobs/<name>.json`. The plans it names live in `plans/`
  ([plan-schema.md](plan-schema.md)).
- Names (the job and its `<job>_p<N>` plans) use letters, digits, `_`, `-` and `.`, at most 64
  characters. The job name is `<blueprint>_<hash8>`, with hash8 the first 8 hex digits of FNV-1a
  over blueprint name + site + yaw. The file's `name` must equal its file name.
- Progress: `jobs/<name>.state.json` (see [State file](#state-file)).

## Format

```json
{
  "format": "valheimmcp-job/1",
  "name": "sample-pen_1a2b3c4d",
  "blueprint": "sample-pen",
  "site": {"x": 680, "z": -1369, "y": 69.14, "yaw": 0},
  "created": "2026-11-09T20:00:00Z",
  "simulated": {"calls": 2, "reversals": 0, "errors": 0, "pickaxe": true, "vertices": 165},
  "phases": [
    {"n": 0, "title": "Level the ground and place the workbench", "steps": [
      {"id": "p0-lower-1", "kind": "level_area", "args": {"x1": 674, "z1": -1377, "x2": 682, "z2": -1369, "y": 69.14, "mode": "lowerOnly"}},
      {"id": "p0-build", "kind": "build_plan", "plan": "sample-pen_1a2b3c4d_p0"},
      {"id": "p0-raise-1", "kind": "level_area", "args": {"x1": 682, "z1": -1369, "x2": 686, "z2": -1361, "y": 69.14, "mode": "raiseOnly"}}
    ]},
    {"n": 1, "title": "Columns, floor and stairs",
     "owner_before": "Put 116 Corewood in a chest within 30 m of the site.",
     "steps": [{"id": "p1-build", "kind": "build_plan", "plan": "sample-pen_1a2b3c4d_p1"}]},
    {"n": 5, "title": "First breeders",
     "owner_before": "Drop an egg in the center of each pen (open front) and confirm.",
     "steps": [
      {"id": "p5-build", "kind": "build_plan", "plan": "sample-pen_1a2b3c4d_p5"},
      {"id": "p5-signs", "kind": "set_signs", "signs": [{"x": 678.5, "y": 83.4, "z": -1365.7, "text": "<color=#C8E89A>DROP HERE\n<size=60%>EGG"}]}
    ]},
    {"n": 6, "title": "Open the slots",
     "owner_before": "Confirm both adult animals are inside the pens.",
     "steps": [
      {"id": "p6-remove", "kind": "remove_pieces", "pieces": [
        {"plan": "sample-pen_1a2b3c4d_p5", "id": "wood_wall_half_1", "prefab": "wood_wall_half", "x": 678.5, "y": 81.6, "z": -1367.0, "yaw": 0},
        {"plan": "sample-pen_1a2b3c4d_p1", "id": "wood_floor_1x1_6", "prefab": "wood_floor_1x1", "x": 678.5, "y": 81.1, "z": -1369.5, "yaw": 0}]}
    ]}
  ]
}
```

Coordinates are world coordinates everywhere, already adapted to the site and yaw.

| Field | Type | Meaning |
|-------|------|---------|
| `format` | string | `valheimmcp-job/1`. |
| `name` | string | Job name, equal to the file name. |
| `blueprint` | string | Recipe the job was written for. |
| `site` | `{x, y, z, yaw}` | Where the recipe was placed. Informational for `run_job`. |
| `created` | string | Creation time (UTC, ISO 8601). |
| `simulated` | object | Optional. A simulation of the job's terrain steps on the site's heightmap: `calls` (level_area steps simulated), `reversals` (vertices moved down then up, or up then down, by more than 0.1 m beyond the allowed pickaxe trim), `errors` (vertices whose final error exceeds tolerance), `pickaxe` (simulated with pickaxe digging), `vertices` (vertices simulated). See [Terrain overlap](#terrain-overlap). |
| `phases` | array | Non-empty. Each: `n` (integer, unique), `title`, optional `note`, optional `owner_before` (non-empty string), `steps` (array, may be empty). |

Steps (`id` unique in the job, not starting with `owner:`):

| `kind` | Fields | Runs |
|--------|--------|------|
| `level_area` | `args`: the tool's arguments; `x1`, `z1`, `x2`, `z2`, `y` required, sides at most 32 m, `mode` `level` (default), `lowerOnly` or `raiseOnly`. | `level_area` with those arguments; its `timeoutMs` is capped by what is left of the job's. |
| `build_plan` | `plan`: a plan name; the file must exist. | `build_plan(name)` with the tool's defaults. |
| `set_signs` | `signs`: non-empty `[{x, y, z, text}]`; `x, y, z` is the sign piece's world position, `text` at most 50 characters (rich-text tags included). | `set_sign` by position (the loaded sign within 0.5 m). |
| `remove_pieces` | `pieces`: non-empty `[{plan, id, prefab, x, y, z, yaw}]`; `plan` and `id` name the piece in its plan, `x, y, z, yaw` its world pivot pose (the adapted recipe position). | `remove_piece` on the matched piece (see [Removing pieces](#removing-pieces)). |

## Order

Phases run in ascending `n`, whatever their order in the file. Inside a phase: its `owner_before`
first, then its `steps` in array order. Order the steps inside a phase like this: lowering
`level_area`, `build_plan`, raising `level_area` (raise_v2 needs the workbench built),
`set_signs`, `remove_pieces` (in recipe order: temporary walls before slot tiles).

An `owner_before` runs as a step with id `owner:<n>`: `run_job` stops with `waiting_owner` and the
message; the next `run_job` call with `confirm: true` marks it done and continues.

## Done

- `level_area` and `build_plan`: done only when the tool returned `stopped: completed`. Any other
  stop ends the call with that tool's own stop reason; the step stays pending.
- `set_signs` and `remove_pieces`: each item has its own done flag; the step is done when every
  item is.
- `run_job` never walks for `set_signs` or `remove_pieces`. An item out of reach stops with
  `too_far` and the item's pose; the agent walks there (`move_to` with `y`) and calls again.

## Removing pieces

For each item not marked removed, `run_job` takes the pose from `plans/<plan>.state.json`
`done[id]` (where `build_plan` placed or found it) when present, else the item's own pivot pose.
The piece is a loaded piece of the same prefab (case-insensitive) within 0.1 m (3D) and 1° of
yaw of that pose, the closest such one. If none matches and the job state does not mark the
item removed, the step stops with `not_found` and the pose; the item is never counted done.
Pieces further away or of another prefab are never taken.

## Terrain overlap

Two `level_area` steps conflict when their rectangles, each grown by 3 m (the hoe's spill),
intersect and one can lower where the other can raise: `lowerOnly` against `raiseOnly`, `level`
against either, `level` against `level` at a different `y`. `run_job` refuses a job with a
conflicting pair that has a step not done (`terrain_overlap`, listing the pairs) unless
the job carries a `simulated` block (the terrain sequence was simulated), whatever its
`reversals` count: reversals are reported, not refused.

## State file

`jobs/<name>.state.json`, rewritten after every step and every item (written to `.tmp`, then
moved over the old file):

```json
{
  "name": "sample-pen_1a2b3c4d",
  "jobHash": "9b1f0c7e5d3a2f10",
  "updated": "2026-11-09T21:30:00Z",
  "stopped": "waiting_owner",
  "steps": {
    "p0-lower-1": {"hash": "52c0d1e3a9b8f701", "done": true, "stopped": "completed", "detail": null},
    "owner:1": {"hash": "0e6f2a9d41c3b257", "done": false, "stopped": "waiting_owner", "detail": null},
    "p5-signs": {"hash": "77a0c1e3a9b8f702", "done": false, "stopped": "too_far", "detail": "...", "items": [true, false]}
  }
}
```

- `jobHash`: FNV-1a 64 (16 hex digits, over the UTF-16 code units as `planHash` in
  [plan-schema.md](plan-schema.md)) of the job file's text.
- Step `hash`: FNV-1a 64 of the step's canonical JSON: compact, keys in file order, numbers in
  shortest round-trip form, so formatting does not change it. A `build_plan` step hashes its
  canonical JSON, a newline and the plan file's FNV-1a hash, so a plan edited to hold other
  pieces runs again. An `owner:<n>` step hashes `{"owner_before":"<message>"}`.
- `items`: one done flag per sign or piece, in array order.
- Same `jobHash`: the state is used as is. Another `jobHash` (an edited job): the records of
  steps whose id and hash still match are kept, with their item flags; the other records and
  the job-level `stopped` are discarded.
- Delete the state file to start over.

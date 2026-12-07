# Plan file schema

A plan is a list of pieces that `build_plan` builds and `preview_plan` shows. Each piece takes
the same placement fields as one `build` point.

## Location

- File: `BepInEx/config/ValheimMCP/plans/<name>.json`. `build_plan(name)` reads it.
- Inline: `build_plan(plan: {...})` writes the object to `plans/<plan.name>.json` first,
  replacing a file with that name, then runs it as if read from the file.
- Names use letters, digits, `_`, `-` and `.`, at most 64 characters.
- Progress: `plans/<name>.state.json`, next to the plan (see [State file](#state-file)).

## Format

```json
{
  "name": "hut",
  "origin": {"x": 100, "y": 32.5, "z": -40},
  "pieces": [
    {"id": "f1", "piece": "wood_floor", "x": 0, "y": 0, "z": 0, "rotation": 0, "noSnap": true},
    {"id": "p1", "piece": "wood_pole2", "x": -1, "y": 0, "z": -1, "yaw": 0},
    {"id": "b1", "piece": "wood_beam", "anchorSnap": 0, "yaw": 0, "noSnap": true,
     "targetSnapRef": {"id": "p1", "index": 1}}
  ]
}
```

| Field | Type | Meaning |
|-------|------|---------|
| `name` | string | Plan name. Required for an inline plan. For a file, the file name is the plan's name. |
| `origin` | `{x, y, z}` | Optional. When present, every piece's `x`, `y`, `z` and `targetSnap` `x`, `y`, `z` are relative to it (a translation, no rotation). Absent: world coordinates. |
| `pieces` | array | Non-empty. |

In the example, the beam hangs its snap point 0 on the pole's snap point 1. Snap point indexes
are the ones `inspect_pieces` lists for a placed piece of that prefab.

Per piece:

| Field | Type | Meaning |
|-------|------|---------|
| `id` | string | Optional, unique in the plan. Default `#<index>` (position in `pieces`). Name pieces that others reference or that you will look up. |
| `piece` | string | Prefab name, e.g. `wood_floor`, `wood_wall`, `wood_pole2`. Must be a `Piece` the character can build with a carried tool. |
| `x`, `z` | number | Aim point, as `build` takes it. Required unless `targetSnap` or `targetSnapRef` is given. |
| `y` | number | Height of the surface the downward ray hits (the piece's base). Omit for ground height. |
| `yaw` | number | Free yaw in compass degrees. Overrides `rotation`. |
| `rotation` | number | Yaw in the game's 22.5° steps (rounded). Default 0. |
| `noSnap` | bool | Place without snapping, like holding AltPlace. Default false. |
| `anchorSnap` | integer | Snap point of the new piece pinned to the aim point (`inspect_pieces` lists indexes). |
| `targetSnap` | `{x, y, z, index}` | Attach to an existing piece in the world: `x, y, z` is that piece's position (matched within 0.3 m), `index` its snap point. Needs `anchorSnap`. |
| `targetSnapRef` | `{id, index}` | Attach to another piece of this plan, by `id`, once that piece is done; resolved at run time to where it was actually placed or found. Needs `anchorSnap`. Mutually exclusive with `targetSnap`. |
| `face` | number | Aim horizontally along this compass heading (signs, wall torches). Needs `y`. |

## Pose

`build_plan` and `preview_plan` compute each piece's expected pose the same way:

- Rotation: `Quaternion.Euler(0, yaw, 0)`, with `yaw` = `yaw` if given, else
  `round(rotation / 22.5) * 22.5`.
- Aim point: the `targetSnap`/`targetSnapRef` piece's snap point `index` in world space, else
  `(x, y, z)` (plus `origin`), with a missing `y` replaced by the ground height.
- Ray: the `build` job's placement ray at the aim point, straight down (or along `face`) from
  1.5 m before it for 3 m (the `targetSnap` rays for `targetSnap`/`targetSnapRef`). Its hit
  gives the point P and the normal N: the hit point (for `targetSnap`, the snap point itself)
  and the hit normal, with N up on terrain. When the ray hits nothing (the surface is a plan
  piece not built yet), P is the aim point and N points back along the ray.
- Position (the piece's pivot), as `Player.UpdatePlacementGhost` sets the ghost:
  - Hoe and cultivator pieces on terrain (`m_groundPiece`, `m_clipGround`, `m_clipEverything`):
    P. Without `noSnap` the game levels to the ground height under the player's feet instead of
    P's height; the pose keeps P, since the plan cannot know where the player will stand.
  - `anchorSnap` given: P minus `rotation * local`, where `local` is that snap point's
    `localPosition`.
  - Anything else: lifted off P by its colliders. The game puts the ghost at `P + 50 * N` with
    the rotation, takes the point Q of its colliders closest to P (enabled, not triggers, not
    concave meshes, after disabling those outside the placement ray mask), and moves the pivot
    to `P + (ghost - Q)`. The lowest collider point therefore rests on P: `wood_wall`'s pivot is
    about 1 m above P, `wood_floor`'s a few centimetres. Water pieces get a lift of exactly 3 m
    in y.
- Snapping, unless `noSnap`: the game's `FindClosestSnapPoints` on that position. It pairs each
  snap point of the piece (only `anchorSnap`'s, when given) with the nearest snap point within
  0.5 m among the pieces that have a collider within 10 m, and moves the piece by the closest
  pair's offset, in 3D, unless a piece of the same prefab already stands within 0.05 m of the
  moved pivot. Only pieces standing in the world when the pose is computed count; plan pieces
  not built yet and preview ghosts do not.

The `build` job measures how far the game's snapping moved each ghost, in 3D, and skips the
piece as `snapped_away` when that exceeds `snapTolerance` (as it does when the ghost lands
further than `snapTolerance` from the aim point in XZ). `build_plan` uses `snapTolerance` 0.05 m
by default, so a piece the game would snap further than that, up, down or sideways (a floor on
uneven ground pulled onto a neighbour's edge), fails with `snapped_away` rather than landing
off-plan. Use `noSnap`, coordinates read from `inspect_pieces`, or a larger `snapTolerance` to
accept the snap.

## Build order

At each step `build_plan`:

1. Marks done every pending piece that already stands at its pose: a placed piece of the same
   prefab, yaw within 1°, within 0.05 m of the pose computed with that piece itself taken out
   of the world (built, it would take the ray's hit and offer its own snap points), either
   before snapping or, for a piece within the 0.5 m snap radius of that, after the snapping
   the pieces standing now would give. The pose is taken from the ray's first hit and, when that
   misses, from its hit nearest the aim point, so a piece built later over the aim (a floor laid
   on a wall's top edge, within the ray's 1.5 m above the wall's base) does not hide the piece
   under it and get it built again on top. The loaded pieces around the plan, and the pieces
   and snap points the game's snap search would see, are read once per step. A piece is
   checked again only when the piece its `targetSnapRef` names is found done, until nothing
   changes, so `targetSnapRef` chains resolve.
2. Predicts each remaining piece's support at its pose (`PieceInspect.PredictSupport`, the
   `predict_support` tool). Pieces without `WearNTear` always stand.
3. Sorts the pieces that would stand: touching terrain or a rock first, then lower `y`, then
   nearer the player.
4. Takes the first piece's prefab and `noSnap` and builds every standing piece that shares
   them, in that order, at most 50, as one `build` job.

Steps 1 to 3 run on the game's main thread about 25 ms per frame, so a large plan spreads over
frames instead of freezing one.

It stops with `stuck_support` when pieces remain and none would stand, `failed_pieces` when
the only pieces left failed in this call, and `completed` when all are done. A piece is tried
at most once per call. The next call retries failures.

## State file

`plans/<name>.state.json`, rewritten after each chunk and at every stop (written to `.tmp`,
then moved over the old file):

```json
{
  "name": "hut",
  "planHash": "9b1f0c7e5d3a2f10",
  "updated": "2026-11-08T21:30:00Z",
  "stopped": "out_of_materials",
  "done": {
    "f1": {"x": 100, "y": 32.53, "z": -40, "yaw": 0, "how": "placed", "hash": "52c0d1e3a9b8f701"},
    "p1": {"x": 99, "y": 33.5, "z": -41, "yaw": 0, "how": "found", "hash": "0e6f2a9d41c3b257"}
  },
  "failures": {
    "b1": {"reason": "target_snap_missed", "detail": "anchor 0.031 m from the target snap point", "attempts": 1}
  }
}
```

- `done`: where each piece was actually placed (`placed`, the pose the game's placement got)
  or found standing (`found`). `targetSnapRef` resolves against these positions.
- `failures`: the last `build` result for a piece that was not placed, with `detail` when
  `build` gave one. A failure is cleared when the piece is placed or found.
- `planHash`: FNV-1a of the plan text. `hash`: FNV-1a of the piece's definition (prefab,
  `x`/`y`/`z` with `origin` applied, expected yaw, `face`, `noSnap`, `anchorSnap`, `targetSnap`,
  and for `targetSnapRef` the snap index and the target's own hash; no ids). If the plan
  changes, each done record whose `hash` matches a piece of the new plan is kept, bound to that
  piece: to the piece with the record's own id when its hash matches, else to the first piece
  in plan order with that hash that has no record yet. Matching is one to one, so a plan with
  identical pieces keeps as many records as it had, and pieces renumbered by an edit (default
  ids are positions) keep theirs. The rest of the state (unmatched done records, failures,
  `stopped`) is discarded; step 1 of the build order finds the rest in the world. Hoe and
  cultivator operations of unchanged pieces are therefore not run again. A state file without
  `hash` fields is discarded as a whole when the plan changes.
- Done pieces are not re-checked against the world: a piece removed after it was recorded stays
  done. Delete the state file to start over.
- Hoe and cultivator operations leave no `Piece`, so they are only known as done from the state
  file.

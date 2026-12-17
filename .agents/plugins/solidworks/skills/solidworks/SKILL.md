---
name: solidworks
description: >-
  Core workflow for SOLIDWORKS Connected CAD, assemblies, drawings, and DFM
  via solidworks-mcp. Use when creating, editing, inspecting, or auditing
  .SLDPRT, .SLDASM, or .SLDDRW documents.
---

# SOLIDWORKS MCP Workflow

## 1. Session Locking & Sequential Execution
- **Claim once or auto-claim**: Optionally call `sw_connect_status(lock_action="claim", task="<brief task>")` once at start, or let the first mutating tool auto-claim for this stdio session.
- **No `agent_id` spam or polling**: Do **not** pass `agent_id` on subsequent tool calls and do **not** poll `sw_connect_status(lock_action="status")`. Issue SOLIDWORKS calls strictly one at a time (single COM STA thread).
- **Respect locks & release**: If any tool returns `locked_by_other_agent=true`, **stop immediately** and report the holder to the user. Call `sw_connect_status(lock_action="release")` when finished. Never force-kill `SLDWORKS.exe`.

## 2. Tool Routing: Declarative vs. C#
- **Standard Parts (`sw_build_part_features`)**: Prefer declarative batching (`ref_plane`, `sketch_2d`/`3d`, `extrude`, `revolve`, `hole_wizard`/`hole_preset`, `fillet`, `chamfer`, `shell`, `pattern`, `mirror`, `joinery`) over sequential single-feature calls.
- **Complex Geometry / Custom Logic (`sw_execute_csharp`)**: Use `sw_execute_csharp` for custom COM/geometry loops, multi-step assembly/drawing scripts, or `>2` repetitive edits. UI suppression (`EnableGraphicsUpdate = false`) and a single `EditRebuild3()` run automatically on `swModel`. Prefer concise `SwHelper` / extension calls (`doc.ClearSel()`, `doc.Select(name, type, append, mark)`, `doc.SelectAt(type, x, y, z)`, `SwHelper.RebuildAll(doc1, doc2)`, `sm.CreateLine2D(...)`, `sm.CreatePolyline2D/Mm/In(xyPairs, closed: true)`, `swApp.OpenDocSilent(path)`, `doc.ExtrudeBoss/ExtrudeCut(...)`, `assy.AddComponent(path, x, y, z)`, `assy.AddMate/AddCoincidentMate/AddDistanceMateIn/AddDistanceMateMm/AddConcentricMate(...)`, `doc.GetParamIn/Mm`, `doc.SetParamIn/Mm/M`) over verbose 14–23-arg COM calls.
- **Inspect Before Guessing (`sw_inspect_helpers`)**: **Always call `sw_inspect_helpers(domain)` once before guessing unfamiliar `SwHelper` methods** (`domain`: `all_names`, `DocUi`, `Select`, `Sketch`, `Feature`, `Assembly`; pass `filter` or `include_summaries: true` for XML summaries).

## 3. Milestone Chaining & Large Output Spill
- **1-Call Milestone Chains**: Pass `save_after: true, capture_quad: true` on `sw_build_part_features` or `sw_execute_csharp` at design milestones to save and capture all standard views in one round-trip.
- **Scratch Spill (`>2 KB`)**: Large inspection/JSON outputs spill to `%TEMP%\sw-mcp-scratch\*.json` and return `{ spilled: true, saved_full_output_path, full_bytes, line_count, preview }`. Inspect `saved_full_output_path` with **ranged `read_file`** (`StartLine`, `EndLine`) rather than loading the entire file.

## 4. Fast Texturing, Multi-Variant Configurations & Appearances (`sw_apply_appearance`)
- **Use `sw_apply_appearance` in 1 call (including multi-target / multi-config batches via `operations`)** for textures (`texture_path` / `texture_paths`), multi-board or multi-tile sheet slicing (`board_columns`, `board_rows`), solid colors + sheen (`color_hex`, `sheen`), built-in `.p2m` presets, or in-place rotations (`rotate_delta_deg`) on highlighted selections, named `bodies`, `faces` (with optional `face_normal_filter` like `"±x"`, `"+z"`), `features`, `folder`, `all_untextured`, or `part` (`preserve_viewport: true` default). Pass `operations: [{...}, ...]` to apply multiple species/colors/face groups or populate multiple variant configurations (`Variant_1`, `Variant_2`, `Variant_3`) in a single call instead of back-to-back calls.
- **Ask for scale & selection scope**: Whenever the user provides a texture image without a real-world scale (`width_in`/`height_in` or board/tile size), ask for the scale immediately before applying. When geometry is highlighted without specifying faces vs. bodies, call `sw_apply_appearance(selection_scope="ask")` — if it returns `needs_clarification: true`, ask the user and re-call with `selection_scope: "faces"` or `"bodies"`.
- **1-to-1 permutation, seam-free BBox UV anchoring & 3D Box-Mapping grain**:
  - `vary_offsets: true` shuffles `texture_paths` and sliced tiles **without replacement** (e.g., 9 slices across 9 tiles guarantees 1-to-1 unique assignment with zero duplicates), while `align_to_body_bbox: true` (default) anchors each target's UV origin to its 3D bounding box and clamps random crop offsets to `texture_span - body_span` so mid-part wrap seams never appear on grid-offset tiles or origin-centered table tops.
  - `grain_direction: "auto_long"` aligns grain along each piece's longest 3D axis (`X`, `Y`, or `Z`), keeps near-square tiles consistent (use `grain_direction: "parquet"` only when alternating 90° checkerboard grain is requested), and automatically applies a companion `+90°` face-level material on `YZ` (`±X`) side faces of vertical (`Y`-long) stiles/legs so SOLIDWORKS Box Mapping never leaves horizontal cross-grain on side edges.
- **Multi-Variant Display Configurations (`Part -> Assembly` Workflow)**:
  1. **On the `.SLDPRT`**: Call `sw_apply_appearance` once per variant with `configuration: "Variant_1"` (or `"Default"`), `"Variant_2"`, `"Variant_3"` (`create_configuration_if_missing: true`, `link_display_states: true`, and `clear_existing: true` run automatically — enabling `LinkDisplayStatesToConfigurations` *before* creating configs, isolating shared display states, unlinking inherited materials on targeted bodies without touching other display states or non-target frame bodies, and deriving a distinct permutation seed from each configuration name when `seed` is omitted).
  2. **On the `.SLDASM`**: Call `sw_manage_assembly_components(action="set_configuration", placements=[{component_name: "door-1", referenced_configuration: "Variant_1"}, {component_name: "door-2", referenced_configuration: "Variant_2"}, {component_name: "door-3", referenced_configuration: "Variant_3"}])` (or pass `referenced_configuration` during `insert` / `pose_and_mate_batch`), which updates **both** `IComponent2.ReferencedConfiguration` and `ReferencedDisplayState2` to each configuration's linked display state.
- **Regenerate on mid-part seams**: When custom wood/stone/tile textures are needed (or `seam_warnings` reports `texture_span < target_span` with `allow_tiling: false`), generate a flat, orthographic, evenly-lit, shadowless texture (`>= target_span`) via `image-generator` and re-apply.

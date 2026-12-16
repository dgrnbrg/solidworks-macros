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
- **Complex Geometry / Custom Logic (`sw_execute_csharp`)**: Use `sw_execute_csharp` for custom COM/geometry loops, multi-step assembly/drawing scripts, or `>2` repetitive edits. UI suppression (`EnableGraphicsUpdate = false`) and a single `EditRebuild3()` run automatically.
- **Inspect Before Guessing (`sw_inspect_helpers`)**: **Always call `sw_inspect_helpers(domain)` once before guessing unfamiliar `SwHelper` methods** (`domain`: `all_names`, `DocUi`, `Select`, `Sketch`, `Feature`, `Assembly`).

## 3. Milestone Chaining & Large Output Spill
- **1-Call Milestone Chains**: Pass `save_after: true, capture_quad: true` on `sw_build_part_features` or `sw_execute_csharp` at design milestones to save and capture all standard views in one round-trip.
- **Scratch Spill (`>2 KB`)**: Large inspection/JSON outputs spill to `%TEMP%\sw-mcp-scratch\*.json` and return `{ spilled: true, saved_full_output_path, full_bytes, line_count, preview }`. Inspect `saved_full_output_path` with **ranged `read_file`** (`StartLine`, `EndLine`) rather than loading the entire file.

## 4. Fast Texturing & Appearances (`sw_apply_appearance`)
- **Use `sw_apply_appearance` in 1 call** for textures, solid colors + sheen (`color_hex`, `sheen`), built-in `.p2m` presets, or in-place texture rotations (`rotate_delta_deg`) on highlighted selections, named bodies, features, or folders (`preserve_viewport: true` by default).
- **Ask for scale ASAP**: Whenever the user provides a texture image without a real-world scale (`width_in`/`height_in` or board width), ask for the scale immediately before applying.
- **Ask faces vs. bodies on highlighted selections**: When the user highlights geometry without specifying faces vs. bodies, call `sw_apply_appearance(selection_scope="ask")` — if it returns `needs_clarification: true` (`faces_selected_confirm_scope`), ask the user (their selection stays intact) and re-call with `selection_scope: "faces"` or `"bodies"`.
- **Wood grain & non-repetitive variation**: Keep `grain_direction: "auto_long"` (aligns grain along each piece's longest axis unless told otherwise) and `vary_offsets: true` (varies crop offsets/slices so repeated parts never look identical). Use `board_columns` to auto-slice multi-board sheets into seam-free board crops.
- **Regenerate on mid-part seams**: When custom wood/stone/flooring textures are needed (or when `sw_apply_appearance` returns `seam_warnings` with `allow_tiling: false`), generate a flat, orthographic, evenly-lit, shadowless texture (long enough to avoid mid-part seams) via `image-generator` and re-apply.

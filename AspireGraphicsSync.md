# Aspire Graphics Sync & Multi-Panel Bubinga Retexturing

Automated pipeline for importing **Vectric Aspire** binary `.stl` carved onlays into SOLIDWORKS as aligned **Graphics Bodies** (`MeshFeatureContainer` / `MeshBodyFeature`), inspecting exact `IFeature.GetBox` bounding boxes, chopping multi-board **Bubinga** texture sheets into individual staves, compositing multi-board glue-up panels, and applying grain-oriented Bubinga appearances across both carved meshes and solid Bubinga components (without altering other wood species).

---

## Key Files

| File | Purpose |
| :--- | :--- |
| [scripts/AspireGraphicsSyncEngine.cs](scripts/AspireGraphicsSyncEngine.cs) | C# 5 engine (`BinaryStlProcessor`, `GraphicsBoundingBoxInspector`, `BubingaPanelChopper`, `AspireGraphicsSyncEngine`). |
| [scripts/heather_bookcase_graphics.json](scripts/heather_bookcase_graphics.json) | Zone alignment targets, recessed/mirrored rules, texture sheets, and solid Bubinga component mappings. |
| [scripts/Sync-BookcaseAspireGraphics.ps1](scripts/Sync-BookcaseAspireGraphics.ps1) | PowerShell CLI for running inspect, dry-run, selective/full STL sync, and fast retexturing. |
| [Sync-HeatherBookcaseGraphics.bat](Sync-HeatherBookcaseGraphics.bat) | Double-click / CMD wrapper around `Sync-BookcaseAspireGraphics.ps1`. |
| [.agents/skills/aspire-graphics-sync/SKILL.md](.agents/skills/aspire-graphics-sync/SKILL.md) | Antigravity workspace skill teaching future agent conversations how to run, retexture, and add new onlays. |

---

## Command-Line Quick Reference

Run from the repository root with `heather bookcase.SLDPRT` open in SOLIDWORKS Connected (same Windows desktop session):

```powershell
# 1. Inspect bounding boxes of all Graphics Bodies and export-folder .stl files (read-only)
.\scripts\Sync-BookcaseAspireGraphics.ps1 -InspectOnly
# Optional: also create/update the 3D reference sketch 'Graphics_BoundingBoxes_Ref'
.\scripts\Sync-BookcaseAspireGraphics.ps1 -InspectOnly -CreateRefSketch

# 2. Dry-run: compute live B-Rep datums and expected aligned bounding boxes without modifying SOLIDWORKS
.\scripts\Sync-BookcaseAspireGraphics.ps1 -DryRun

# 3. Fast retexture / re-roll random Bubinga staves across all mesh & solid Bubinga components (< 3s, no STL re-import)
.\scripts\Sync-BookcaseAspireGraphics.ps1 -RetextureOnly -NoSave

# 4. Reproducible random re-roll with an explicit seed
.\scripts\Sync-BookcaseAspireGraphics.ps1 -RetextureOnly -RandomSeed 42 -NoSave

# 5. Switch back to the original single Bubinga texture (bubinga-1000x500-1.jpg)
.\scripts\Sync-BookcaseAspireGraphics.ps1 -RetextureOnly -TextureMode legacy_single -NoSave

# 6. Sync only one updated or newly added onlay zone without re-importing the others
.\scripts\Sync-BookcaseAspireGraphics.ps1 -OnlyZone "Aspire - Door" -NoSave

# 7. Full sync of all 5 STL zones + textures (omit -NoSave to auto-backup & save)
.\scripts\Sync-BookcaseAspireGraphics.ps1 -NoSave
```

> **Tip (`-NoSave`):** `heather bookcase.SLDPRT` contains ~9M+ mesh triangles (>1.2 GB on OneDrive), so saving takes several minutes. Pass `-NoSave` during iteration, visually inspect the viewport in SOLIDWORKS, and save manually when satisfied.

### CLI Parameters

| Parameter | Description |
| :--- | :--- |
| `-InspectOnly` | Read-only bounding box report of SOLIDWORKS Graphics Bodies (`IFeature.GetBox`) and raw `.stl` files. |
| `-CreateRefSketch` | With `-InspectOnly`, draws/updates `Graphics_BoundingBoxes_Ref` 3D construction sketch. |
| `-DryRun` | Computes B-Rep datums and expected aligned bounds without modifying SOLIDWORKS. |
| `-RetextureOnly` | Skips STL re-import; re-chops/re-composes Bubinga textures and reapplies appearances to existing mesh & solid Bubinga bodies. |
| `-TextureMode` | Overrides `texture.mode` (`panel_strips` or `legacy_single`). |
| `-RandomSeed` | Optional integer seed for reproducible random board assignment (`-1` = random each run). |
| `-OnlyZone` | Comma-separated `container_name` or `file_name` list to sync/retexture selectively (e.g. `"Aspire - Door,door.stl"`). |
| `-NoSave` | Leaves the open `.SLDPRT` unsaved after running. |
| `-ConfigPath` / `-PartPath` / `-ExportDir` | Override the default JSON config, target `.SLDPRT`, or `.stl` export directory. |
| `-JsonOut` | Optional path to write the full JSON `SyncRunReport`. |

---

## Configuration Guide (`scripts/heather_bookcase_graphics.json`)

### 1. Adding Additional Onlays (`zones[]`)

Each entry in `zones[]` maps one binary `.stl` in `export_dir` to a named `MeshFeatureContainer` in SOLIDWORKS:

```json
{
  "file_name": "my_new_onlay.stl",
  "container_name": "Aspire - My New Onlay",
  "alignment_mode": "front_face_frame",
  "grain_mode": "auto",
  "targets": {
    "left_body": "face frame stiles[1]",
    "right_body": "stile extensions 1[1]",
    "bottom_body": "face frame rails[1]",
    "plane_body": "face frame stiles[1]"
  }
}
```

Supported `alignment_mode` values:
* **`front_face_frame`**: Aligns raw STL `+X/+Y` to `left_body.X_min` / `bottom_body.Y_min` and places the STL back (`MinZ`) flush on `plane_body.Z_max`. Optional `recessed_regions[]` push specific `(X, Y)` bounding regions back onto recessed panels (`split cover panels[1..2]`).
* **`angled_corner_face`**: Computes the exact orthonormal basis `(T, U, N)` from the outward planar faces of `left_stile` and `right_stile` and places the STL flush on that angled plane.
* **`stair_edge_stile`**: Rotates `-90°` around `+Y` onto `stile_body.X_min`, centered in `Z`, and centers/aligns Y-islands (`expected_islands_when_oversized`) to bottom, `shelf_center_body`, and top.
* **`rear_fence_top`**: Centers along `X` between `left_flush_body` and `right_butt_body`, seats `MinY` on `base_body.Y_max`, and centers in `Z`. Set `"mirror_back_plane": true` to duplicate the relief back-to-back on its flat back plane with flipped winding.

Supported `grain_mode` values:
* `"auto"` — Vertical if `SpanY > vertical_aspect_ratio_threshold * horizSpan` (handles angled corner faces via `hypot(dx, dz)`).
* `"horizontal"` / `"vertical"` — Forces horizontal or vertical wood grain across the container.
* `"primary_axis"` — Computes each sub-body's 2D XY PCA primary axis from the source `.stl` triangles (used on `Aspire - Door` for curved S-rail carvings).

Unmapped `.stl` files in `export_dir` are flagged as `NEEDS_AGENT_REVIEW` unless listed in `ignored_files[]`.

---

### 2. Multi-Panel Texture Sheets & Legacy Fallback (`texture`)

* **`mode`**: `"panel_strips"` (default) or `"legacy_single"` (reverts to `legacy_texture_path` / `bubinga-1000x500-1.jpg`).
* **`panel_output_dir`**: Persistent folder on disk (`D:\cad files\heather bookcase exports\bubinga_panels`) where chopped `_vert.jpg`, `_horiz.jpg`, and cache-busted `glueup_<slug>_<stamp>.jpg` files are stored. **Never** use `%TEMP%` because SOLIDWORKS links external texture `.jpg` files on reopen.
* **`glue_up_luma_min`** (`56.0`), **`glue_up_luma_max`** (`96.0`), **`max_glue_up_col_spread`** (`35.0`), **`max_glue_up_luma_spread`** (`15.0`), **`max_glue_up_tone_distance`** (`24.0`), **`glue_up_tone_harmonize`** (`0.40`): Restricts glue-ups to uniform Bubinga heartwood boards from the same tone cluster with subtle flitch harmonization.
* **`panel_sheets[]`**:
  * `file_name`: Sheet image inside `export_dir` (or absolute path).
  * `dpi_px_per_in`, `min_width_in`, `max_width_in`: Real-world scaling bounds (`4.0"–6.0"` for full boards; `1.9"–6.0"` on `bubinga panels texture long 3.jpg` so narrow `2"` rails/stiles also get unstretched full-length strips).
  * `x_ranges` / `y_range`: Seam-inset pixel crop bounds (if `x_ranges` is omitted, `DetectPanelRangesAuto` detects vertical glue seams automatically).

---

### 3. Solid Bubinga Components & Glue-Ups (`solid_bubinga`)

* **`glue_up_bodies[]`**: Composites `panel_count` (`2` or `3`) distinct full-width boards side-by-side with subtle glue seams and no artificial butt-joint wraps:
  * `"xz_horizontal_x"` — `table top` (`74.99" × 14.00"` along `X`, glued across `Z`).
  * `"yz_vertical_y"` — `left cover panel` (`47.71" × 14.00"` along `Y`, glued across `Z`).
  * `"xy_horizontal"` — `split cover panels[1]`, `split cover panels[2]` (top frame filler behind upper flowers).
  * `"xy_primary_axis"` — `door panel horizontal top`, `door bottom rail`, `door middle rail Combine` (aligned along 2D XY PCA primary axis).
* **`single_bodies[]`**: 21 solid Bubinga rails/stiles (`"grain": "horizontal"` or `"vertical"`). Length-matched staves from `bubinga panels texture long 3.jpg` are automatically chosen for long rails/stiles (`> 25.5"`).
* **`cleanup_features[]`**: Creating features whose inherited feature/face appearances are stripped before applying body-level Bubinga appearances (while keeping `PartDocRoot` and all Mahogany, Maple, and Shiplap appearances intact).

---

## Using in Future Agent Conversations

Because the workspace includes [.agents/skills/aspire-graphics-sync/SKILL.md](.agents/skills/aspire-graphics-sync/SKILL.md), you can simply ask in natural language:
* *"Re-roll the random Bubinga panel textures on the bookcase (don't save)."*
* *"Revert the bookcase back to the legacy single Bubinga texture."*
* *"I exported `new_panel_onlay.stl` to `D:\cad files\heather bookcase exports` — align it onto `carcass verticals 1[1]` and texture it."*
* *"Add `bubinga panels texture 4.jpg` to the texture pool and retexture."*

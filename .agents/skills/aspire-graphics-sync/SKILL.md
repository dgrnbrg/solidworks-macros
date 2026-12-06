---
name: aspire-graphics-sync
description: >-
  Workflow for syncing Vectric Aspire .stl carved onlays into SOLIDWORKS Connected
  as aligned Graphics Bodies, adding new onlay zones or recessed/mirrored regions,
  chopping multi-board Bubinga texture sheets, compositing glue-up panels, and
  retexturing Bubinga mesh and solid components without touching other species.
  Use when the user asks to import/align/re-sync Aspire STLs, add new carved
  onlays, inspect Graphics Body bounding boxes, re-roll or switch Bubinga
  textures, or modify heather_bookcase_graphics.json / AspireGraphicsSyncEngine.cs.
---

# Aspire Graphics Sync & Retexture Skill

Automates Vectric Aspire `.stl` Graphics Body import, live B-Rep datum alignment, `IFeature.GetBox` bounding-box inspection, multi-panel Bubinga texture chopping/glue-ups, and species-safe retexturing on `heather bookcase.SLDPRT`.

## Key Files

- Engine: [scripts/AspireGraphicsSyncEngine.cs](../../../scripts/AspireGraphicsSyncEngine.cs) (**strict C# 5** for Windows PowerShell 5.1 `Add-Type`)
- Config: [scripts/heather_bookcase_graphics.json](../../../scripts/heather_bookcase_graphics.json)
- PowerShell CLI: [scripts/Sync-BookcaseAspireGraphics.ps1](../../../scripts/Sync-BookcaseAspireGraphics.ps1)
- User Docs: [AspireGraphicsSync.md](../../../AspireGraphicsSync.md)

---

## Mandatory Execution & Safety Rules

1. **In-Process Execution via `sw_execute_csharp`**:
   - From an agent session, `Marshal.GetActiveObject("SldWorks.Application")` in an isolated `run_command` shell hits `MK_E_UNAVAILABLE`. Always invoke `AspireGraphicsSyncEngine.RunFromJson` in-process via `sw_execute_csharp` (sequentially — never run parallel `sw_*` tool calls, and always claim/release the lock with `sw_connect_status`):
     ```csharp
     string cfgJson = System.IO.File.ReadAllText(@"c:\Users\dsg12\OneDrive\Documents\solidworks macros\scripts\heather_bookcase_graphics.json");
     string csSrc = System.IO.File.ReadAllText(@"c:\Users\dsg12\OneDrive\Documents\solidworks macros\scripts\AspireGraphicsSyncEngine.cs");
     var prov = new Microsoft.CSharp.CSharpCodeProvider();
     var cp = new System.CodeDom.Compiler.CompilerParameters();
     cp.GenerateInMemory = true;
     cp.ReferencedAssemblies.Add(typeof(SolidWorks.Interop.sldworks.ISldWorks).Assembly.Location);
     cp.ReferencedAssemblies.Add(typeof(SolidWorks.Interop.swconst.swDocumentTypes_e).Assembly.Location);
     cp.ReferencedAssemblies.Add(typeof(System.Web.Script.Serialization.JavaScriptSerializer).Assembly.Location);
     cp.ReferencedAssemblies.Add(typeof(System.Drawing.Bitmap).Assembly.Location);
     cp.ReferencedAssemblies.Add("System.dll");
     cp.ReferencedAssemblies.Add("System.Core.dll");
     var cr = prov.CompileAssemblyFromSource(cp, csSrc);
     // Invoke RunFromJson(swApp, cfgJson, "", "", inspectOnly, dryRun, createRefSketch, saveAfter, onlyZone, retextureOnly, textureModeOverride, randomSeedOverride)
     ```
   - `log` in `sw_execute_csharp` is `Action<string>` (`log(resJson);`, not `AppendLine`).
2. **Never Save Dense-Mesh `.SLDPRT` Automatically (`saveAfter: false`)**:
   - `heather bookcase.SLDPRT` (~9M triangles, >1.2 GB on OneDrive) takes 6–7 minutes to save, exceeding the `3m0s` MCP timeout. Always pass `saveAfter: false` unless explicitly instructed otherwise, and let the user inspect and save in SOLIDWORKS.
3. **Strict C# 5 in `AspireGraphicsSyncEngine.cs`**:
   - PowerShell 5.1 `Add-Type` compiles with `.NET Framework 4.x` `csc.exe` (C# 5). Never use `$"..."`, `?.`, `nameof(...)`, inline `out var`, or `is Type var` pattern matching.

---

## Adding a New Carved Onlay (`.stl`)

1. **Inspect Raw STL & Target Solid B-Rep**:
   - Scan raw STL bounds & Y-islands with `BinaryStlProcessor.ScanStl(path, 1.0)` (fast binary read; **never** iterate `IGraphicsBody.GetFacets()` over COM, which times out on dense meshes).
   - Inspect target solid bodies via `IBody2.GetBodyBox()` and `IFace2.Normal` in `sw_execute_csharp`.
   - Use `IFeature.GetBox(ref boxObj)` on `MeshFeatureContainer` / `MeshBodyFeature` for SOLIDWORKS Graphics Body bounding boxes.
2. **Add Zone to `heather_bookcase_graphics.json`**:
   - Pick `alignment_mode`:
     - `front_face_frame`: aligns `(MinX, MinY)` to `left_body.X_min` / `bottom_body.Y_min` and `MinZ` to `plane_body.Z_max`; supports `recessed_regions[]` (`panel_body`, `left_clearance_body`, `right_clearance_body`, `above_rail_body`) for floating medallions/flowers.
     - `angled_corner_face`: computes orthonormal `(T, U, N)` from `left_stile` / `right_stile` outward planar faces.
     - `stair_edge_stile`: rotates `-90°` around `+Y` onto `stile_body.X_min`, centered in `Z`, with 3-island Y placement.
     - `rear_fence_top`: centers in `X` between `left_flush_body` and `right_butt_body`, seats `MinY` on `base_body.Y_max`; supports `"mirror_back_plane": true` (flips `v1/v2` winding).
   - Or add a new `alignment_mode` case in `AspireGraphicsSyncEngine.BuildZonePlan`.
   - Choose `grain_mode`: `"auto"`, `"horizontal"`, `"vertical"`, or `"primary_axis"` (2D XY PCA from `.stl` triangles for curved rails/carvings).
3. **Sync Selectively & Visually Verify**:
   - Run with `onlyZone: "<New Container Name>"`, `retextureOnly: false`, `saveAfter: false`.
   - Check `MaxDeviationIn <= tolerance_in` in the JSON report and visually inspect all 7 views via `sw_capture_viewport_quad(include_all_standard_views=true)` (plus close-ups for grain/recess alignment).

---

## Retexturing, Glue-Ups & SOLIDWORKS `IRenderMaterial` Gotchas

- **Fast Retexture Mode**: Pass `retextureOnly: true` (or `-RetextureOnly` in PowerShell) to re-chop/re-compose textures and update appearances on existing containers and solid Bubinga bodies in `< 3s` without re-importing STLs. Pass `textureModeOverride: "legacy_single"` to revert to `bubinga-1000x500-1.jpg`.
- **Appearance Precedence (`Face > Feature > Body > Part`) & Deletion**:
  - `IModelDocExtension.DeleteDisplayStateSpecificRenderMaterial` requires `int[]` arrays (`new int[] { id1 }, new int[] { id2 }`), not scalar `int`s. Also call `rm.RemoveAllEntities()`, `ext.DeleteRenderMaterial(id1, true)`, and `RemoveMaterialProperty` / `RemoveMaterialProperty2` on targeted solid bodies/faces and `solid_bubinga.cleanup_features[]`.
  - Never delete `PartDocRoot` or non-Bubinga species (`polished mahogany`, `polished maple`, `shiplap`, `color.p2m`).
- **`IRenderMaterial.RotationAngle` Units**:
  - **Setter takes DEGREES** (`0..360`), while **getter returns RADIANS** (`0..2π`). Always convert `rad * 180.0 / Math.PI` when setting `rm.RotationAngle`.
- **`MappingType = 4` UV Axes by Plane**:
  - `XY` plane: `U = X`, `V = Y` (`verticalImage = false` → horizontal grain along `X`).
  - `XZ` plane (`table top`): `U = X`, `V = Z` (`verticalImage = false` → lengthwise grain along `X`, glued across `Z`).
  - `YZ` plane (`left cover panel`): `U = Y`, `V = Z` (`verticalImage = false` → vertical grain along `Y`, glued across `Z`!).
- **Adding Texture Sheets**:
  - Store chopped/glue-up `.jpg` files in persistent `panel_output_dir` (never `%TEMP%`).
  - For straight vertical glue-seam detection on multi-board sheets, score columns across multiple Y bands (e.g., 3rd-lowest gradient across 8 bands) so curved wood grain streaks are ignored.
  - Glue-ups use `SelectToneMatchedBoards` (`glue_up_luma_min: 56.0`, `glue_up_luma_max: 96.0`, `max_glue_up_luma_spread: 15.0`, `max_glue_up_tone_distance: 24.0`, `glue_up_tone_harmonize: 0.40`) and write cache-busted `glueup_<slug>_<stamp>.jpg` files (cleaning up previous `glueup_<slug>*.jpg`) because SOLIDWORKS caches decoded textures by exact `TextureFilename` path.

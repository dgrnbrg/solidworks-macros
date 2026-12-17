"""Tests for the unified SOLIDWORKS plugin catalogs, skills, and MCP stdio server."""

from __future__ import annotations

import json
import os
import re
import subprocess
import tempfile
import time
import unittest
import uuid
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
PLUGIN_ROOT = REPO_ROOT / ".agents" / "plugins" / "solidworks"


def _resolve_default_mcp_exe() -> Path:
    if "SOLIDWORKS_MCP_EXE" in os.environ:
        return Path(os.environ["SOLIDWORKS_MCP_EXE"])
    rel = REPO_ROOT / "src" / "SolidWorksMcpServer" / "bin" / "x64" / "Release" / "SolidWorksMcpServer.exe"
    dbg = REPO_ROOT / "src" / "SolidWorksMcpServer" / "bin" / "x64" / "Debug" / "SolidWorksMcpServer.exe"
    if dbg.exists() and (not rel.exists() or dbg.stat().st_mtime > rel.stat().st_mtime):
        return dbg
    return rel


MCP_EXE = _resolve_default_mcp_exe()


class TestPluginArtifactsAndCatalogs(unittest.TestCase):
    def test_plugin_manifests_and_rules_exist(self) -> None:
        plugin_json = json.loads((PLUGIN_ROOT / "plugin.json").read_text(encoding="utf-8"))
        self.assertEqual(plugin_json["name"], "solidworks")
        self.assertEqual(len(plugin_json["suggestedPrompts"]), 3)

        mcp_json = json.loads((PLUGIN_ROOT / "mcp_config.json").read_text(encoding="utf-8"))
        self.assertIn("solidworks-mcp", mcp_json["mcpServers"])
        eager_cfg_tools = set(mcp_json["mcpServers"]["solidworks-mcp"].get("tools", {}).keys())
        self.assertEqual(len(eager_cfg_tools), 13)
        self.assertIn("sw_measure_clearance", eager_cfg_tools)
        self.assertIn("sw_audit_assembly_mates", eager_cfg_tools)
        self.assertIn("sw_apply_appearance", eager_cfg_tools)
        install_ps1 = (REPO_ROOT / "scripts" / "Install-Plugin.ps1").read_text(encoding="utf-8")
        self.assertIn('"sw_audit_assembly_mates"', install_ps1)
        self.assertIn('"sw_measure_clearance"', install_ps1)

        rules_text = (PLUGIN_ROOT / "rules" / "AGENTS.md").read_text(encoding="utf-8")
        self.assertFalse(rules_text.lstrip().startswith("---"), "rules/AGENTS.md must not have YAML frontmatter")
        self.assertIn("MMGS", rules_text)
        self.assertIn("IPS", rules_text)
        self.assertIn("SendCutSend", rules_text)
        self.assertIn("never create new `.SLDDRW` drawings automatically", rules_text)
        self.assertIn("Always Auto-Export `.PDF` When Creating or Updating `.SLDDRW` Drawings", rules_text)
        self.assertIn("include_components", rules_text)
        self.assertIn("sw_audit_assembly_mates", rules_text)
        self.assertIn("Zero Yellow/Red Mates Gate", rules_text)
        self.assertIn("HideSketches", rules_text)
        self.assertIn("Manufacturer Datasheet", rules_text)
        self.assertIn("HoleWizard5", rules_text)
        self.assertIn("3dp_self_thread", rules_text)
        self.assertIn("In-Context Assembly Constraints", rules_text)
        self.assertIn("Exclusive SOLIDWORKS Session Lock", rules_text)
        self.assertIn("locked_by_other_agent", rules_text)
        self.assertIn("Stop-Process -Force", rules_text)
        self.assertIn("WM_CLOSE", rules_text)
        self.assertIn("Crash / Timeout Yield & Debug Ticket Protocol", rules_text)

        workflows_text = (
            PLUGIN_ROOT / "skills" / "solidworks-cad-modeling" / "workflows" / "end_to_end_workflows.md"
        ).read_text(encoding="utf-8")
        self.assertNotIn("-> `sw_export_document(", workflows_text)
        self.assertNotIn("-> sw_export_document(", workflows_text)
        self.assertNotIn("-> `sw_export_scs_flat_pattern_dxf", workflows_text)
        self.assertNotIn("-> sw_export_scs_flat_pattern_dxf", workflows_text)

        cad_skill_text = (PLUGIN_ROOT / "skills" / "solidworks-cad-modeling" / "SKILL.md").read_text(encoding="utf-8")
        for expected_tok in (
            "swDontRebuildActiveDoc",
            "EditRebuild3",
            "DeleteSelection2",
            "IFace2.Normal",
            "SwHelper",
            "Z_MIN_POS",
            "Z_MAX_POS",
            "sw_audit_assembly_mates",
            "SuppressUiUpdates",
            "BatchDeleteMatesForComponents",
            "SWCEFComWrapper",
            "HideSketches",
            "FullyDefineActiveSketch",
            "EditHoleWizardLocations",
            "BeginEditPartInAssembly",
            "3dp_self_thread",
            "HoleWizard5",
            "lock_action",
            "locked_by_other_agent",
            "Stop-Process -Force",
            "WM_CLOSE",
            "Crash / Timeout Yield & Debug Ticket Protocol",
        ):
            self.assertIn(expected_tok, cad_skill_text)

        launcher_cs = (REPO_ROOT / "src" / "SolidWorksMcpServer" / "Core" / "ThreeDExperienceEdgeLauncher.cs").read_text(encoding="utf-8")
        self.assertNotIn("proc.Kill()", launcher_cs, "ThreeDExperienceEdgeLauncher must never force-kill SLDWORKS.exe")
        self.assertIn("WM_CLOSE", launcher_cs)
        self.assertIn("DescribeSolidWorksWindows", launcher_cs)
        self.assertIn("ExtractDialogChildTextSummary", launcher_cs)
        self.assertIn("DismissActiveSolidWorksModalDialogs(logs)", launcher_cs)

        conn_cs = (REPO_ROOT / "src" / "SolidWorksMcpServer" / "Core" / "SwConnectionManager.cs").read_text(encoding="utf-8")
        self.assertIn("SuppressInputDimValRememberingBaseline", conn_cs)
        self.assertIn("RestoreInputDimValToBaseline", conn_cs)
        ehp_m = re.search(r"public static void EnsureHeadlessSafePreferences\(.*?\n        \}", conn_cs, re.S)
        self.assertIsNotNone(ehp_m)
        self.assertNotIn("SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false)", ehp_m.group(0))
        self.assertIn("EnsureHeadlessSafePreferences", conn_cs)
        self.assertIn("RunWithModalGuard(_swApp", conn_cs)
        self.assertIn("IsRpcDisconnectOrServerCrash", conn_cs)
        self.assertIn("ThrowIfSolidWorksExitedOrDisconnected", conn_cs)
        self.assertIn("MinimizeCefUiNoise(app, unloadAura: true)", conn_cs)

        doc_session_cs = (REPO_ROOT / "src" / "SolidWorksMcpServer" / "Tools" / "DocumentAndSessionTools.cs").read_text(encoding="utf-8")
        self.assertIn("autoMinimizeDefault", doc_session_cs)
        self.assertIn('ThrowIfSolidWorksExitedOrDisconnected(app, "NewDocument")', doc_session_cs)
        self.assertIn("SwConnectionManager.RunWithModalGuard(app", doc_session_cs)

        stdio_cs = (REPO_ROOT / "src" / "SolidWorksMcpServer" / "Protocol" / "McpStdioHost.cs").read_text(encoding="utf-8")
        self.assertIn("hadSwProcessBefore", stdio_cs)
        self.assertIn("SLDWORKS.exe exited mid-call", stdio_cs)

        drw_mcm_cs = (REPO_ROOT / "src" / "SolidWorksMcpServer" / "Tools" / "DrawingAndMcMasterTools.cs").read_text(encoding="utf-8")
        self.assertIn("EvaluateProjectedBoundingBoxOverlaps", drw_mcm_cs)
        self.assertIn("ComputeRailBalloonPositions", drw_mcm_cs)
        self.assertIn("ReloadSheetFormatWithToggle", drw_mcm_cs)
        self.assertIn("ComputeFittedTitleBlockFontHeightMm", drw_mcm_cs)
        self.assertIn("bf.SetConfigurations(true", drw_mcm_cs)
        self.assertNotIn('"BOM_Sort_Key"', drw_mcm_cs, "SortDrawingBomTableCanonical must sort via MoveRow without inserting/deleting a temporary BOM_Sort_Key column")

        helper_cs = (REPO_ROOT / "src" / "SolidWorksMcpServer" / "Tools" / "SwHelper.cs").read_text(encoding="utf-8")
        self.assertIn("SuppressDimensionInputPopup", helper_cs)
        self.assertIn("DismissActiveSolidWorksModalDialogs", helper_cs)
        self.assertIn("InsertSketchSafe", helper_cs)
        self.assertIn("DeleteFixedRelationsOnLastAttempt", helper_cs)

        dyn_cs = (REPO_ROOT / "src" / "SolidWorksMcpServer" / "Tools" / "DynamicCSharpTool.cs").read_text(encoding="utf-8")
        self.assertIn("swInputDimValOnCreate, false", dyn_cs)
        self.assertIn("swInputDimValOnCreate, __swMcpPrevInputDim", dyn_cs)
        self.assertIn(".InsertSketchSafe(", dyn_cs)
        self.assertIn("SuppressUiUpdates", dyn_cs)
        self.assertIn("RecordCrashEvent", dyn_cs)

        feat_cs = (REPO_ROOT / "src" / "SolidWorksMcpServer" / "Tools" / "FeatureAndFixtureTools.cs").read_text(encoding="utf-8")
        self.assertIn("TryResolvePlanarSolidFaceForHole", feat_cs)
        self.assertIn("IsPlanarSolidFaceSelected", feat_cs)
        self.assertIn("through_all_both", feat_cs)
        self.assertIn("depth2", feat_cs)

        sketch_cs = (REPO_ROOT / "src" / "SolidWorksMcpServer" / "Tools" / "SketchAndEquationTools.cs").read_text(encoding="utf-8")
        self.assertIn('"polyline"', sketch_cs)

        print_skill_text = (PLUGIN_ROOT / "skills" / "dfm-3d-printing" / "SKILL.md").read_text(encoding="utf-8")
        for expected_3dp in ("42°", "D-loop", "Glass Transition", "Cold Creep", "Abrasion Resistance", "Slipperiness", "3dp_self_thread"):
            self.assertIn(expected_3dp, print_skill_text)

    def test_no_swUserDecision_in_mcp_server_sources(self) -> None:
        src_root = REPO_ROOT / "src" / "SolidWorksMcpServer"
        for cs_file in src_root.rglob("*.cs"):
            txt = cs_file.read_text(encoding="utf-8")
            self.assertNotIn("swRebuildOnActivation_e.swUserDecision", txt, f"Found forbidden swUserDecision in {cs_file}")

    def test_no_CommandInProgress_in_mcp_server_sources(self) -> None:
        src_root = REPO_ROOT / "src" / "SolidWorksMcpServer"
        for cs_file in src_root.rglob("*.cs"):
            txt = cs_file.read_text(encoding="utf-8")
            self.assertNotRegex(
                txt,
                r"\.\s*CommandInProgress\s*=",
                f"Found forbidden CommandInProgress assignment in {cs_file}",
            )

    def test_ray_intersections_uses_dispatch_wrapper(self) -> None:
        src_root = REPO_ROOT / "src" / "SolidWorksMcpServer"
        for cs_file in src_root.rglob("*.cs"):
            txt = cs_file.read_text(encoding="utf-8")
            self.assertNotRegex(
                txt,
                r"RayIntersections\s*\(\s*new\s+object\s*\[",
                f"RayIntersections must pass DispatchWrapper[] (not object[]) in {cs_file}",
            )

    def test_no_crash_prone_sketchslot_or_rayintersections_in_mcp_sources(self) -> None:
        src_root = REPO_ROOT / "src" / "SolidWorksMcpServer"
        for cs_file in src_root.rglob("*.cs"):
            txt = cs_file.read_text(encoding="utf-8")
            if cs_file.name != "DynamicCSharpTool.cs":
                self.assertNotIn(
                    ".CreateSketchSlot(",
                    txt,
                    f"Forbidden crash-prone .CreateSketchSlot( found in {cs_file}; use SwHelper.CreateSlot2D",
                )
        dfm_cs = (src_root / "Tools" / "DfmAuditAndFabricationTools.cs").read_text(encoding="utf-8")
        self.assertNotIn(".RayIntersections(", dfm_cs)
        self.assertNotIn("GetRayIntersectionsPoints", dfm_cs)

    def test_shop_profile_completeness(self) -> None:
        profile = json.loads((PLUGIN_ROOT / "data" / "shop_profile.json").read_text(encoding="utf-8"))
        units = profile["unit_system_preferences"]
        self.assertEqual(units["3d_printing"], "MMGS")
        self.assertEqual(units["gridfinity"], "MMGS")
        self.assertEqual(units["electronics_kicad"], "MMGS")
        self.assertEqual(units["woodworking"], "IPS")
        self.assertEqual(units["cnc_furniture_and_jigs"], "IPS")
        self.assertEqual(units["residential_electrical"], "IPS")

        inserts = {x["mcmaster_pn"] for x in profile["printing_3d"]["heat_set_inserts_mcmaster"]}
        self.assertEqual(inserts, {"94459A110", "93365A112", "94180A333", "94180A353"})

        mat_props = profile["printing_3d"]["filaments"]["material_properties_reference"]
        for mat_key in ("tough_pla_basic", "tough_pla_pro", "petg", "pvb", "cpe", "asa", "tpu", "prusament_pc"):
            self.assertIn(mat_key, mat_props)
            for field in ("tg_c", "max_loaded_temp_c", "cold_creep_resistance", "abrasion_resistance", "slipperiness"):
                self.assertIn(field, mat_props[mat_key])

        self.assertEqual(profile["gridfinity"]["grid_pitch_mm"], 42.0)
        self.assertEqual(profile["gridfinity"]["height_unit_u_mm"], 7.0)
        self.assertEqual(len(profile["cnc_carving"]["cutter_inventory"]), 8)
        self.assertEqual(profile["woodworking"]["clamping_inventory"]["parallel_bar_clamps"], 4)
        self.assertEqual(profile["woodworking"]["clamping_inventory"]["pipe_clamps"], 6)

    def test_sendcutsend_catalog(self) -> None:
        scs = json.loads((PLUGIN_ROOT / "data" / "sendcutsend_catalog.json").read_text(encoding="utf-8"))
        mats = scs["materials"]
        self.assertTrue(mats["5052_aluminum"]["bendable"])
        self.assertFalse(mats["6061_aluminum"]["bendable"])
        self.assertFalse(mats["c260_brass"]["bendable"])
        self.assertFalse(mats["c110_copper"]["bendable"])

    def test_all_nine_skills_present_and_valid(self) -> None:
        expected = {
            "solidworks",
            "solidworks-cad-modeling",
            "solidworks-fixtures-and-imports",
            "solidworks-feature-tree-hygiene",
            "dfm-3d-printing",
            "dfm-cnc-carving",
            "dfm-sheet-metal-sendcutsend",
            "dfm-woodworking",
            "solidworks-addins",
            "solidworks-macros",
        }
        skills = sorted((PLUGIN_ROOT / "skills").glob("*/SKILL.md"))
        found = {p.parent.name for p in skills}
        self.assertEqual(found, expected)
        for p in skills:
            txt = p.read_text(encoding="utf-8")
            self.assertRegex(txt, re.compile(r"^---\s*\nname:\s*" + re.escape(p.parent.name) + r"\s*\ndescription:", re.M))

    def test_all_2d_sketch_toggles_use_insert_sketch_safe(self) -> None:
        tools_dir = REPO_ROOT / "src" / "SolidWorksMcpServer" / "Tools"
        for cs_file in tools_dir.glob("*.cs"):
            if cs_file.name == "SwHelper.cs":
                continue
            txt = cs_file.read_text(encoding="utf-8")
            self.assertNotIn(
                ".InsertSketch(",
                txt,
                f"Raw .InsertSketch( found in {cs_file}; use .InsertSketchSafe( to avoid uoSelRefGeom_c OnIdle crash",
            )
            self.assertNotIn(
                ".CreateCornerRectangle(",
                txt,
                f"Raw .CreateCornerRectangle( found in {cs_file}; use .CreateCornerRectangleSafe( to avoid uoSelRefGeom_c::getRefGeom crash",
            )
            self.assertNotIn(
                ".CreateCenterRectangle(",
                txt,
                f"Raw .CreateCenterRectangle( found in {cs_file}; use .CreateCenterRectangleSafe( to avoid uoSelRefGeom_c::getRefGeom crash",
            )

        helper_cs = (tools_dir / "SwHelper.cs").read_text(encoding="utf-8")
        m = re.search(
            r"public static void InsertSketchSafe\(this ISketchManager sm.*?if \(!wasInSketch\)\s*\{(?P<enter>.*?)\}\s*else\s*\{",
            helper_cs,
            re.S,
        )
        self.assertIsNotNone(m, "InsertSketchSafe !wasInSketch branch must exist in SwHelper.cs")
        enter_body = m.group("enter")
        self.assertIn("MaskNonMdiControlBarsVisible", enter_body)
        self.assertLess(enter_body.index("MaskNonMdiControlBarsVisible"), enter_body.index("sm.InsertSketch("))
        self.assertGreater(enter_body.rindex("MaskNonMdiControlBarsVisible"), enter_body.index("sm.InsertSketch("))
        self.assertIn("sm.AddToDB = true", enter_body)
        self.assertGreater(enter_body.index("sm.AddToDB = true"), enter_body.index("sm.InsertSketch("))
        self.assertGreater(enter_body.rindex("MaskNonMdiControlBarsVisible"), enter_body.index("sm.AddToDB = true"))
        self.assertIn("ClearResidualDatumPlaneSelection", enter_body)
        self.assertNotIn("Thread.Sleep(", enter_body)
        conn_cs_txt = (REPO_ROOT / "src" / "SolidWorksMcpServer" / "Core" / "SwConnectionManager.cs").read_text(encoding="utf-8")
        self.assertIn("MaskNonMdiControlBarsVisible", conn_cs_txt)
        self.assertIn("RestoreNonMdiControlBarsVisible", conn_cs_txt)
        self.assertIn("ClearDatumPlaneSelectionsIfIdle", conn_cs_txt)
        self.assertIn("RunOnInteractiveDesktop", conn_cs_txt)
        self.assertIn("EnumDesktopWindows", conn_cs_txt)
        self.assertIn('"swMdiClient"', conn_cs_txt)
        self.assertIn("_maskedControlBarHwnds.Add(hWndMainFrame)", conn_cs_txt)
        self.assertIn("EditHoleWizardLocations", helper_cs)
        hw_m = re.search(r"public static int EditHoleWizardLocations\(.*?return status;", helper_cs, re.S)
        self.assertIsNotNone(hw_m)
        self.assertNotIn("Thread.Sleep(", hw_m.group(0))
        self.assertIn("CreateCornerRectangleSafe", helper_cs)
        self.assertIn("CreateCenterRectangleSafe", helper_cs)
        self.assertIn("DeleteSelectionSafe", helper_cs)
        self.assertIn("BatchDeleteFeatures", helper_cs)
        self.assertIn("FlushPendingPostDeleteRebuildIfNeeded", helper_cs)
        dyn_cs_txt = (tools_dir / "DynamicCSharpTool.cs").read_text(encoding="utf-8")
        self.assertIn(".DeleteSelectionSafe(", dyn_cs_txt)
        self.assertIn("model is IAssemblyDoc", dyn_cs_txt)

        for fname in (
            REPO_ROOT / "src" / "SolidWorksMcpServer" / "Core" / "SwConnectionManager.cs",
            tools_dir / "SketchAndEquationTools.cs",
            tools_dir / "FeatureAndFixtureTools.cs",
            tools_dir / "SheetMetalSendCutSendTools.cs",
        ):
            ftxt = fname.read_text(encoding="utf-8")
            self.assertNotIn(
                "mathUtil.CreatePoint",
                ftxt,
                f"Forbidden mathUtil.CreatePoint found in {fname}; use pure-C# ArrayData transforms",
            )
            self.assertNotIn(
                ".MultiplyTransform(",
                ftxt,
                f"Forbidden .MultiplyTransform( found in {fname}; use AssemblyGeometryHelper.TransformPointFast",
            )
        self.assertIn("TransformPointFast", (REPO_ROOT / "src" / "SolidWorksMcpServer" / "Core" / "SwConnectionManager.cs").read_text(encoding="utf-8"))
        self.assertIn("ProjectModelToSketch2D", helper_cs)

        ui_m = re.search(
            r"internal UiUpdateScope\(IModelDoc2 doc,\s*bool suppressFeatureTree\s*=\s*true\).*?public void Dispose\(\)",
            helper_cs,
            re.S,
        )
        self.assertIsNotNone(ui_m, "UiUpdateScope constructor must exist in SwHelper.cs")
        self.assertIn("MaskNonMdiControlBarsVisible", ui_m.group(0))
        self.assertIn("(doc is IAssemblyDoc || doc is IPartDoc)", ui_m.group(0))

        mop_m = re.search(r"public static IFeature MakeOffsetPlane\(.*?altConstraint", helper_cs, re.S)
        self.assertIsNotNone(mop_m, "MakeOffsetPlane must exist in SwHelper.cs")
        self.assertIn("doc.EditRebuild3()", mop_m.group(0))

        sketch_eq_cs = (tools_dir / "SketchAndEquationTools.cs").read_text(encoding="utf-8")
        crg_m = re.search(
            r"internal static Dictionary<string, object> CreateRefGeometryInternal\(.*?InsertRefPlane.*?\n        \}",
            sketch_eq_cs,
            re.S,
        )
        self.assertIsNotNone(crg_m, "CreateRefGeometryInternal must exist in SketchAndEquationTools.cs")
        self.assertIn("try { doc.ClearSelection2(true); }", crg_m.group(0))

        self.assertIn("MateByPrincipalPlanesCore", helper_cs)
        self.assertIn("VerifyAndFlipPrincipalPlaneMates", helper_cs)
        self.assertIn("GetOrReadLocalPlaneTriplet", helper_cs)

        ft_assy_cs = (tools_dir / "FeatureTreeAndAssemblyTools.cs").read_text(encoding="utf-8")
        self.assertIn("MateByPrincipalPlanesCore", ft_assy_cs)
        self.assertIn("VerifyAndFlipPrincipalPlaneMates", ft_assy_cs)
        self.assertIn("directTransformOnly", ft_assy_cs)

        launcher_cs = (REPO_ROOT / "src" / "SolidWorksMcpServer" / "Core" / "ThreeDExperienceEdgeLauncher.cs").read_text(encoding="utf-8")
        dm_m = re.search(
            r"public static void DismissActiveSolidWorksModalDialogs\(.*?\n        \}",
            launcher_cs,
            re.S,
        )
        self.assertIsNotNone(dm_m, "DismissActiveSolidWorksModalDialogs must exist in ThreeDExperienceEdgeLauncher.cs")
        self.assertIn("SwConnectionManager.RunOnInteractiveDesktop", dm_m.group(0))

        cad_skill_text = (PLUGIN_ROOT / "skills" / "solidworks-cad-modeling" / "SKILL.md").read_text(encoding="utf-8")
        rules_text = (PLUGIN_ROOT / "rules" / "AGENTS.md").read_text(encoding="utf-8")
        hygiene_skill_text = (PLUGIN_ROOT / "skills" / "solidworks-feature-tree-hygiene" / "SKILL.md").read_text(encoding="utf-8")
        for tok in (
            "ProjectModelToSketch2D",
            "DeleteSelectionSafe",
            "BatchDeleteFeatures",
            "start_offset_mode",
            "MakeOffsetPlane",
            "use_undo_transaction: false",
        ):
            self.assertIn(tok, cad_skill_text)
            self.assertIn(tok, rules_text)
        for tok in ("start_offset_mode", "MakeOffsetPlane"):
            self.assertIn(tok, hygiene_skill_text)

        viewport_cs = (tools_dir / "ViewportVisionTools.cs").read_text(encoding="utf-8")
        for tok in (
            "DefaultStandardViews",
            "ResolveCaptureViewList",
            "NormalizeStandardViewName",
            "include_all_standard_views",
            "sw_capture_drawing_sheets",
            "ResolveDrawingSheetNames",
            "SaveBMP(bmpPath, 0, 0)",
        ):
            self.assertIn(tok, viewport_cs)
        for view_tok in ("*Isometric", "*Top", "*Bottom", "*Left", "*Right", "*Front", "*Back"):
            self.assertIn(view_tok, viewport_cs)
            self.assertIn(view_tok, cad_skill_text)
            self.assertIn(view_tok, rules_text)

        drawing_cs = (tools_dir / "DrawingAndMcMasterTools.cs").read_text(encoding="utf-8")
        for tok in (
            "selData.Mark = 1",
            "DeleteExplodeStep",
            "InsertExplodeLineSketch",
            "SetDisplayMode3(false, (int)swDisplayMode_e.swSHADED, false, true)",
            "AutoFitViewToBox",
            "SetColumnType3",
            "SetColumnCustomProperty",
            "SetKeepLinkedToBOM",
            "swEditBalloonOption_Replace",
            "InsertBOMBalloon2",
            "CleanupAndPopulateTitleBlock",
            "ExportDrawingPdfSafe",
            "sw_insert_bom_table",
            "ClassifyBomEntry",
            "SortDrawingBomTableCanonical",
        ):
            self.assertIn(tok, drawing_cs)

        for tok in (
            "configure_bom_and_properties",
            "sw_capture_drawing_sheets",
            "sort_canonical",
        ):
            self.assertIn(tok, cad_skill_text)
            self.assertIn(tok, rules_text)
        self.assertIn("sw_add_drawing_callouts_and_bom", rules_text)


class TestSolidWorksMcpStdioServer(unittest.TestCase):
    @staticmethod
    def _run_rpc_sequence(requests: list[dict], extra_env: dict[str, str] | None = None) -> list[dict]:
        if not MCP_EXE.exists():
            raise unittest.SkipTest(f"MCP executable not built yet: {MCP_EXE}")

        env = os.environ.copy()
        if extra_env:
            env.update(extra_env)
        env.setdefault("SOLIDWORKS_MCP_OFFLINE_TEST", "1")

        temp_lock_ctx = None
        if "SOLIDWORKS_MCP_LOCK_DIR" not in env:
            temp_lock_ctx = tempfile.TemporaryDirectory()
            env["SOLIDWORKS_MCP_LOCK_DIR"] = temp_lock_ctx.name

        try:
            stdin_payload = "\n".join(json.dumps(r) for r in requests) + "\n"
            proc = subprocess.run(
                [str(MCP_EXE)],
                input=stdin_payload,
                text=True,
                capture_output=True,
                timeout=30,
                encoding="utf-8",
                env=env,
            )
            if proc.returncode != 0:
                raise AssertionError(f"Server exited with {proc.returncode}. stderr:\n{proc.stderr}")

            responses = []
            for line in proc.stdout.splitlines():
                line = line.strip()
                if line:
                    responses.append(json.loads(line))
            return responses
        finally:
            if temp_lock_ctx is not None:
                temp_lock_ctx.cleanup()

    def test_mcp_initialize_tools_list_and_offline_tools(self) -> None:
        reqs = [
            {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2024-11-05"}},
            {"jsonrpc": "2.0", "method": "notifications/initialized"},
            {"jsonrpc": "2.0", "id": 2, "method": "tools/list", "params": {}},
            {
                "jsonrpc": "2.0",
                "id": 99,
                "method": "tools/call",
                "params": {
                    "name": "sw_connect_status",
                    "arguments": {
                        "lock_action": "claim",
                        "agent_id": "test-agent-1",
                        "task": "Offline MCP test suite",
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 3,
                "method": "tools/call",
                "params": {
                    "name": "sw_get_shop_profile",
                    "arguments": {"material": "5052_aluminum", "thickness_in": 0.063},
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 4,
                "method": "tools/call",
                "params": {
                    "name": "sw_audit_dfm",
                    "arguments": {
                        "agent_id": "test-agent-1",
                        "process": "sheet_metal_sendcutsend",
                        "material": "5052_aluminum",
                        "thickness_in": 0.063,
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 5,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "compile_only": True,
                        "code_body": (
                            "List<string> items = new();\n"
                            "bool ParseInt(string s, out int v) => int.TryParse(s, out v);\n"
                            "if (ParseInt(\"42\", out int num)) items.Add($\"val={num}\");\n"
                            "(int count, string first) tup = (items.Count, items[0]);\n"
                            "Func<string> fn = () => nameof(SwHelper.Activate) + nameof(SwHelper.SuppressUiUpdates) + nameof(SwHelper.CreateSlot2D) + nameof(SwHelper.TopComponents) + nameof(SwHelper.MakeTransform) + nameof(SwHelper.MateEntities) + nameof(SwHelper.SaveSilent) + nameof(SwHelper.BatchDeleteComponents) + nameof(SwHelper.BatchDeleteMates) + nameof(SwHelper.BatchDeleteMatesForComponents) + nameof(SwHelper.GetVisibleSketchNames) + nameof(SwHelper.HideSketches) + nameof(SwHelper.MinimizeCefUiNoise) + nameof(SwHelper.GetConstrainedStatusLabel) + nameof(SwHelper.FullyDefineActiveSketch) + nameof(SwHelper.SelectSketchObject) + nameof(SwHelper.NormalizeSketchRelationName) + nameof(SwHelper.AddSketchDimension) + nameof(SwHelper.UpsertDimensionEquation) + nameof(SwHelper.EditHoleWizardLocations) + nameof(SwHelper.BeginEditPartInAssembly) + nameof(SwHelper.AddInContextRelation) + nameof(SwHelper.ConvertEntitiesInContext) + nameof(SwHelper.EndEditPartInAssembly) + nameof(SwHelper.BuildSketchHealthSummary);\n"
                            "using (SwHelper.SuppressUiUpdates(swModel)) { var vis = SwHelper.GetVisibleSketchNames(swModel); _ = SwHelper.HideSketches(swModel, null, vis); _ = SwHelper.BatchDeleteMates(swModel, new string[0]); }\n"
                            "return swApp != null ? swApp.RevisionNumber() : tup.first + \":\" + fn();"
                        ),
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 6,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "compile_only": True,
                        "code_body": "swApp.ActivateDoc3(\"x\", false, (int)swRebuildOnActivation_e.swUserDecision, ref err);",
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 7,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "compile_only": True,
                        "code_body": "swModel.EditDelete();",
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 8,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "agent_id": "test-agent-1",
                        "allow_disconnected": True,
                        "code_body": (
                            "log(\"step_alpha\");\n"
                            "log(\"step_beta\");\n"
                            "throw new InvalidOperationException(\"intentional_boom\");"
                        ),
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 9,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "compile_only": True,
                        "code_body": "swApp.CommandInProgress = true;",
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 10,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "compile_only": True,
                        "code_body": "var x = feat.DisplayDimension2[0];",
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 11,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "compile_only": True,
                        "code_body": "object a, b, c; swModel.Extension.GetWhatsWrong(out a, out b, out c);",
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 12,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "compile_only": True,
                        "code_body": f"return \"cache_probe_{uuid.uuid4().hex}\";",
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 14,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "compile_only": True,
                        "code_body": "sm.CreateSketchSlot(0, 0, 0.0045, 0, 0, 0, 0.00109, 0, 0, 0, 0, 0, 1, false);",
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 15,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "compile_only": True,
                        "code_body": "swAssy.ToolsCheckInterference2(comps, false, out p1, out p2, out p3);",
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 16,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "compile_only": True,
                        "code_body": "int e = 0, w = 0; swModel.Save3(1, ref e, ref w);",
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 17,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "compile_only": True,
                        "code_body": "swModel.Extension.DeleteSelection2(0); var r = mateEnt.Reference;",
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 18,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "agent_id": "test-agent-1",
                        "allow_disconnected": True,
                        "code_body": (
                            "// Outward-wound 20mm x 20mm x 0.95mm rectangular slab (bottom z=0 normal -Z, top z=0.00095 normal +Z)\n"
                            "float x0 = 0f, x1 = 0.020f, y0 = 0f, y1 = 0.020f, z0 = 0f, z1 = 0.00095f;\n"
                            "float[] tris = new float[] {\n"
                            "    // Top (+Z): (x0,y0,z1)->(x1,y0,z1)->(x1,y1,z1), (x0,y0,z1)->(x1,y1,z1)->(x0,y1,z1)\n"
                            "    x0,y0,z1, x1,y0,z1, x1,y1,z1,  x0,y0,z1, x1,y1,z1, x0,y1,z1,\n"
                            "    // Bottom (-Z): (x0,y0,z0)->(x1,y1,z0)->(x1,y0,z0), (x0,y0,z0)->(x0,y1,z0)->(x1,y1,z0)\n"
                            "    x0,y0,z0, x1,y1,z0, x1,y0,z0,  x0,y0,z0, x0,y1,z0, x1,y1,z0\n"
                            "};\n"
                            "var pts = new List<double[]> { new[] { 0.010, 0.010, 0.00095 } };\n"
                            "var norms = new List<double[]> { new[] { 0.0, 0.0, 1.0 } };\n"
                            "DfmAuditAndFabricationTools.MeasureThinWebsFromTriangles(tris, pts, norms, 0.050, out double[] mins, out double[][] locs);\n"
                            "return new { measured_mm = Math.Round(mins[0], 4), mid_z_mm = locs[0][2] };"
                        ),
                    },
                },
            },
        ]
        # Duplicate id 12 code_body under id 13 to test in-process Roslyn SHA-256 cache hit
        reqs.append(
            {
                "jsonrpc": "2.0",
                "id": 13,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "compile_only": True,
                        "code_body": reqs[-1]["params"]["arguments"]["code_body"],
                    },
                },
            }
        )
        reqs.extend([
            {
                "jsonrpc": "2.0",
                "id": 19,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "compile_only": True,
                        "code_body": (
                            "bool flipDir = true;\n"
                            "swModel.Extension.DeleteSelection2(0);\n"
                            "var sm = swModel.SketchManager;\n"
                            "sm.InsertSketch(true);\n"
                            "sm.CreateCornerRectangle(0.06, -0.04, 0, 0.07, 0.04, 0);\n"
                            "sm.CreateCenterRectangle(0, 0, 0, 0.02, 0.02, 0);\n"
                            "swModel.SketchManager.InsertSketch(false);\n"
                            "var f1 = swModel.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.01, 0, false, false, false, false, 0, 0, false, false, false, false, true, true, true, 0, 0, false);\n"
                            "var f2 = swModel.FeatureManager.FeatureExtrusion3(true, false, flipDir, 0, 0, 0.01, 0, false, false, false, false, 0, 0, false, false, false, false, true, true, true, 0, 0, false);\n"
                            "return (f1, f2);"
                        ),
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 20,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "compile_only": True,
                        "code_body": (
                            "bool flipDir = true;\n"
                            "var f = swModel.FeatureManager.FeatureExtrusion3(true, flipDir, flipDir, 0, 0, 0.01, 0, false, false, false, false, 0, 0, false, false, false, false, true, true, true, 0, 0, false);\n"
                            "return f;"
                        ),
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 21,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "compile_only": True,
                        "code_body": (
                            "var mathUtil = (IMathUtility)swApp.GetMathUtility();\n"
                            "var pt = (IMathPoint)mathUtil.CreatePoint(new double[] { 0.0, 0.05, 0.02 });\n"
                            "var sp = (IMathPoint)pt.MultiplyTransform(xform);\n"
                            "return sp.ArrayData;"
                        ),
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 22,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "agent_id": "test-agent-1",
                        "allow_disconnected": True,
                        "code_body": (
                            "// Right Plane ModelToSketchTransform ArrayData: u = -z, v = +y, w = +x\n"
                            "double[] rightPlaneM2s = new double[] { 0, 0, 1, 0, 1, 0, -1, 0, 0, 0, 0, 0, 1, 0, 0, 0 };\n"
                            "var (u, v) = SwHelper.ProjectModelMmToSketch2D(rightPlaneM2s, 0.0, 51.13, 22.0);\n"
                            "var p2 = SwHelper.ProjectModelToSketch2D(rightPlaneM2s, 0.0, 0.05113, 0.022);\n"
                            "return new { u = Math.Round(u, 6), v = Math.Round(v, 6), p2u = Math.Round(p2.u, 6), p2v = Math.Round(p2.v, 6) };"
                        ),
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 23,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "compile_only": True,
                        "code_body": "var r = swModel.SketchManager.CreatePolygon(0, 0, 0, 0.01, 0, 0, 6, true); return r;",
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 24,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "agent_id": "test-agent-1",
                        "allow_disconnected": True,
                        "code_body": (
                            "SwConnectionManager.MaskNonMdiControlBarsVisible(swApp);\n"
                            "SwConnectionManager.ClearDatumPlaneSelectionsIfIdle(swApp);\n"
                            "SwConnectionManager.RestoreNonMdiControlBarsVisible(swApp, true);\n"
                            "return \"ui_mask_ok\";"
                        ),
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 25,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "agent_id": "test-agent-1",
                        "allow_disconnected": True,
                        "code_body": (
                            "var raw = new List<(string name, string desc, double vol, double maxD)> {\n"
                            "    (\"93625A300_M6_Nylock_Nut\", \"M6 Nylock Locknut\", 300, 10),\n"
                            "    (\"91828A231_M4_Hex_Nut\", \"M4 Hex Nut\", 120, 7),\n"
                            "    (\"93475A250_M6_Flat_Washer\", \"M6 Flat Washer\", 180, 12),\n"
                            "    (\"93475A230_M4_Flat_Washer\", \"M4 Flat Washer\", 90, 9),\n"
                            "    (\"93300A430_M6x30_Hex_Bolt\", \"M6x30mm Hex Head Bolt\", 950, 34),\n"
                            "    (\"91292A122_M4x25_SHCS\", \"M4x25mm Socket Head Cap Screw\", 450, 29),\n"
                            "    (\"91292A117_M4x12_SHCS\", \"M4x12mm Socket Head Cap Screw\", 250, 16),\n"
                            "    (\"94180A333_M3_Heat_Set_Insert\", \"M3 Brass Heat-Set Threaded Insert\", 65, 5),\n"
                            "    (\"Motor_Spacer_Shim\", \"304 SS Laser Cut Shim\", 3200, 40),\n"
                            "    (\"Valve_Adapter_Plate\", \"304 SS SendCutSend Laser Cut Adapter Plate\", 86400, 120),\n"
                            "    (\"Corian_Vacuum_Pod\", \"1/2in Corian CNC Vacuum Pod\", 450000, 150),\n"
                            "    (\"Cable_Saddle_Clip\", \"3D Printed Tough PLA Cable Saddle\", 4608, 24),\n"
                            "    (\"Main_Enclosure_Housing\", \"3D Printed Tough PLA Main Housing\", 3600000, 200),\n"
                            "    (\"Baltic_Birch_Base_Panel\", \"3/4in Plywood Base Panel\", 9500000, 400),\n"
                            "    (\"Hennkwell_Linear_Actuator\", \"Hennkwell 24V Linear Actuator\", 1200000, 260),\n"
                            "    (\"Ball_Valve_2in\", \"2in Stainless Ball Valve\", 1800000, 180)\n"
                            "};\n"
                            "var classified = new List<(string name, DrawingAndMcMasterTools.BomItemClassification cls)>();\n"
                            "foreach (var it in raw) {\n"
                            "    var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [\"BOM_Desc\"] = it.desc };\n"
                            "    classified.Add((it.name, DrawingAndMcMasterTools.ClassifyBomEntry(it.name, it.name + \".SLDPRT\", \"\", props, false, it.vol, it.maxD)));\n"
                            "}\n"
                            "classified.Sort((a, b) => string.Compare(a.cls.SortKey, b.cls.SortKey, StringComparison.Ordinal));\n"
                            "var orderedNames = new List<string>();\n"
                            "foreach (var c in classified) orderedNames.Add(c.name);\n"
                            "return orderedNames;"
                        ),
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 26,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "agent_id": "test-agent-1",
                        "allow_disconnected": True,
                        "code_body": (
                            "// 1. 2D projected bounding-box overlap check\n"
                            "var occludedBoxes = new List<Tuple<string, double[]>> {\n"
                            "    Tuple.Create(\"Rear_Valve_Body\", new double[] { -20, -20, -10, 20, 20, 10 }),\n"
                            "    Tuple.Create(\"Front_Adapter_Plate\", new double[] { -15, -15, 50, 15, 15, 60 })\n"
                            "};\n"
                            "var ov1 = DrawingAndMcMasterTools.EvaluateProjectedBoundingBoxOverlaps(occludedBoxes, \"*Front\", 0.15);\n"
                            "var clearBoxes = new List<Tuple<string, double[]>> {\n"
                            "    Tuple.Create(\"Rear_Valve_Body\", new double[] { -20, -20, -10, 20, 20, 10 }),\n"
                            "    Tuple.Create(\"Front_Adapter_Plate\", new double[] { 60, -15, 50, 90, 15, 60 })\n"
                            "};\n"
                            "var ov2 = DrawingAndMcMasterTools.EvaluateProjectedBoundingBoxOverlaps(clearBoxes, \"*Front\", 0.15);\n"
                            "// 2. Rail-distributed selective balloon positions\n"
                            "var attachPts = new List<double[]> {\n"
                            "    new double[] { 0.22, 0.18 },\n"
                            "    new double[] { 0.12, 0.19 },\n"
                            "    new double[] { 0.24, 0.08 },\n"
                            "    new double[] { 0.14, 0.07 }\n"
                            "};\n"
                            "double[] outline = new double[] { 0.10, 0.06, 0.26, 0.20 };\n"
                            "var rails = DrawingAndMcMasterTools.ComputeRailBalloonPositions(attachPts, outline, \"top_bottom_rails\", 0.008, 0.010);\n"
                            "// 3. Title-block auto-fitted font height\n"
                            "double shortFont = DrawingAndMcMasterTools.ComputeFittedTitleBlockFontHeightMm(\"VALVE ASSY\", 66.0, 2.8, 1.6);\n"
                            "double longFont = DrawingAndMcMasterTools.ComputeFittedTitleBlockFontHeightMm(\"STEP 1: HENNKWELL ACTUATOR & REAR POCKET SUBASSEMBLY\", 66.0, 2.8, 1.6);\n"
                            "return new {\n"
                            "    occluded_count = (int)ov1[\"line_of_sight_occlusion_count\"],\n"
                            "    occluded_clean = (bool)ov1[\"projection_clean\"],\n"
                            "    clear_count = (int)ov2[\"line_of_sight_occlusion_count\"],\n"
                            "    clear_clean = (bool)ov2[\"projection_clean\"],\n"
                            "    top_left_x = Math.Round(rails[1][0], 4),\n"
                            "    top_right_x = Math.Round(rails[0][0], 4),\n"
                            "    top_rail_y = Math.Round(rails[0][1], 4),\n"
                            "    bot_left_x = Math.Round(rails[3][0], 4),\n"
                            "    bot_right_x = Math.Round(rails[2][0], 4),\n"
                            "    bot_rail_y = Math.Round(rails[2][1], 4),\n"
                            "    short_font = shortFont,\n"
                            "    long_font = longFont\n"
                            "};"
                        ),
                    },
                },
            },
        ])

        resps = self._run_rpc_sequence(reqs)
        by_id = {r["id"]: r for r in resps if "id" in r}

        self.assertEqual(by_id[1]["result"]["serverInfo"]["name"], "solidworks-mcp")
        self.assertTrue(by_id[1]["result"].get("instructions"), "initialize must return instructions for Antigravity")

        tools = by_id[2]["result"]["tools"]
        self.assertEqual(len(tools), 54, f"Expected 54 MCP tools, found {len(tools)}")
        tool_names = {t["name"] for t in tools}
        self.assertNotIn("sw_insert_bom_table", tool_names)
        self.assertNotIn("sw_populate_mcmaster_hardware", tool_names)
        for t in tools:
            self.assertLessEqual(
                len(t["name"]),
                33,
                f"Tool name '{t['name']}' exceeds 33 chars (64-char Antigravity prefix limit risk)",
            )
            self.assertIn("properties", t["inputSchema"])
            if t["name"] == "sw_connect_status":
                self.assertIn("agent_id", t["inputSchema"]["properties"])
            else:
                self.assertNotIn(
                    "agent_id",
                    t["inputSchema"]["properties"],
                    f"Non-connect tool '{t['name']}' must not expose agent_id in inputSchema",
                )

        for required_tool in (
            "sw_connect_status",
            "sw_create_document",
            "sw_inspect_topology_datums",
            "sw_inspect_assembly_joints",
            "sw_measure_clearance",
            "sw_capture_viewport_quad",
            "sw_capture_drawing_sheets",
            "sw_insert_sketch_picture",
            "sw_manage_equations",
            "sw_create_2d_sketch",
            "sw_extrude_boss_or_cut",
            "sw_build_part_features",
            "sw_create_airflow_loft_or_sweep",
            "sw_create_gridfinity",
            "sw_search_and_download_mcmaster",
            "sw_install_fastener_stack",
            "sw_create_exploded_assembly_view",
            "sw_create_fabrication_drawing",
            "sw_add_drawing_callouts_and_bom",
            "sw_create_scs_sheet_metal_base",
            "sw_organize_feature_tree",
            "sw_split_multibody_to_assembly",
            "sw_manage_assembly_components",
            "sw_audit_assembly_mates",
            "sw_audit_dfm",
            "sw_query_assembly_transforms",
            "sw_route_cable_or_loom",
            "sw_verify_motion_stroke",
            "sw_execute_csharp",
            "sw_inspect_helpers",
            "sw_apply_appearance",
        ):
            self.assertIn(required_tool, tool_names)

        joints_tool = next(t for t in tools if t["name"] == "sw_inspect_assembly_joints")
        for prop in (
            "max_hole_diameter_mm",
            "nut_style",
            "material",
            "top_level_only",
            "include_subassembly_boundary_joints",
            "include_components",
        ):
            self.assertIn(prop, joints_tool["inputSchema"]["properties"])
        self.assertEqual(
            set(joints_tool["inputSchema"]["properties"]["nut_style"]["enum"]),
            {"nylock", "hex_nut", "jam_nut_stack"},
        )
        self.assertEqual(
            joints_tool["inputSchema"]["properties"]["material"]["default"],
            "18-8 Stainless Steel",
        )

        search_tool = next(t for t in tools if t["name"] == "sw_search_and_download_mcmaster")
        for prop in ("prepare_fastener_axis", "material", "nut_style", "mcmaster_pns", "specs", "expected_length_mm"):
            self.assertIn(prop, search_tool["inputSchema"]["properties"])

        app_tool = next(t for t in tools if t["name"] == "sw_apply_appearance")
        for prop in (
            "configuration",
            "create_configuration_if_missing",
            "link_display_states",
            "display_state",
            "clear_existing",
            "target_mode",
            "selection_scope",
            "face_normal_filter",
            "texture_path",
            "board_columns",
            "board_rows",
            "grain_direction",
            "align_to_body_bbox",
            "vary_offsets",
            "x_offset_in",
            "y_offset_in",
            "allow_tiling",
            "color_hex",
            "sheen",
            "p2m_preset",
            "rotate_delta_deg",
            "preserve_viewport",
            "operations",
        ):
            self.assertIn(prop, app_tool["inputSchema"]["properties"])
        self.assertEqual(app_tool["inputSchema"]["properties"]["grain_direction"]["default"], "auto_long")
        self.assertIn("parquet", app_tool["inputSchema"]["properties"]["grain_direction"]["enum"])
        self.assertEqual(app_tool["inputSchema"]["properties"]["selection_scope"]["default"], "ask")
        self.assertTrue(app_tool["inputSchema"]["properties"]["create_configuration_if_missing"]["default"])
        self.assertTrue(app_tool["inputSchema"]["properties"]["clear_existing"]["default"])
        self.assertTrue(app_tool["inputSchema"]["properties"]["align_to_body_bbox"]["default"])
        self.assertTrue(app_tool["inputSchema"]["properties"]["vary_offsets"]["default"])
        self.assertTrue(app_tool["inputSchema"]["properties"]["preserve_viewport"]["default"])

        stack_tool = next(t for t in tools if t["name"] == "sw_install_fastener_stack")
        for prop in (
            "stacks",
            "download_if_missing",
            "folder_name",
            "create_mates",
            "allow_placeholder_generation",
            "placements",
            "items",
        ):
            self.assertIn(prop, stack_tool["inputSchema"]["properties"])
        self.assertFalse(stack_tool["inputSchema"]["properties"]["allow_placeholder_generation"]["default"])

        clr_tool = next(t for t in tools if t["name"] == "sw_measure_clearance")
        for prop in (
            "include_components",
            "ignore_pairs",
            "exclude_expected_thread_engagements",
            "exclude_same_subassembly_pairs",
            "group_by_pair",
        ):
            self.assertIn(prop, clr_tool["inputSchema"]["properties"])
        self.assertTrue(clr_tool["inputSchema"]["properties"]["group_by_pair"]["default"])
        self.assertTrue(clr_tool["inputSchema"]["properties"]["exclude_same_subassembly_pairs"]["default"])

        build_part_tool = next(t for t in tools if t["name"] == "sw_build_part_features")
        for prop in ("reset_first", "units", "equations", "features", "auto_fully_define", "keep_sketches_visible"):
            self.assertIn(prop, build_part_tool["inputSchema"]["properties"])
        self.assertTrue(build_part_tool["inputSchema"]["properties"]["auto_fully_define"]["default"])

        sketch_2d_tool = next(t for t in tools if t["name"] == "sw_create_2d_sketch")
        for prop in ("sketches", "relations", "dimensions", "auto_fully_define"):
            self.assertIn(prop, sketch_2d_tool["inputSchema"]["properties"])
        self.assertTrue(sketch_2d_tool["inputSchema"]["properties"]["auto_fully_define"]["default"])

        hole_preset_tool = next(t for t in tools if t["name"] == "sw_hole_preset")
        hole_props = hole_preset_tool["inputSchema"]["properties"]
        for prop in (
            "preset_type",
            "size",
            "fit",
            "hardware_type",
            "through_all",
            "thread_depth",
            "cbore_diameter",
            "cbore_depth",
            "head_clearance",
            "wrench_clearance",
            "near_csink",
            "slot_length",
            "in_context_concentric_targets",
            "relations",
            "dimensions",
            "auto_fully_define",
            "operations",
        ):
            self.assertIn(prop, hole_props)
        self.assertTrue(hole_props["auto_fully_define"]["default"])
        for req_preset in ("clearance", "counterbore", "countersink", "tapped", "3dp_self_thread", "cbore_slot", "csink_slot", "clearance_slot"):
            self.assertIn(req_preset, hole_props["preset_type"]["enum"])
        for req_fit in ("close", "tight", "normal", "loose"):
            self.assertIn(req_fit, hole_props["fit"]["enum"])
        for req_hw in ("shcs", "bhcs", "hex_bolt", "hex_cap", "pan", "flat_head_90", "flat_head_82", "flat_head_100"):
            self.assertIn(req_hw, hole_props["hardware_type"]["enum"])

        org_tree_tool = next(t for t in tools if t["name"] == "sw_organize_feature_tree")
        self.assertIn("fix_underdefined_sketches", org_tree_tool["inputSchema"]["properties"])
        self.assertTrue(org_tree_tool["inputSchema"]["properties"]["fix_underdefined_sketches"]["default"])

        ext_tool = next(t for t in tools if t["name"] == "sw_extrude_boss_or_cut")
        for prop in ("start_offset", "start_offset_mode", "sketch", "operations", "hide_sketch", "through_all_both", "depth2"):
            self.assertIn(prop, ext_tool["inputSchema"]["properties"])

        route_tool = next(t for t in tools if t["name"] == "sw_route_cable_or_loom")
        self.assertIn("routes", route_tool["inputSchema"]["properties"])

        save_tool = next(t for t in tools if t["name"] == "sw_save_document")
        for prop in ("target_docs", "check_mate_health", "export_pdf", "export_pdf_path"):
            self.assertIn(prop, save_tool["inputSchema"]["properties"])
        self.assertTrue(save_tool["inputSchema"]["properties"]["export_pdf"]["default"])

        sweep_tool = next(t for t in tools if t["name"] == "sw_create_airflow_loft_or_sweep")
        self.assertIn("circular_diameter", sweep_tool["inputSchema"]["properties"])

        dfm_tool = next(t for t in tools if t["name"] == "sw_audit_dfm")
        self.assertIn("build_direction", dfm_tool["inputSchema"]["properties"])
        self.assertIn("min_web_thickness_mm", dfm_tool["inputSchema"]["properties"])

        manage_tool = next(t for t in tools if t["name"] == "sw_manage_assembly_components")
        for prop in (
            "referenced_configuration",
            "referenced_display_state",
            "pose_and_mate_items",
            "top_level_only",
            "check_mate_health",
            "exclude_from_bom",
            "exclude_from_bom_components",
            "include_in_bom_components",
            "component_properties",
        ):
            self.assertIn(prop, manage_tool["inputSchema"]["properties"])
        manage_actions = set(manage_tool["inputSchema"]["properties"]["action"]["enum"])
        for req_action in (
            "move_to_folder",
            "set_configuration",
            "delete_mates",
            "configure_bom_and_properties",
            "batch",
            "pose_and_mate_batch",
            "swap_fastener_and_insert_spacer",
        ):
            self.assertIn(req_action, manage_actions)

        explode_tool = next(t for t in tools if t["name"] == "sw_create_exploded_assembly_view")
        explode_props = explode_tool["inputSchema"]["properties"]
        for prop in (
            "configuration",
            "create_configuration_if_missing",
            "explode_view_name",
            "clear_existing_steps",
            "create_explode_lines",
            "explode_lines",
            "check_projected_overlap",
            "projection_view",
            "projection_views",
            "overlap_threshold_fraction",
            "steps",
        ):
            self.assertIn(prop, explode_props)
        self.assertTrue(explode_props["clear_existing_steps"]["default"])
        self.assertTrue(explode_props["create_explode_lines"]["default"])
        self.assertTrue(explode_props["check_projected_overlap"]["default"])

        drw_tool = next(t for t in tools if t["name"] == "sw_create_fabrication_drawing")
        drw_props = drw_tool["inputSchema"]["properties"]
        for prop in (
            "sheet_format_path",
            "configuration",
            "display_mode",
            "sheets",
            "bom",
            "only_balloon_components",
            "exclude_balloon_components",
            "title_block",
            "export_pdf",
            "export_pdf_path",
        ):
            self.assertIn(prop, drw_props)
        self.assertIn("assembly_guide", drw_props["mode"]["enum"])
        self.assertTrue(drw_props["export_pdf"]["default"])

        callouts_tool = next(t for t in tools if t["name"] == "sw_add_drawing_callouts_and_bom")
        callouts_props = callouts_tool["inputSchema"]["properties"]
        for prop in ("reload_sheet_format", "sheet_format_path", "balloon_views", "title_block", "bom", "export_pdf"):
            self.assertIn(prop, callouts_props)
        self.assertFalse(callouts_props["reload_sheet_format"]["default"])
        self.assertIn("sort_canonical", json.dumps(callouts_props["bom"]))

        cap_sheets_tool = next(t for t in tools if t["name"] == "sw_capture_drawing_sheets")
        for prop in ("target_doc", "sheets", "panel_width_px", "panel_height_px", "save_png_path", "save_per_sheet_pngs"):
            self.assertIn(prop, cap_sheets_tool["inputSchema"]["properties"])

        mate_audit_tool = next(t for t in tools if t["name"] == "sw_audit_assembly_mates")
        for prop in ("include_subassemblies", "include_feature_errors", "include_suppressed", "rebuild_first"):
            self.assertIn(prop, mate_audit_tool["inputSchema"]["properties"])
        self.assertTrue(mate_audit_tool["inputSchema"]["properties"]["include_subassemblies"]["default"])
        self.assertTrue(mate_audit_tool["inputSchema"]["properties"]["include_feature_errors"]["default"])
        self.assertFalse(mate_audit_tool["inputSchema"]["properties"]["include_suppressed"]["default"])
        self.assertFalse(mate_audit_tool["inputSchema"]["properties"]["rebuild_first"]["default"])

        r3_payload = json.loads(by_id[3]["result"]["content"][0]["text"])
        self.assertEqual(r3_payload["gauge"]["effective_bend_radius_in"], 0.035)
        self.assertEqual(r3_payload["gauge"]["k_factor"], 0.42)

        r4_payload = json.loads(by_id[4]["result"]["content"][0]["text"])
        self.assertFalse(by_id[4]["result"]["isError"])
        self.assertGreaterEqual(r4_payload["findings_count"], 2)

        r5_payload = json.loads(by_id[5]["result"]["content"][0]["text"])
        self.assertFalse(by_id[5]["result"]["isError"], f"Roslyn compile failed: {r5_payload}")
        self.assertTrue(r5_payload["compiled"])
        self.assertIn(r5_payload["compiler"], ("roslyn_latest", "roslyn_shared", "roslyn_disk_cache"))

        # Static guard tests (swUserDecision and EditDelete)
        self.assertTrue(by_id[6]["result"]["isError"])
        r6_payload = json.loads(by_id[6]["result"]["content"][0]["text"])
        self.assertIn("swUserDecision", r6_payload["error"])

        self.assertTrue(by_id[7]["result"]["isError"])
        r7_payload = json.loads(by_id[7]["result"]["content"][0]["text"])
        self.assertIn("EditDelete", r7_payload["error"])

        # Runtime exception preserves logs and full inner C# script stack trace + PDB line numbers
        self.assertTrue(by_id[8]["result"]["isError"])
        r8_payload = json.loads(by_id[8]["result"]["content"][0]["text"])
        self.assertTrue(r8_payload["compiled"])
        self.assertIn("intentional_boom", r8_payload["error"])
        self.assertEqual(r8_payload["logs"], ["step_alpha", "step_beta"])
        self.assertIn("DynamicSwScript.Run", r8_payload.get("details", ""))
        self.assertIn("DynamicSwScript.cs:line", r8_payload.get("details", ""))

        self.assertTrue(by_id[9]["result"]["isError"])
        r9_payload = json.loads(by_id[9]["result"]["content"][0]["text"])
        self.assertIn("CommandInProgress", r9_payload["error"])

        self.assertTrue(by_id[10]["result"]["isError"])
        r10_payload = json.loads(by_id[10]["result"]["content"][0]["text"])
        self.assertIn("DisplayDimension2", r10_payload["error"])

        self.assertTrue(by_id[11]["result"]["isError"])
        r11_payload = json.loads(by_id[11]["result"]["content"][0]["text"])
        self.assertIn("GetWhatsWrong", r11_payload["error"])

        r12_payload = json.loads(by_id[12]["result"]["content"][0]["text"])
        self.assertFalse(by_id[12]["result"]["isError"])
        self.assertTrue(r12_payload["compiled"])
        self.assertFalse(r12_payload["cache_hit"])

        r13_payload = json.loads(by_id[13]["result"]["content"][0]["text"])
        self.assertFalse(by_id[13]["result"]["isError"])
        self.assertTrue(r13_payload["compiled"])
        self.assertTrue(r13_payload["cache_hit"])

        self.assertTrue(by_id[14]["result"]["isError"])
        self.assertIn("CreateSketchSlot", json.loads(by_id[14]["result"]["content"][0]["text"])["error"])

        self.assertTrue(by_id[15]["result"]["isError"])
        self.assertIn("ToolsCheckInterference", json.loads(by_id[15]["result"]["content"][0]["text"])["error"])

        self.assertTrue(by_id[16]["result"]["isError"])
        self.assertIn("Save3", json.loads(by_id[16]["result"]["content"][0]["text"])["error"])

        self.assertTrue(by_id[17]["result"]["isError"])
        self.assertIn("DeleteSelection2", json.loads(by_id[17]["result"]["content"][0]["text"])["error"])

        self.assertFalse(by_id[18]["result"]["isError"], f"Mesh raycast test failed: {by_id[18]}")
        r18_res = json.loads(by_id[18]["result"]["content"][0]["text"])["result"]
        self.assertAlmostEqual(r18_res["measured_mm"], 0.95, places=3)
        self.assertAlmostEqual(r18_res["mid_z_mm"], 0.48, places=2)

        self.assertFalse(by_id[19]["result"]["isError"], f"InsertSketchSafe / valid FeatureExtrusion3 compile failed: {by_id[19]}")
        r19_payload = json.loads(by_id[19]["result"]["content"][0]["text"])
        self.assertTrue(r19_payload["compiled"])

        self.assertTrue(by_id[20]["result"]["isError"])
        self.assertIn("Parameter 2", json.loads(by_id[20]["result"]["content"][0]["text"])["error"])

        self.assertTrue(by_id[21]["result"]["isError"])
        self.assertIn("ProjectModelToSketch2D", json.loads(by_id[21]["result"]["content"][0]["text"])["error"])

        self.assertFalse(by_id[22]["result"]["isError"], f"ProjectModelMmToSketch2D test failed: {by_id[22]}")
        r22_res = json.loads(by_id[22]["result"]["content"][0]["text"])["result"]
        self.assertAlmostEqual(r22_res["u"], -0.022, places=6)
        self.assertAlmostEqual(r22_res["v"], 0.05113, places=6)
        self.assertAlmostEqual(r22_res["p2u"], -0.022, places=6)
        self.assertAlmostEqual(r22_res["p2v"], 0.05113, places=6)

        self.assertTrue(by_id[23]["result"]["isError"])
        self.assertIn("CreatePolygon", json.loads(by_id[23]["result"]["content"][0]["text"])["error"])

        self.assertFalse(by_id[24]["result"]["isError"], f"UI mask offline execution failed: {by_id[24]}")
        self.assertEqual(json.loads(by_id[24]["result"]["content"][0]["text"])["result"], "ui_mask_ok")

        self.assertFalse(by_id[25]["result"]["isError"], f"Canonical BOM sort test failed: {by_id[25]}")
        r25_ordered = json.loads(by_id[25]["result"]["content"][0]["text"])["result"]
        self.assertEqual(
            r25_ordered,
            [
                # 1. OEM parts
                "Ball_Valve_2in",
                "Hennkwell_Linear_Actuator",
                # 2. Manufactured parts by technique (woodworking -> 3d_printing -> cnc_carving -> sheet_metal_sendcutsend), then size (largest first)
                "Baltic_Birch_Base_Panel",
                "Main_Enclosure_Housing",
                "Cable_Saddle_Clip",
                "Corian_Vacuum_Pod",
                "Valve_Adapter_Plate",
                "Motor_Spacer_Shim",
                # 3. Fasteners: Threaded Inserts -> Screws -> Bolts -> Washers -> Nuts (by thread diameter, then length)
                "94180A333_M3_Heat_Set_Insert",
                "91292A117_M4x12_SHCS",
                "91292A122_M4x25_SHCS",
                "93300A430_M6x30_Hex_Bolt",
                "93475A230_M4_Flat_Washer",
                "93475A250_M6_Flat_Washer",
                "91828A231_M4_Hex_Nut",
                "93625A300_M6_Nylock_Nut",
            ],
        )

        self.assertFalse(by_id[26]["result"]["isError"], f"Projected overlap / rail balloon / title font fit test failed: {by_id[26]}")
        r26 = json.loads(by_id[26]["result"]["content"][0]["text"])["result"]
        self.assertEqual(r26["occluded_count"], 1)
        self.assertFalse(r26["occluded_clean"])
        self.assertEqual(r26["clear_count"], 0)
        self.assertTrue(r26["clear_clean"])
        self.assertLess(r26["top_left_x"], r26["top_right_x"])
        self.assertAlmostEqual(r26["top_rail_y"], 0.208, places=4)
        self.assertLess(r26["bot_left_x"], r26["bot_right_x"])
        self.assertAlmostEqual(r26["bot_rail_y"], 0.052, places=4)
        self.assertAlmostEqual(r26["short_font"], 2.8, places=2)
        self.assertLess(r26["long_font"], 2.0)
        self.assertGreaterEqual(r26["long_font"], 1.6)

        invoke_tool = next(t for t in tools if t["name"] == "sw_invoke_repo_addin_tool")
        for prop in ("face_tokens", "bed_plane_or_face", "build_direction", "layer_height_mm", "joint_type", "use_macro_feature"):
            self.assertIn(prop, invoke_tool["inputSchema"]["properties"])

        exec_tool = next(t for t in tools if t["name"] == "sw_execute_csharp")
        self.assertIn("use_undo_transaction", exec_tool["inputSchema"]["properties"])
        self.assertIn("allow_disconnected", exec_tool["inputSchema"]["properties"])

        conn_tool = next(t for t in tools if t["name"] == "sw_connect_status")
        conn_props = conn_tool["inputSchema"]["properties"]
        for prop in ("minimize_cef_ui", "lock_action", "agent_id", "task", "lease_ttl_seconds", "abort_running_worker"):
            self.assertIn(prop, conn_props)
        self.assertFalse(conn_props["minimize_cef_ui"]["default"])
        self.assertEqual(
            set(conn_props["lock_action"]["enum"]),
            {"status", "claim", "release", "heartbeat", "force_claim", "force_unlock"},
        )

        self.assertFalse(by_id[99]["result"]["isError"])
        r99_payload = json.loads(by_id[99]["result"]["content"][0]["text"])
        if r99_payload.get("spilled") and r99_payload.get("saved_full_output_path"):
            r99_payload = json.loads(Path(r99_payload["saved_full_output_path"]).read_text(encoding="utf-8"))
        self.assertTrue(r99_payload["lock_acquired"])
        self.assertTrue(r99_payload["session_lock"]["is_locked"])
        self.assertEqual(r99_payload["session_lock"]["agent_id"], "test-agent-1")

    def test_supervised_worker_crash_isolation_and_recovery(self) -> None:
        reqs = [
            {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2024-11-05"}},
            {"jsonrpc": "2.0", "method": "notifications/initialized"},
            {
                "jsonrpc": "2.0",
                "id": 100,
                "method": "tools/call",
                "params": {
                    "name": "sw_connect_status",
                    "arguments": {
                        "lock_action": "claim",
                        "agent_id": "crash-test-agent",
                        "task": "Crash isolation test",
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 2,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "agent_id": "crash-test-agent",
                        "allow_disconnected": True,
                        "code_body": "System.Environment.Exit(-1); return null;",
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 3,
                "method": "tools/call",
                "params": {
                    "name": "sw_get_shop_profile",
                    "arguments": {"section": "hierarchy"},
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 4,
                "method": "tools/call",
                "params": {
                    "name": "sw_connect_status",
                    "arguments": {"launch_if_closed": False},
                },
            },
        ]
        with tempfile.TemporaryDirectory() as td:
            resps = self._run_rpc_sequence(
                reqs,
                extra_env={"SOLIDWORKS_MCP_CRASH_JOURNAL_DIR": td, "SOLIDWORKS_MCP_LOCK_DIR": td},
            )
            by_id = {r["id"]: r for r in resps if "id" in r}

            self.assertFalse(by_id[100]["result"]["isError"])
            self.assertTrue(by_id[2]["result"]["isError"])
            crash_payload = json.loads(by_id[2]["result"]["content"][0]["text"])
            details = crash_payload.get("details", {})
            self.assertTrue(details.get("worker_recovered"))
            self.assertEqual(details.get("exit_code_hex"), "0xFFFFFFFF")

            self.assertFalse(by_id[3]["result"]["isError"])
            prof_payload = json.loads(by_id[3]["result"]["content"][0]["text"])
            self.assertIn("manufacturing_preference_hierarchy", prof_payload)

            status_payload = json.loads(by_id[4]["result"]["content"][0]["text"])
            self.assertIn("worker_crash_history", status_payload)
            history = status_payload["worker_crash_history"]
            self.assertIsInstance(history, dict)
            self.assertGreaterEqual(history["total_recorded_crashes"], 1)
            self.assertGreaterEqual(len(history["recent_crashes"]), 1)

            sl = status_payload.get("session_lock", {})
            self.assertIsNone(sl.get("in_flight_tool"))
            self.assertIn("Worker PID", sl.get("last_note", ""))

            journal = Path(td) / "crash_journal.jsonl"
            self.assertTrue(journal.is_file(), f"Expected crash journal at {journal}")

    def test_rpc_disconnect_exception_is_recorded_in_crash_journal(self) -> None:
        reqs = [
            {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2024-11-05"}},
            {"jsonrpc": "2.0", "method": "notifications/initialized"},
            {
                "jsonrpc": "2.0",
                "id": 100,
                "method": "tools/call",
                "params": {
                    "name": "sw_connect_status",
                    "arguments": {
                        "lock_action": "claim",
                        "agent_id": "rpc-crash-agent",
                        "task": "RPC disconnect crash journal test",
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 2,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {
                        "agent_id": "rpc-crash-agent",
                        "allow_disconnected": True,
                        "code_body": "throw new System.Runtime.InteropServices.COMException(\"The RPC server is unavailable.\", unchecked((int)0x800706BA));",
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 3,
                "method": "tools/call",
                "params": {
                    "name": "sw_connect_status",
                    "arguments": {"launch_if_closed": False},
                },
            },
        ]
        with tempfile.TemporaryDirectory() as td:
            resps = self._run_rpc_sequence(
                reqs,
                extra_env={"SOLIDWORKS_MCP_CRASH_JOURNAL_DIR": td, "SOLIDWORKS_MCP_LOCK_DIR": td},
            )
            by_id = {r["id"]: r for r in resps if "id" in r}
            self.assertFalse(by_id[100]["result"]["isError"])
            self.assertTrue(by_id[2]["result"]["isError"])
            payload = json.loads(by_id[2]["result"]["content"][0]["text"])
            if payload.get("spilled") and payload.get("saved_full_output_path"):
                payload = json.loads(Path(payload["saved_full_output_path"]).read_text(encoding="utf-8"))
            self.assertEqual(payload.get("hresult_hex"), "0x800706BA")
            journal = Path(td) / "crash_journal.jsonl"
            self.assertTrue(journal.is_file(), f"Expected RPC crash journal at {journal}")
            lines = [json.loads(l) for l in journal.read_text(encoding="utf-8").splitlines() if l.strip()]
            self.assertEqual(lines[-1]["exit_code_hex"], "0x800706BA")
            self.assertEqual(lines[-1]["tool_name"], "sw_execute_csharp")
            status_payload = json.loads(by_id[3]["result"]["content"][0]["text"])
            if status_payload.get("spilled") and status_payload.get("saved_full_output_path"):
                status_payload = json.loads(Path(status_payload["saved_full_output_path"]).read_text(encoding="utf-8"))
            self.assertGreaterEqual(status_payload["worker_crash_history"]["total_recorded_crashes"], 1)

    def test_multi_agent_session_lock_claim_block_expiry_and_force_override(self) -> None:
        if not MCP_EXE.exists():
            raise unittest.SkipTest(f"MCP executable not built yet: {MCP_EXE}")

        # 0: Implicit auto-claim lock behavior on first unlocked call
        with tempfile.TemporaryDirectory() as auto_td:
            auto_resps = self._run_rpc_sequence([
                {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2024-11-05"}},
                {"jsonrpc": "2.0", "method": "notifications/initialized"},
                {
                    "jsonrpc": "2.0",
                    "id": 2,
                    "method": "tools/call",
                    "params": {"name": "sw_audit_dfm", "arguments": {"process": "sheet_metal_sendcutsend", "material": "5052_aluminum", "thickness_in": 0.063}},
                },
                {
                    "jsonrpc": "2.0",
                    "id": 3,
                    "method": "tools/call",
                    "params": {"name": "sw_connect_status", "arguments": {"launch_if_closed": False}},
                },
            ], extra_env={"SOLIDWORKS_MCP_LOCK_DIR": auto_td})
            auto_by_id = {r["id"]: r for r in auto_resps if "id" in r}
            self.assertFalse(auto_by_id[2]["result"]["isError"])
            self.assertFalse(auto_by_id[3]["result"]["isError"])
            auto_status = json.loads(auto_by_id[3]["result"]["content"][0]["text"])
            if auto_status.get("spilled") and auto_status.get("saved_full_output_path"):
                auto_status = json.loads(Path(auto_status["saved_full_output_path"]).read_text(encoding="utf-8"))
            self.assertTrue(auto_status["session_lock"]["is_locked"])
            self.assertTrue(str(auto_status["session_lock"]["agent_id"]).startswith("stdio-"))

        reqs = [
            {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2024-11-05"}},
            {"jsonrpc": "2.0", "method": "notifications/initialized"},
            # B: Agent A claims lock
            {
                "jsonrpc": "2.0",
                "id": 3,
                "method": "tools/call",
                "params": {"name": "sw_connect_status", "arguments": {"lock_action": "claim", "agent_id": "agent-alpha", "task": "Modeling Z carriage", "lease_ttl_seconds": 900}},
            },
            # C: Agent B claim rejected
            {
                "jsonrpc": "2.0",
                "id": 4,
                "method": "tools/call",
                "params": {"name": "sw_connect_status", "arguments": {"lock_action": "claim", "agent_id": "agent-beta", "task": "Competing task"}},
            },
            # D1: Agent B tool call rejected
            {
                "jsonrpc": "2.0",
                "id": 5,
                "method": "tools/call",
                "params": {"name": "sw_audit_dfm", "arguments": {"agent_id": "agent-beta", "process": "sheet_metal_sendcutsend", "material": "5052_aluminum", "thickness_in": 0.063}},
            },
            # D2: Unattributed tool call rejected
            {
                "jsonrpc": "2.0",
                "id": 6,
                "method": "tools/call",
                "params": {"name": "sw_audit_dfm", "arguments": {"process": "sheet_metal_sendcutsend", "material": "5052_aluminum", "thickness_in": 0.063}},
            },
            # E: Agent A tool call succeeds
            {
                "jsonrpc": "2.0",
                "id": 7,
                "method": "tools/call",
                "params": {"name": "sw_audit_dfm", "arguments": {"agent_id": "agent-alpha", "process": "sheet_metal_sendcutsend", "material": "5052_aluminum", "thickness_in": 0.063}},
            },
            # F: User-authorized force_claim by Agent B
            {
                "jsonrpc": "2.0",
                "id": 8,
                "method": "tools/call",
                "params": {"name": "sw_connect_status", "arguments": {"lock_action": "force_claim", "agent_id": "agent-beta", "task": "Urgent hotfix"}},
            },
            # G1: Agent A now blocked
            {
                "jsonrpc": "2.0",
                "id": 9,
                "method": "tools/call",
                "params": {"name": "sw_audit_dfm", "arguments": {"agent_id": "agent-alpha", "process": "sheet_metal_sendcutsend", "material": "5052_aluminum", "thickness_in": 0.063}},
            },
            # G2: Agent B succeeds
            {
                "jsonrpc": "2.0",
                "id": 10,
                "method": "tools/call",
                "params": {"name": "sw_audit_dfm", "arguments": {"agent_id": "agent-beta", "process": "sheet_metal_sendcutsend", "material": "5052_aluminum", "thickness_in": 0.063}},
            },
            # H: Agent B releases lock
            {
                "jsonrpc": "2.0",
                "id": 11,
                "method": "tools/call",
                "params": {"name": "sw_connect_status", "arguments": {"lock_action": "release", "agent_id": "agent-beta"}},
            },
        ]

        with tempfile.TemporaryDirectory() as td:
            resps = self._run_rpc_sequence(reqs, extra_env={"SOLIDWORKS_MCP_LOCK_DIR": td})
            by_id = {r["id"]: r for r in resps if "id" in r}

            def _unwrap(msg_id: int) -> dict:
                d = json.loads(by_id[msg_id]["result"]["content"][0]["text"])
                if d.get("spilled") and d.get("saved_full_output_path"):
                    return json.loads(Path(d["saved_full_output_path"]).read_text(encoding="utf-8"))
                return d

            self.assertFalse(by_id[3]["result"]["isError"])
            p3 = _unwrap(3)
            self.assertTrue(p3["lock_acquired"])
            self.assertEqual(p3["session_lock"]["agent_id"], "agent-alpha")

            self.assertTrue(by_id[4]["result"]["isError"])
            p4 = _unwrap(4)
            self.assertTrue(p4["locked_by_other_agent"])
            self.assertIn("agent-alpha", p4["error"])
            self.assertIn("Modeling Z carriage", p4["error"])

            self.assertTrue(by_id[5]["result"]["isError"])
            p5 = _unwrap(5)
            self.assertTrue(p5["details"]["locked_by_other_agent"])

            # D2: Unattributed tool call on same stdio process uses in-memory claimed agent_id (succeeds)
            self.assertFalse(by_id[6]["result"]["isError"])

            self.assertFalse(by_id[7]["result"]["isError"])

            self.assertFalse(by_id[8]["result"]["isError"])
            p8 = _unwrap(8)
            self.assertTrue(p8["lock_acquired"])
            self.assertEqual(p8["session_lock"]["agent_id"], "agent-beta")

            self.assertTrue(by_id[9]["result"]["isError"])
            self.assertFalse(by_id[10]["result"]["isError"])

            self.assertFalse(by_id[11]["result"]["isError"])
            p11 = _unwrap(11)
            self.assertTrue(p11["lock_released"])
            self.assertFalse(p11["session_lock"]["is_locked"])

            # I: Multi-process live TTL expiry + CLI --lock-status / --force-unlock
            env = os.environ.copy()
            env["SOLIDWORKS_MCP_LOCK_DIR"] = td
            env["SOLIDWORKS_MCP_OFFLINE_TEST"] = "1"
            proc_a = subprocess.Popen(
                [str(MCP_EXE)],
                stdin=subprocess.PIPE,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                text=True,
                encoding="utf-8",
                env=env,
            )
            try:
                def rpc(proc, req):
                    proc.stdin.write(json.dumps(req) + "\n")
                    proc.stdin.flush()
                    if "id" in req:
                        return json.loads(proc.stdout.readline())
                    return None

                rpc(proc_a, {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2024-11-05"}})
                claim_a = rpc(proc_a, {
                    "jsonrpc": "2.0",
                    "id": 2,
                    "method": "tools/call",
                    "params": {"name": "sw_connect_status", "arguments": {"lock_action": "claim", "agent_id": "proc-a-agent", "task": "Short lease", "lease_ttl_seconds": 1}},
                })
                self.assertFalse(claim_a["result"]["isError"])

                # While lease (<1s) is fresh and proc_a is alive, proc_b non-forced claim must fail
                b1 = self._run_rpc_sequence([
                    {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2024-11-05"}},
                    {"jsonrpc": "2.0", "id": 2, "method": "tools/call", "params": {"name": "sw_connect_status", "arguments": {"lock_action": "claim", "agent_id": "proc-b-agent", "task": "Wait test"}}},
                ], extra_env={"SOLIDWORKS_MCP_LOCK_DIR": td})
                self.assertTrue({r["id"]: r for r in b1}[2]["result"]["isError"])

                # Wait >1.0s TTL expiry while proc_a sits idle -> proc_b automatically reclaims
                time.sleep(1.3)
                proc_b = subprocess.Popen(
                    [str(MCP_EXE)],
                    stdin=subprocess.PIPE,
                    stdout=subprocess.PIPE,
                    stderr=subprocess.PIPE,
                    text=True,
                    encoding="utf-8",
                    env=env,
                )
                try:
                    rpc(proc_b, {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2024-11-05"}})
                    b2 = rpc(proc_b, {
                        "jsonrpc": "2.0",
                        "id": 2,
                        "method": "tools/call",
                        "params": {"name": "sw_connect_status", "arguments": {"lock_action": "claim", "agent_id": "proc-b-agent", "task": "After TTL expiry", "lease_ttl_seconds": 600}},
                    })
                    self.assertFalse(b2["result"]["isError"])
                    b2_payload = json.loads(b2["result"]["content"][0]["text"])
                    if b2_payload.get("spilled") and b2_payload.get("saved_full_output_path"):
                        b2_payload = json.loads(Path(b2_payload["saved_full_output_path"]).read_text(encoding="utf-8"))
                    self.assertTrue(b2_payload["lock_acquired"])
                    self.assertEqual(b2_payload["session_lock"]["agent_id"], "proc-b-agent")

                    cli_status = subprocess.run([str(MCP_EXE), "--lock-status"], capture_output=True, text=True, encoding="utf-8", env=env, timeout=15)
                    self.assertEqual(cli_status.returncode, 0)
                    self.assertEqual(json.loads(cli_status.stdout)["agent_id"], "proc-b-agent")

                    cli_unlock = subprocess.run([str(MCP_EXE), "--force-unlock"], capture_output=True, text=True, encoding="utf-8", env=env, timeout=15)
                    self.assertEqual(cli_unlock.returncode, 0)
                    unlock_json = json.loads(cli_unlock.stdout)
                    self.assertTrue(unlock_json["lock_released"])
                    self.assertTrue(unlock_json["forced"])
                    self.assertFalse(unlock_json["session_lock"]["is_locked"])
                finally:
                    proc_b.terminate()
                    proc_b.wait(timeout=5)
            finally:
                proc_a.terminate()
                proc_a.wait(timeout=5)

    def test_output_spill_guard_scratch_envelope(self) -> None:
        if not MCP_EXE.exists():
            raise unittest.SkipTest(f"MCP executable not built yet: {MCP_EXE}")

        reqs = [
            {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2024-11-05"}},
            {"jsonrpc": "2.0", "method": "notifications/initialized"},
            {
                "jsonrpc": "2.0",
                "id": 2,
                "method": "tools/call",
                "params": {"name": "sw_get_shop_profile", "arguments": {}},
            },
        ]
        resps = self._run_rpc_sequence(reqs)
        by_id = {r["id"]: r for r in resps if "id" in r}
        self.assertFalse(by_id[2]["result"]["isError"])
        envelope = json.loads(by_id[2]["result"]["content"][0]["text"])
        self.assertTrue(envelope.get("spilled"), f"Expected >2KB spill envelope, got: {envelope}")
        self.assertGreater(envelope.get("full_bytes", 0), 2048)
        spill_path = Path(envelope["saved_full_output_path"])
        self.assertEqual(spill_path.parent.name, "sw-mcp-scratch")
        self.assertTrue(spill_path.is_file(), f"Spill file missing: {spill_path}")
        full_payload = json.loads(spill_path.read_text(encoding="utf-8"))
        self.assertIn("manufacturing_preference_hierarchy", full_payload)

    def test_fluent_swhelper_compile_only_and_level3_typo_hint(self) -> None:
        if not MCP_EXE.exists():
            raise unittest.SkipTest(f"MCP executable not built yet: {MCP_EXE}")

        fluent_code = """
SwHelper.Select(swModel, "Front Plane", "PLANE");
swModel.Select("Top Plane", "PLANE");
swModel.SelectAt("EDGE", 0.01, 0.02, 0.0);
SwHelper.SelectRayMm(swModel, 0, 0, 10, 0, 0, -1, 1);
SwHelper.ClearSelection(swModel);
swModel.ClearSel();
var opened = swApp.OpenDocSilent(@"C:\\tmp\\part.SLDPRT");
var sm = swModel.SketchManager;
sm.CreateLine2D(0, 0, 0.01, 0);
sm.CreatePolyline2D(new[] { 0.0, 0.0, 0.01, 0.0, 0.01, 0.01 });
sm.CreatePolylineMm(new[] { 0.0, 0.0, 10.0, 0.0, 10.0, 10.0 });
sm.CreatePolylineIn(new[] { 0.0, 0.0, 1.0, 0.0, 1.0, 1.0 });
SwHelper.SketchOn(swModel, "Front Plane", sk => {
    sk.LineMm(0, 0, 10, 0);
    sk.PolylineIn(new[] { 0.0, 0.0, 2.0, 0.0, 2.0, 1.0 }, closed: true);
    sk.RectCenterMm(0, 0, 20, 10);
    sk.RectCenterIn(0, 0, 2.0, 1.0);
    sk.RectCornerIn(0, 0, 2.0, 1.0);
    sk.CircleMm(0, 0, 5);
    sk.CircleIn(0, 0, 0.5);
    sk.Dim(null, null, "linear", 10.0);
});
SwHelper.MakeOffsetPlaneMm(swModel, "Front Plane", 12.5);
SwHelper.ExtrudeBossMm(swModel, "Sketch1", 10.0);
swModel.ExtrudeBoss(0.010, midPlane: true);
SwHelper.ExtrudeCutMm(swModel, "Sketch1", 5.0);
swModel.ExtrudeCut(0.005, throughAll: true);
SwHelper.FilletMm(swModel, new[] { "Edge1" }, 1.5);
SwHelper.ChamferMm(swModel, new[] { "Edge1" }, 0.5);
SwHelper.SetParamMm(swModel, "D1@Sketch1", 25.0);
swModel.SetParamM("D1@Sketch1", 0.025);
swModel.SetParamIn("D1@Sketch1", 1.0);
_ = swModel.GetParamIn("D1@Sketch1");
var comp = swAssy.AddComponent(@"C:\\tmp\\part.SLDPRT", 0.1, 0.2, 0.3);
swAssy.AddMate((int)swMateType_e.swMateCOINCIDENT);
swAssy.AddCoincidentMate("Front Plane@part-1@assy", "Front Plane");
swAssy.AddDistanceMateMm(10.0, selA: "Top Plane@part-1@assy", selB: "Top Plane");
swAssy.AddDistanceMateIn(0.75, selA: "Right Plane@part-1@assy", selB: "Right Plane");
swAssy.AddConcentricMate("Axis1@part-1@assy", "Axis1");
SwHelper.Rebuild(swModel);
SwHelper.RebuildAll(swModel, opened);
return comp != null ? "comp" : "ok";
"""
        typo_code = """
SwHelper.CreateCenterRect(swModel.SketchManager, 0, 0, 10, 10);
return null;
"""
        reqs = [
            {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2024-11-05"}},
            {"jsonrpc": "2.0", "method": "notifications/initialized"},
            {
                "jsonrpc": "2.0",
                "id": 2,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {"allow_disconnected": True, "compile_only": True, "code_body": fluent_code},
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 3,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {"allow_disconnected": True, "compile_only": True, "code_body": typo_code},
                },
            },
        ]
        resps = self._run_rpc_sequence(reqs)
        by_id = {r["id"]: r for r in resps if "id" in r}
        self.assertFalse(by_id[2]["result"]["isError"], by_id[2]["result"]["content"][0]["text"])
        ok_payload = json.loads(by_id[2]["result"]["content"][0]["text"])
        self.assertTrue(ok_payload.get("compiled"))
        self.assertFalse(ok_payload.get("executed"))

        self.assertTrue(by_id[3]["result"]["isError"])
        err_text = by_id[3]["result"]["content"][0]["text"]
        self.assertIn("CS0117", err_text)
        self.assertIn("Did you mean:", err_text)
        self.assertIn("CreateCenterRectangle", err_text)

    def test_sw2027_autodiscovery_and_trampoline_binding_invariants(self) -> None:
        for csproj_rel in (
            "src/SwMcpTrampolineAddin/SwMcpTrampolineAddin.csproj",
            "src/SolidWorksMcpServer/SolidWorksMcpServer.csproj",
            "src/SolidWorks3DPrintDFMAddin/SolidWorks3DPrintDFMAddin.csproj",
            "src/SolidWorksJoineryAddin/SolidWorksJoineryAddin.csproj",
        ):
            csproj_txt = (REPO_ROOT / csproj_rel).read_text(encoding="utf-8")
            self.assertIn("$(SwRedistDir)", csproj_txt, f"Missing $(SwRedistDir) in {csproj_rel}")
            self.assertIn("<SpecificVersion>False</SpecificVersion>", csproj_txt, f"Missing SpecificVersion=False in {csproj_rel}")

        tramp_cs = (REPO_ROOT / "src" / "SwMcpTrampolineAddin" / "SwMcpTrampolineAddin.cs").read_text(encoding="utf-8")
        self.assertIn("SolidWorks.Interop.", tramp_cs)
        self.assertIn("AppDomain.CurrentDomain.GetAssemblies()", tramp_cs)

        dyn_cs = (REPO_ROOT / "src" / "SolidWorksMcpServer" / "Tools" / "DynamicCSharpTool.cs").read_text(encoding="utf-8")
        self.assertIn("System.IO.FileLoadException", dyn_cs)
        self.assertIn("isInteropBindingFailure", dyn_cs)

        drw_cs = (REPO_ROOT / "src" / "SolidWorksMcpServer" / "Tools" / "DrawingAndMcMasterTools.cs").read_text(encoding="utf-8")
        self.assertIn("swDwgTemplateNone", drw_cs)

        if not MCP_EXE.exists():
            raise unittest.SkipTest(f"MCP executable not built yet: {MCP_EXE}")

        with tempfile.TemporaryDirectory() as mock_root:
            for yr in ("SOLIDWORKS 2025", "SOLIDWORKS 2026", "SOLIDWORKS 2027", "SOLIDWORKS Visualize 2027", "SOLIDWORKS Inspection 2027 AddIn"):
                (Path(mock_root) / yr / "lang" / "english" / "sheetformat").mkdir(parents=True, exist_ok=True)

            code = f"""
int y35, y34;
bool ok35 = SwConnectionManager.TryParseSolidWorksYearFromRevision("35.0.0", out y35);
bool ok34 = SwConnectionManager.TryParseSolidWorksYearFromRevision("34.4.0", out y34);
var descDirs = SwConnectionManager.EnumerateSolidWorksProgramDataDirs(@"lang\\english\\sheetformat", null, @"{mock_root}");
var revDirs = SwConnectionManager.EnumerateSolidWorksProgramDataDirs(@"lang\\english\\sheetformat", "34.4.0", @"{mock_root}");
string aFmt = SwConnectionManager.ResolveDefaultSheetFormat(null, "letter_8_5x11");
string bFmt = SwConnectionManager.ResolveDefaultSheetFormat(null, "tabloid_11x17");
string drwTpl = SwConnectionManager.ResolveDefaultTemplate(null, "drawing");
string bomTpl = SwConnectionManager.ResolveDefaultBomTemplate(null);
int interopMajor = typeof(ISldWorks).Assembly.GetName().Version.Major;
return new {{
    ok35, y35, ok34, y34,
    descYears = descDirs.Select(d => Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(d))))).ToArray(),
    revYears = revDirs.Select(d => Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(d))))).ToArray(),
    aFmt, bFmt, drwTpl, bomTpl, interopMajor
}};
""".strip()

            reqs = [
                {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2024-11-05"}},
                {"jsonrpc": "2.0", "method": "notifications/initialized"},
                {
                    "jsonrpc": "2.0",
                    "id": 2,
                    "method": "tools/call",
                    "params": {
                        "name": "sw_execute_csharp",
                        "arguments": {"allow_disconnected": True, "compile_only": False, "code_body": code},
                    },
                },
            ]
            resps = self._run_rpc_sequence(reqs)
            by_id = {r["id"]: r for r in resps if "id" in r}
            self.assertFalse(by_id[2]["result"]["isError"], by_id[2]["result"]["content"][0]["text"])
            payload = json.loads(by_id[2]["result"]["content"][0]["text"])
            if payload.get("spilled") and payload.get("saved_full_output_path"):
                payload = json.loads(Path(payload["saved_full_output_path"]).read_text(encoding="utf-8"))
            res = payload["result"]
            self.assertTrue(res["ok35"])
            self.assertEqual(res["y35"], 2027)
            self.assertTrue(res["ok34"])
            self.assertEqual(res["y34"], 2026)
            self.assertEqual(res["descYears"], ["SOLIDWORKS 2027", "SOLIDWORKS 2026", "SOLIDWORKS 2025"])
            self.assertEqual(res["revYears"], ["SOLIDWORKS 2026", "SOLIDWORKS 2027", "SOLIDWORKS 2025"])
            if Path(r"C:\ProgramData\SolidWorks\SOLIDWORKS 2027\lang\english\sheetformat\a - landscape.slddrt").is_file():
                self.assertIn("SOLIDWORKS 2027", res["aFmt"])
                self.assertTrue(Path(res["aFmt"]).is_file())
            if Path(r"C:\ProgramData\SolidWorks\SOLIDWORKS 2027\lang\english\sheetformat\b - landscape.slddrt").is_file():
                self.assertIn("SOLIDWORKS 2027", res["bFmt"])
                self.assertTrue(Path(res["bFmt"]).is_file())
            if Path(r"C:\ProgramData\SolidWorks\SOLIDWORKS 2027\templates\Drawing.DRWDOT").is_file():
                self.assertIn("SOLIDWORKS 2027", res["drwTpl"])
                self.assertTrue(Path(res["drwTpl"]).is_file())
            if Path(r"C:\Program Files\Dassault Systemes\SOLIDWORKS 3DEXPERIENCE R2027x\SOLIDWORKS\lang\english\bom-standard.sldbomtbt").is_file():
                self.assertIn("R2027x", res["bomTpl"])
                self.assertTrue(Path(res["bomTpl"]).is_file())
            if Path(r"C:\Program Files\Dassault Systemes\SOLIDWORKS 3DEXPERIENCE R2027x\SOLIDWORKS\api\redist\SolidWorks.Interop.sldworks.dll").is_file():
                self.assertEqual(res["interopMajor"], 35)

    def test_trampoline_rpc_crash_propagation_and_post_edit_save_guard(self) -> None:
        tramp_cs = (REPO_ROOT / "src" / "SolidWorksMcpServer" / "Core" / "TrampolineBridge.cs").read_text(encoding="utf-8")
        dyn_cs = (REPO_ROOT / "src" / "SolidWorksMcpServer" / "Tools" / "DynamicCSharpTool.cs").read_text(encoding="utf-8")
        post_cs = (REPO_ROOT / "src" / "SolidWorksMcpServer" / "Core" / "PostEditPipeline.cs").read_text(encoding="utf-8")
        conn_cs = (REPO_ROOT / "src" / "SolidWorksMcpServer" / "Core" / "SwConnectionManager.cs").read_text(encoding="utf-8")
        helper_cs = (REPO_ROOT / "src" / "SolidWorksMcpServer" / "Tools" / "SwHelper.cs").read_text(encoding="utf-8")

        # TrampolineBridge must never swallow RPC disconnect/crash exceptions (0x800706BA/0x800706BE)
        self.assertGreaterEqual(
            tramp_cs.count("SwConnectionManager.IsRpcDisconnectOrServerCrash(ex, out _, out _)"),
            2,
            "TrampolineBridge must rethrow RPC disconnect/server crash exceptions in both IsTrampolineAvailable and TryExecuteInProcess",
        )

        # DynamicCSharpTool must wrap Trampoline + PostEditPipeline.Apply inside the crash-journaling try/catch and log fallbackReason
        try_idx = dyn_cs.find("try\n            {\n                if (app != null && peBytes != null && peBytes.Length > 0 && TrampolineBridge.IsTrampolineAvailable(app))")
        if try_idx < 0:
            try_idx = dyn_cs.find("try\r\n            {\r\n                if (app != null && peBytes != null && peBytes.Length > 0 && TrampolineBridge.IsTrampolineAvailable(app))")
        self.assertGreater(try_idx, 0, "Trampoline execution and its PostEditPipeline.Apply must sit inside the crash-journaling try/catch block")
        self.assertIn("Trampoline fallback to Layer A:", dyn_cs)
        self.assertIn("if (model != null && swPart == null && swAssy == null && swDraw == null)", dyn_cs)

        # PostEditPipeline.SaveQuiet & SwHelper.SaveSilent must clear selections and guard Save3 without masking control bars
        self.assertIn("doc.ClearSelection2(true);", post_cs)
        self.assertIn("SwConnectionManager.RunWithModalGuard(app, doSave, maskControlBars: false)", post_cs)
        save_silent_idx = helper_cs.find("public static bool SaveSilent(")
        self.assertGreater(save_silent_idx, 0)
        self.assertIn("doc.ClearSelection2(true);", helper_cs[save_silent_idx:save_silent_idx + 400])

        # Main frame visibility, cross-process SW_MCP_MASKED control-bar restore & Taskbar invariants
        self.assertIn("if (!IsSolidWorks2027OrNewer(app))", conn_cs)
        self.assertIn("ShowWindowAsync(hWndMainFrame, SW_SHOWNA);", conn_cs)
        self.assertIn("SWP_FRAMECHANGED | SWP_SHOWWINDOW", conn_cs)
        self.assertIn("EnsureMainFrameVisible(app);", conn_cs)
        self.assertIn("SwConnectionManager.RestoreNonMdiControlBarsVisible(app, force: false);", dyn_cs)
        self.assertIn('private const string MaskedWindowPropName = "SW_MCP_MASKED";', conn_cs)
        self.assertIn("SetPropW(child, MaskedWindowPropName, new IntPtr(1))", conn_cs)
        self.assertIn("GetPropW(child, MaskedWindowPropName) != IntPtr.Zero", conn_cs)
        self.assertIn("RemovePropW(child, MaskedWindowPropName)", conn_cs)
        self.assertIn("RedrawWindow(child, IntPtr.Zero, IntPtr.Zero, redrawFlags);", conn_cs)

        tramp_addin_cs = (REPO_ROOT / "src" / "SwMcpTrampolineAddin" / "SwMcpTrampolineAddin.cs").read_text(encoding="utf-8")
        self.assertIn("RestoreHelperControlBarsIfLoaded(_swApp, force: false);", tramp_addin_cs)
        self.assertIn("InvokeRestoreOnHelperAssembly(outgoingAsm, swApp, force: true);", tramp_addin_cs)

        doc_session_cs = (REPO_ROOT / "src" / "SolidWorksMcpServer" / "Tools" / "DocumentAndSessionTools.cs").read_text(encoding="utf-8")
        self.assertIn("SwConnectionManager.RestoreNonMdiControlBarsVisible(null, force: true);", doc_session_cs)

        # RunWithModalGuard must fail fast on RPC disconnect instead of swallowing dead-COM preference errors
        guard_idx = conn_cs.find("public static T RunWithModalGuard<T>(")
        self.assertGreater(guard_idx, 0)
        guard_body = conn_cs[guard_idx:guard_idx + 1800]
        self.assertIn("if (IsRpcDisconnectOrServerCrash(ex, out _, out _))", guard_body)

    def test_appearance_variants_box_mapping_uv_and_trampoline_abi(self) -> None:
        dyn_cs = (REPO_ROOT / "src" / "SolidWorksMcpServer" / "Tools" / "DynamicCSharpTool.cs").read_text(encoding="utf-8")
        asm_info = (REPO_ROOT / "src" / "SolidWorksMcpServer" / "Properties" / "AssemblyInfo.cs").read_text(encoding="utf-8")
        csproj_txt = (REPO_ROOT / "src" / "SolidWorksMcpServer" / "SolidWorksMcpServer.csproj").read_text(encoding="utf-8")
        skill_txt = (PLUGIN_ROOT / "skills" / "solidworks" / "SKILL.md").read_text(encoding="utf-8")

        # 1. DynamicCSharpTool must not inject host-internal ClearInputDimValBaseline into DynamicSwScript,
        # and SolidWorksMcpServer must stamp a unique AssemblyVersion("1.0.*") per build so .NET 4.8 CLR Fusion
        # never collides hot-reloaded assemblies inside SwMcpTrampolineAddin.
        self.assertNotIn("ClearInputDimValBaseline", dyn_cs)
        self.assertIn("SuppressInputDimValRememberingBaseline", dyn_cs)
        self.assertIn("RestoreInputDimValToBaseline", dyn_cs)
        self.assertIn("TrampolineBridge.IsHelperAbiMismatch", dyn_cs)
        self.assertIn('[assembly: AssemblyVersion("1.0.*")]', asm_info)
        self.assertIn("<Deterministic>false</Deterministic>", csproj_txt)
        self.assertIn("link_display_states", skill_txt)
        self.assertIn("set_configuration", skill_txt)
        self.assertIn("ReferencedDisplayState2", skill_txt)
        self.assertIn("texture.p2m", skill_txt)
        self.assertIn("migrate_visualize_textures", skill_txt)

        if not MCP_EXE.exists():
            raise unittest.SkipTest(f"MCP executable not built yet: {MCP_EXE}")

        code = r"""
var ver = typeof(AppearanceTools).Assembly.GetName().Version;
bool abiMatchHit = TrampolineBridge.IsHelperAbiMismatch(
    "System.MissingMethodException",
    "Method not found: 'Void SolidWorksMcpServer.Core.SwConnectionManager.ClearInputDimValBaseline()'.");
bool abiUserMissIgnored = TrampolineBridge.IsHelperAbiMismatch(
    "System.InvalidOperationException",
    "User script runtime failure");

// 1-to-1 permutation without replacement across 3 distinct configuration seeds (when seed is omitted)
int seed1 = AppearanceTools.ResolveEffectiveSeed(null, "Variant_1", null);
int seed2 = AppearanceTools.ResolveEffectiveSeed(null, "Variant_2", null);
int seed3 = AppearanceTools.ResolveEffectiveSeed(null, "Variant_3", null);
int[] perm1 = AppearanceTools.BuildPermutationAssignment(9, 9, true, seed1);
int[] perm2 = AppearanceTools.BuildPermutationAssignment(9, 9, true, seed2);
int[] perm3 = AppearanceTools.BuildPermutationAssignment(9, 9, true, seed3);

// Grid-offset 4"x4"x0.7874" Cumaru tile at X=[0.5..4.5], Y=[-4.5..-0.5], Z=[-0.7874..0]
const double IN2M = 0.0254;
double[] tileBox = new[] { 0.5 * IN2M, -4.5 * IN2M, -0.7874 * IN2M, 4.5 * IN2M, -0.5 * IN2M, 0.0 };
var tilePlan = AppearanceTools.ComputeBoxMappingLayout(
    tileBox, null, 4.0, 4.0, "auto_long", "vertical", 0.0, true, true, null, null, 0, new Random(seed1));
var tileParquet0 = AppearanceTools.ComputeBoxMappingLayout(
    tileBox, null, 4.0, 4.0, "parquet", "vertical", 0.0, true, true, null, null, 0, new Random(seed1));
var tileParquet1 = AppearanceTools.ComputeBoxMappingLayout(
    tileBox, null, 4.0, 4.0, "parquet", "vertical", 0.0, true, true, null, null, 1, new Random(seed1));

// Unanchored mid-tile offset must flag a seam
var badTilePlan = AppearanceTools.ComputeBoxMappingLayout(
    tileBox, null, 4.0, 4.0, "auto_long", "vertical", 0.0, false, false, 2.0, 0.0, 0, new Random(1));

// 41.5"x1"x11.5" Walnut table top at X=[-0.25..41.25], Y=[29.25..30.25], Z=[-11.25..0.25] with 48"x16" horizontal texture
double[] tableBox = new[] { -0.25 * IN2M, 29.25 * IN2M, -11.25 * IN2M, 41.25 * IN2M, 30.25 * IN2M, 0.25 * IN2M };
bool anyTableSeam = false;
string tablePlane = "";
for (int s = 1; s <= 40; s++)
{
    var tp = AppearanceTools.ComputeBoxMappingLayout(
        tableBox, null, 48.0, 16.0, "auto_long", "horizontal", 0.0, true, true, null, null, 0, new Random(s * 97));
    tablePlane = tp.PrimaryPlane;
    if (tp.HasSeamU || tp.HasSeamV) anyTableSeam = true;
}

// 0.5"x13"x1" vertical Sapele stile (frame 1): must emit companion +90 deg YZ side-face grain plan
double[] stileBox = new[] { 0.0, -13.0 * IN2M, -1.0 * IN2M, 0.5 * IN2M, 0.0, 0.0 };
var stilePlan = AppearanceTools.ComputeBoxMappingLayout(
    stileBox, null, 6.0, 24.0, "auto_long", "vertical", 0.0, true, true, null, null, 0, new Random(42));

// 1"x3"x20" Z-long drawer side: MappingType=4 maps Z to V on both YZ and XZ, so vertical source image needs 0 deg
double[] zRailBox = new[] { 0.0, 0.0, 0.0, 1.0 * IN2M, 3.0 * IN2M, 20.0 * IN2M };
var zRailPlan = AppearanceTools.ComputeBoxMappingLayout(
    zRailBox, null, 6.0, 24.0, "auto_long", "vertical", 0.0, true, true, null, null, 0, new Random(42));

bool fnPlusX = AppearanceTools.MatchesFaceNormalVector(new[] { 1.0, 0.0, 0.0 }, "±x");
bool fnMinusX = AppearanceTools.MatchesFaceNormalVector(new[] { -1.0, 0.0, 0.0 }, "±x");
bool fnPlusZ = AppearanceTools.MatchesFaceNormalVector(new[] { 0.0, 0.0, 1.0 }, "±x");

string fakeSwDir = @"C:\Program Files\Dassault Systemes\SOLIDWORKS 3DEXPERIENCE R2027x\SOLIDWORKS";
string p2mDefault = AppearanceTools.SelectVisualizeSafeImageP2mPath(fakeSwDir, null);
string p2mOverriddenWalnut = AppearanceTools.SelectVisualizeSafeImageP2mPath(fakeSwDir, "satin_walnut");
string p2mOverriddenMarble = AppearanceTools.SelectVisualizeSafeImageP2mPath(fakeSwDir, "marble_green");
string p2mOverriddenCotton = AppearanceTools.SelectVisualizeSafeImageP2mPath(fakeSwDir, "white_cotton");
bool migWalnutCustom = AppearanceTools.NeedsVisualizeTextureP2mMigration(
    fakeSwDir + @"\data\graphics\Materials\organic\wood\walnut\satin finished walnut 2d.p2m",
    @"D:\cad files\tyler project\textures\cumaru_slice_01.jpg",
    fakeSwDir);
bool migAlreadyTextureP2m = AppearanceTools.NeedsVisualizeTextureP2mMigration(
    fakeSwDir + @"\data\graphics\Materials\texture.p2m",
    @"D:\cad files\tyler project\textures\cumaru_slice_01.jpg",
    fakeSwDir);
bool migStockSwTexture = AppearanceTools.NeedsVisualizeTextureP2mMigration(
    fakeSwDir + @"\data\graphics\Materials\organic\wood\walnut\satin finished walnut 2d.p2m",
    @"Images\textures\organic\wood\walnut\satin finished walnut.jpg",
    fakeSwDir);
bool migNoImageSolid = AppearanceTools.NeedsVisualizeTextureP2mMigration(
    fakeSwDir + @"\data\graphics\Materials\solid\whitesolid.p2m",
    "",
    fakeSwDir);

return new
{
    ver_build = ver.Build,
    ver_rev = ver.Revision,
    abiMatchHit,
    abiUserMissIgnored,
    perm1,
    perm2,
    perm3,
    tile_x = tilePlan.XOffsetIn,
    tile_y = tilePlan.YOffsetIn,
    tile_rot = tilePlan.BodyRotationDeg,
    tile_seam = tilePlan.HasSeamU || tilePlan.HasSeamV,
    parquet_r0 = tileParquet0.BodyRotationDeg,
    parquet_r1 = tileParquet1.BodyRotationDeg,
    bad_tile_seam_u = badTilePlan.HasSeamU,
    bad_tile_coord = badTilePlan.SeamCoordUIn,
    tablePlane,
    anyTableSeam,
    stile_axis = stilePlan.ChosenGrainAxis3D,
    stile_rot = stilePlan.BodyRotationDeg,
    stile_yz_companion = stilePlan.NeedsYzSideFaceCompanion,
    stile_yz_rot = stilePlan.YzCompanionRotationDeg,
    stile_seam = stilePlan.HasSeamU || stilePlan.HasSeamV,
    zrail_axis = zRailPlan.ChosenGrainAxis3D,
    zrail_plane = zRailPlan.PrimaryPlane,
    zrail_rot = zRailPlan.BodyRotationDeg,
    zrail_yz_companion = zRailPlan.NeedsYzSideFaceCompanion,
    fnPlusX,
    fnMinusX,
    fnPlusZ,
    p2mDefault,
    p2mOverriddenWalnut,
    p2mOverriddenMarble,
    p2mOverriddenCotton,
    migWalnutCustom,
    migAlreadyTextureP2m,
    migStockSwTexture,
    migNoImageSolid
};
""".strip()

        reqs = [
            {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2024-11-05"}},
            {"jsonrpc": "2.0", "method": "notifications/initialized"},
            {
                "jsonrpc": "2.0",
                "id": 2,
                "method": "tools/call",
                "params": {
                    "name": "sw_execute_csharp",
                    "arguments": {"allow_disconnected": True, "code_body": code},
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 3,
                "method": "tools/call",
                "params": {
                    "name": "sw_inspect_helpers",
                    "arguments": {"domain": "Assembly", "filter": "SetComponentConfigurationAndDisplayState"},
                },
            },
        ]
        resps = self._run_rpc_sequence(reqs)
        by_id = {r["id"]: r for r in resps if "id" in r}
        self.assertFalse(by_id[2]["result"]["isError"], by_id[2]["result"]["content"][0]["text"])
        payload = json.loads(by_id[2]["result"]["content"][0]["text"])
        if payload.get("spilled") and payload.get("saved_full_output_path"):
            payload = json.loads(Path(payload["saved_full_output_path"]).read_text(encoding="utf-8"))
        res = payload["result"]

        self.assertGreater(res["ver_build"], 0, "AssemblyVersion('1.0.*') must produce a non-zero build number")
        self.assertTrue(res["abiMatchHit"])
        self.assertFalse(res["abiUserMissIgnored"])

        for p in (res["perm1"], res["perm2"], res["perm3"]):
            self.assertEqual(sorted(p), list(range(9)), f"Expected 1-to-1 permutation of 0..8 without replacement, got {p}")
        self.assertNotEqual(res["perm1"], res["perm2"])
        self.assertNotEqual(res["perm2"], res["perm3"])
        self.assertNotEqual(res["perm1"], res["perm3"])

        self.assertAlmostEqual(res["tile_x"], 0.5, places=4)
        self.assertAlmostEqual(res["tile_y"], -4.5, places=4)
        self.assertAlmostEqual(res["tile_rot"], 0.0, places=4)
        self.assertFalse(res["tile_seam"])
        self.assertAlmostEqual(res["parquet_r0"], 0.0, places=4)
        self.assertAlmostEqual(res["parquet_r1"], 90.0, places=4)
        self.assertTrue(res["bad_tile_seam_u"])
        self.assertAlmostEqual(res["bad_tile_coord"], 2.0, places=2)

        self.assertEqual(res["tablePlane"], "XZ")
        self.assertFalse(res["anyTableSeam"])

        self.assertEqual(res["stile_axis"], "Y")
        self.assertAlmostEqual(res["stile_rot"], 0.0, places=4)
        self.assertTrue(res["stile_yz_companion"])
        self.assertAlmostEqual(res["stile_yz_rot"], 90.0, places=4)
        self.assertFalse(res["stile_seam"])

        self.assertEqual(res["zrail_axis"], "Z")
        self.assertEqual(res["zrail_plane"], "YZ")
        self.assertAlmostEqual(res["zrail_rot"], 0.0, places=4)
        self.assertFalse(res["zrail_yz_companion"])

        self.assertTrue(res["fnPlusX"])
        self.assertTrue(res["fnMinusX"])
        self.assertFalse(res["fnPlusZ"])

        expected_tex_p2m = r"C:\Program Files\Dassault Systemes\SOLIDWORKS 3DEXPERIENCE R2027x\SOLIDWORKS\data\graphics\Materials\texture.p2m"
        self.assertEqual(res["p2mDefault"], expected_tex_p2m)
        self.assertEqual(res["p2mOverriddenWalnut"], expected_tex_p2m)
        self.assertEqual(res["p2mOverriddenMarble"], expected_tex_p2m)
        self.assertEqual(res["p2mOverriddenCotton"], expected_tex_p2m)
        self.assertTrue(res["migWalnutCustom"])
        self.assertFalse(res["migAlreadyTextureP2m"])
        self.assertFalse(res["migStockSwTexture"])
        self.assertFalse(res["migNoImageSolid"])

        self.assertFalse(by_id[3]["result"]["isError"], by_id[3]["result"]["content"][0]["text"])
        helper_text = by_id[3]["result"]["content"][0]["text"]
        self.assertIn("SetComponentConfigurationAndDisplayState", helper_text)

    def test_inspect_helpers_fast_supervisor_path_and_2kb_spill_guard(self) -> None:
        if not MCP_EXE.exists():
            raise unittest.SkipTest(f"MCP executable not built yet: {MCP_EXE}")

        with tempfile.TemporaryDirectory() as lock_td:
            t0 = time.monotonic()
            resps = self._run_rpc_sequence([
                {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2024-11-05"}},
                {"jsonrpc": "2.0", "method": "notifications/initialized"},
                {"jsonrpc": "2.0", "id": 2, "method": "tools/call", "params": {"name": "sw_inspect_helpers", "arguments": {"domain": "DocUi"}}},
                {"jsonrpc": "2.0", "id": 3, "method": "tools/call", "params": {"name": "sw_inspect_helpers", "arguments": {"domain": "Assembly"}}},
                {"jsonrpc": "2.0", "id": 4, "method": "tools/call", "params": {"name": "sw_inspect_helpers", "arguments": {"domain": "Sketch", "include_summaries": True}}},
                {"jsonrpc": "2.0", "id": 5, "method": "tools/call", "params": {"name": "sw_connect_status", "arguments": {"launch_if_closed": False}}},
            ], extra_env={"SOLIDWORKS_MCP_LOCK_DIR": lock_td})
            _ = time.monotonic() - t0
            by_id = {r["id"]: r for r in resps if "id" in r}

            # 1. Small unfiltered domain query (DocUi) returns compact signatures inline <= 2048 bytes (no spill needed)
            self.assertFalse(by_id[2]["result"]["isError"])
            docui_text = by_id[2]["result"]["content"][0]["text"]
            self.assertLessEqual(len(docui_text.encode("utf-8")), 2048)
            docui_payload = json.loads(docui_text)
            self.assertIn("signatures", docui_payload)
            self.assertTrue(any("OpenDocSilent" in s for s in docui_payload["signatures"]))
            self.assertTrue(any("RebuildAll" in s for s in docui_payload["signatures"]))

            # 2. Larger domain queries (>2 KB) spill cleanly via OutputSpillGuard instead of clipping at 8 KB
            self.assertFalse(by_id[3]["result"]["isError"])
            assy_text = by_id[3]["result"]["content"][0]["text"]
            self.assertLessEqual(len(assy_text.encode("utf-8")), 2048)
            assy_payload = json.loads(assy_text)
            self.assertTrue(assy_payload.get("spilled"), f"Expected >2KB spill for Assembly domain, got: {assy_payload}")
            full_assy = json.loads(Path(assy_payload["saved_full_output_path"]).read_text(encoding="utf-8"))
            self.assertIn("signatures", full_assy)
            self.assertTrue(any("AddDistanceMateIn" in s for s in full_assy["signatures"]))
            self.assertTrue(any("AddComponent" in s for s in full_assy["signatures"]))

            self.assertFalse(by_id[4]["result"]["isError"])
            sk_text = by_id[4]["result"]["content"][0]["text"]
            self.assertLessEqual(len(sk_text.encode("utf-8")), 2048)
            sk_payload = json.loads(sk_text)
            self.assertTrue(sk_payload.get("spilled"), f"Expected >2KB OutputSpillGuard spill for Sketch+summaries, got: {sk_payload}")
            full_sk = json.loads(Path(sk_payload["saved_full_output_path"]).read_text(encoding="utf-8"))
            self.assertIn("helpers", full_sk)
            self.assertTrue(any("CreatePolylineIn" in h["signature"] and h.get("summary") for h in full_sk["helpers"]))

            # 3. sw_inspect_helpers must NOT auto-claim the SOLIDWORKS session lock
            st_payload = json.loads(by_id[5]["result"]["content"][0]["text"])
            if st_payload.get("spilled") and st_payload.get("saved_full_output_path"):
                st_payload = json.loads(Path(st_payload["saved_full_output_path"]).read_text(encoding="utf-8"))
            self.assertFalse(st_payload["session_lock"]["is_locked"])


if __name__ == "__main__":
    unittest.main()

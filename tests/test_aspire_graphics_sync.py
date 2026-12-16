"""Offline unit tests for Aspire Graphics Sync config, STL parsing, and alignment math."""

from __future__ import annotations

import json
import math
import struct
import tempfile
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
CONFIG_PATH = REPO_ROOT / "scripts" / "heather_bookcase_graphics.json"
ENGINE_CS_PATH = REPO_ROOT / "scripts" / "AspireGraphicsSyncEngine.cs"
RUNNER_PS1_PATH = REPO_ROOT / "scripts" / "Sync-BookcaseAspireGraphics.ps1"


def write_binary_stl(path: Path, triangles: list[tuple[tuple[float, float, float], tuple[tuple[float, float, float], ...]]]) -> None:
    with path.open("wb") as fh:
        fh.write(b"UnitTestSTL".ljust(80, b"\x00"))
        fh.write(struct.pack("<I", len(triangles)))
        for normal, verts in triangles:
            fh.write(struct.pack("<3f", *normal))
            for vx, vy, vz in verts:
                fh.write(struct.pack("<3f", vx, vy, vz))
            fh.write(struct.pack("<H", 0))


def read_binary_stl_bounds(path: Path) -> tuple[list[float], list[float], int]:
    data = path.read_bytes()
    tri_count = struct.unpack_from("<I", data, 80)[0]
    self_min = [float("inf")] * 3
    self_max = [float("-inf")] * 3
    off = 84
    for _ in range(tri_count):
        off += 12  # skip normal
        for _ in range(3):
            vx, vy, vz = struct.unpack_from("<3f", data, off)
            off += 12
            for idx, val in enumerate((vx, vy, vz)):
                if val < self_min[idx]:
                    self_min[idx] = val
                if val > self_max[idx]:
                    self_max[idx] = val
        off += 2
    return self_min, self_max, tri_count


def det3(m: list[list[float]]) -> float:
    return (
        m[0][0] * (m[1][1] * m[2][2] - m[1][2] * m[2][1])
        - m[0][1] * (m[1][0] * m[2][2] - m[1][2] * m[2][0])
        + m[0][2] * (m[1][0] * m[2][1] - m[1][1] * m[2][0])
    )


class TestAspireGraphicsSync(unittest.TestCase):
    def test_required_files_and_config_schema(self) -> None:
        self.assertTrue(CONFIG_PATH.is_file())
        self.assertTrue(ENGINE_CS_PATH.is_file())
        self.assertTrue(RUNNER_PS1_PATH.is_file())

        cfg = json.loads(CONFIG_PATH.read_text(encoding="utf-8"))
        self.assertIn("part_path", cfg)
        self.assertIn("export_dir", cfg)
        self.assertIn("texture", cfg)
        self.assertEqual(cfg["texture"]["mapping_type"], 4)
        self.assertEqual(len(cfg["zones"]), 5)
        self.assertIn("Aspire - Door", {z["container_name"] for z in cfg["zones"]})

        modes = {z["alignment_mode"] for z in cfg["zones"]}
        self.assertEqual(
            modes,
            {"front_face_frame", "angled_corner_face", "stair_edge_stile", "rear_fence_top"},
        )

    def test_synthetic_binary_stl_roundtrip(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            stl_path = Path(tmp) / "probe.stl"
            write_binary_stl(
                stl_path,
                [
                    ((0.0, 0.0, 1.0), ((-1.0, 3.5, -2.0), (-0.5, 3.5, -2.0), (-0.5, 4.5, -1.5))),
                    ((0.0, 0.0, 1.0), ((-1.0, 3.5, -2.0), (-0.5, 4.5, -1.5), (-1.0, 4.5, -1.5))),
                ],
            )
            b_min, b_max, tri_count = read_binary_stl_bounds(stl_path)
            self.assertEqual(tri_count, 2)
            self.assertAlmostEqual(b_min[0], -1.0, places=5)
            self.assertAlmostEqual(b_min[1], 3.5, places=5)
            self.assertAlmostEqual(b_min[2], -2.0, places=5)
            self.assertAlmostEqual(b_max[0], -0.5, places=5)
            self.assertAlmostEqual(b_max[1], 4.5, places=5)
            self.assertAlmostEqual(b_max[2], -1.5, places=5)

    def test_angled_corner_orthonormal_basis_and_plane_tangency(self) -> None:
        # Normal from corner inner stiles[1]/[2]
        nx_raw, nz_raw = -0.678084, 0.734984
        norm = math.hypot(nx_raw, nz_raw)
        nx, nz = nx_raw / norm, nz_raw / norm
        T = [nz, 0.0, -nx]
        U = [0.0, 1.0, 0.0]
        N = [nx, 0.0, nz]
        R = [
            [T[0], U[0], N[0]],
            [T[1], U[1], N[1]],
            [T[2], U[2], N[2]],
        ]
        self.assertAlmostEqual(det3(R), 1.0, places=6)

        # Plane distance from (-0.7500, Y, 1.0785)
        d_plane = (-0.7500 * nx) + (1.0785 * nz)
        # Verify (12.7138, Y, 13.5000) lies on the exact same plane within 0.001 in
        d_other = (12.7138 * nx) + (13.5000 * nz)
        self.assertAlmostEqual(d_plane, d_other, places=3)

        # Verify rotated +Z STL normal equals outward face normal N
        r_normal = [R[0][2], R[1][2], R[2][2]]
        self.assertAlmostEqual(r_normal[0], nx, places=6)
        self.assertAlmostEqual(r_normal[1], 0.0, places=6)
        self.assertAlmostEqual(r_normal[2], nz, places=6)

    def test_stair_edge_three_island_y_placement(self) -> None:
        # Basis (-90 deg about +Y, det = +1)
        R = [
            [0.0, 0.0, -1.0],
            [0.0, 1.0, 0.0],
            [1.0, 0.0, 0.0],
        ]
        self.assertAlmostEqual(det3(R), 1.0, places=6)

        y_bot, y_top, y_shelf = 3.5000, 29.5000, 17.1250
        margin = 0.0488
        islands = [
            (0.0488, 3.0819),
            (12.1958, 18.7944),
            (27.8253, 30.8535),
        ]
        dy0 = (y_bot + margin) - islands[0][0]
        dy1 = y_shelf - 0.5 * (islands[1][0] + islands[1][1])
        dy2 = (y_top - margin) - islands[2][1]

        self.assertAlmostEqual(islands[0][0] + dy0, 3.5488, places=4)
        self.assertAlmostEqual(0.5 * (islands[1][0] + islands[1][1]) + dy1, 17.1250, places=4)
        self.assertAlmostEqual(islands[2][1] + dy2, 29.4512, places=4)

    def test_rear_fence_centering_math(self) -> None:
        x_left, x_right = -0.7500, 74.2379
        y_top = 29.5000
        z_mid = 0.5 * (-2.0000 + -1.2500)

        raw_min = (0.0122, 1.9969, -0.7989)
        raw_max = (74.9878, 7.9878, 0.7989)

        dx = 0.5 * ((x_left + x_right) - (raw_min[0] + raw_max[0]))
        dy = y_top - raw_min[1]
        dz = z_mid - 0.5 * (raw_min[2] + raw_max[2])

        self.assertAlmostEqual(raw_min[0] + dx, -0.74385, places=4)
        self.assertAlmostEqual(raw_max[0] + dx, 74.23175, places=4)
        self.assertAlmostEqual(raw_min[1] + dy, 29.5000, places=4)
        self.assertAlmostEqual(0.5 * ((raw_min[2] + dz) + (raw_max[2] + dz)), -1.6250, places=4)

    def test_rear_fence_back_to_back_mirror_math_and_winding(self) -> None:
        cfg = json.loads(CONFIG_PATH.read_text(encoding="utf-8"))
        self.assertIn("Toolpath Preview front.stl", cfg["ignored_files"])
        self.assertIn("Toolpath Preview corner.stl", cfg["ignored_files"])
        self.assertIn("rear fence revised.stl", cfg["ignored_files"])
        zones_by_name = {z["container_name"]: z for z in cfg["zones"]}
        self.assertEqual(zones_by_name["Aspire - Bookcase Front"]["file_name"], "book case front.stl")
        self.assertEqual(zones_by_name["Aspire - Bookcase Corner"]["file_name"], "book case corner.stl")
        rear_zone = [z for z in cfg["zones"] if z["alignment_mode"] == "rear_fence_top"][0]
        self.assertEqual(rear_zone["file_name"], "Toolpath Preview rear fence.stl")
        self.assertTrue(rear_zone["mirror_back_plane"])

        # Verify back-to-back mirror coordinates & right-handed winding
        z_mid = -1.6250
        z_mirror = 0.0000
        h_z = 1.2499
        # Front half triangle with +Z normal
        v0 = (10.0, 2.0, 0.5)
        v1 = (11.0, 2.0, 0.5)
        v2 = (10.0, 3.0, 0.8)

        def tx(pt: tuple[float, float, float], mirrored: bool) -> tuple[float, float, float]:
            z_sw = (z_mid - (pt[2] - z_mirror)) if mirrored else (z_mid + (pt[2] - z_mirror))
            return (pt[0], 29.5 + (pt[1] - 1.0046), z_sw)

        b0, b1, b2 = tx(v0, True), tx(v1, True), tx(v2, True)
        # Swapped order (b0, b2, b1) must yield -Z outward normal
        e1 = (b2[0] - b0[0], b2[1] - b0[1], b2[2] - b0[2])
        e2 = (b1[0] - b0[0], b1[1] - b0[1], b1[2] - b0[2])
        nz = e1[0] * e2[1] - e1[1] * e2[0]
        self.assertLess(nz, 0.0)
        self.assertAlmostEqual(z_mid - h_z, -2.8749, places=4)
        self.assertAlmostEqual(z_mid + h_z, -0.3751, places=4)

    def test_upper_frieze_flowers_recessed_region_math(self) -> None:
        cfg = json.loads(CONFIG_PATH.read_text(encoding="utf-8"))
        recessed_zones = {
            z["container_name"]: z["recessed_regions"]
            for z in cfg["zones"]
            if "recessed_regions" in z
        }
        self.assertEqual(set(recessed_zones.keys()), {"Aspire - Bookcase Front", "Aspire - Door"})
        self.assertEqual(len(recessed_zones["Aspire - Bookcase Front"]), 1)
        self.assertEqual(len(recessed_zones["Aspire - Door"]), 1)

        # Simulate upper_front_flower region: x in (75.9879, 104.6250), y > 68.6250, zPanel = 12.7500
        x_min, x_max, y_min, z_panel = 75.9879, 104.6250, 68.6250, 12.7500
        z_default = 13.5000

        def map_z(x_sw: float, y_sw: float, z_raw: float) -> float:
            if x_min < x_sw < x_max and y_sw > y_min:
                return z_panel + z_raw
            return z_default + z_raw

        # Flower back sits at Z = 12.7500; stiles and lower rails stay at Z = 13.5000
        self.assertAlmostEqual(map_z(89.0, 72.0, 0.0), 12.7500, places=4)
        self.assertAlmostEqual(map_z(75.0, 72.0, 0.0), 13.5000, places=4)
        self.assertAlmostEqual(map_z(89.0, 67.5, 0.0), 13.5000, places=4)

    def test_bubinga_panel_strips_config_and_legacy_fallback(self) -> None:
        cfg = json.loads(CONFIG_PATH.read_text(encoding="utf-8"))
        tex = cfg["texture"]
        self.assertEqual(tex["mode"], "panel_strips")
        self.assertTrue(tex["legacy_texture_path"].lower().endswith("bubinga-1000x500-1.jpg"))
        self.assertTrue(tex["panel_output_dir"])
        default_min_w = float(tex["panel_min_width_in"])
        default_max_w = float(tex["panel_max_width_in"])
        self.assertEqual((default_min_w, default_max_w), (4.0, 6.0))

        sheets = tex["panel_sheets"]
        self.assertEqual(len(sheets), 3)
        total_panels = 0
        long_full_width_panels = 0
        for sheet in sheets:
            dpi = float(sheet["dpi_px_per_in"])
            min_w = float(sheet.get("min_width_in", default_min_w))
            max_w = float(sheet.get("max_width_in", default_max_w))
            y0, y1 = sheet["y_range"]
            crop_h = y1 - y0 + 1
            for x0, x1 in sheet["x_ranges"]:
                crop_w = x1 - x0 + 1
                width_in = max(min_w, min(max_w, crop_w / dpi))
                height_in = width_in * (crop_h / crop_w)
                self.assertGreaterEqual(width_in, min_w)
                self.assertLessEqual(width_in, 6.0)
                if width_in >= 3.95 and height_in >= 120.0:
                    long_full_width_panels += 1
                total_panels += 1
        self.assertEqual(total_panels, 33)
        self.assertGreaterEqual(long_full_width_panels, 8)

    def test_solid_bubinga_scope_and_pca_primary_axis_math(self) -> None:
        cfg = json.loads(CONFIG_PATH.read_text(encoding="utf-8"))
        solid = cfg["solid_bubinga"]
        self.assertTrue(solid["enabled"])

        glue_ups = {g["body_name"]: g for g in solid["glue_up_bodies"]}
        self.assertEqual(
            set(glue_ups.keys()),
            {
                "table top",
                "left cover panel",
                "door panel horizontal top",
                "door bottom rail",
                "door middle rail Combine",
                "split cover panels[1]",
                "split cover panels[2]",
            },
        )
        self.assertEqual(glue_ups["table top"]["panel_count"], 3)
        self.assertEqual(glue_ups["left cover panel"]["panel_count"], 3)
        self.assertEqual(glue_ups["door middle rail Combine"]["panel_count"], 3)
        self.assertEqual(glue_ups["split cover panels[1]"]["orientation"], "xy_horizontal")
        self.assertEqual(glue_ups["split cover panels[2]"]["orientation"], "xy_horizontal")

        single_names = {s["body_name"] for s in solid["single_bodies"]}
        self.assertEqual(len(single_names), 21)
        # Ensure non-Bubinga species bodies are never targeted
        for protected in (
            "door panels[1]",
            "door panels[2]",
            "tall shelves[2]",
            "low shelves[1]",
            "inner shelves[1]",
            "closet side left",
            "drawer front",
            "low wall structure",
        ):
            self.assertNotIn(protected, single_names)
            self.assertNotIn(protected, glue_ups)

        cleanup = set(solid["cleanup_features"])
        for req_feat in ("top filler", "table top", "left cover panel", "face frame rails", "face frame stiles"):
            self.assertIn(req_feat, cleanup)

        # Verify 2D XY PCA primary axis recovers a tilted -22.65 deg bar cleanly
        target_deg = -22.65
        rad = math.radians(target_deg)
        pts = []
        for u in (-12.0, -6.0, 0.0, 6.0, 12.0):
            for v in (-4.0, 0.0, 4.0):
                pts.append((u * math.cos(rad) - v * math.sin(rad), u * math.sin(rad) + v * math.cos(rad)))
        mx = sum(p[0] for p in pts) / len(pts)
        my = sum(p[1] for p in pts) / len(pts)
        cxx = sum((p[0] - mx) ** 2 for p in pts) / len(pts)
        cxy = sum((p[0] - mx) * (p[1] - my) for p in pts) / len(pts)
        cyy = sum((p[1] - my) ** 2 for p in pts) / len(pts)
        pca_deg = math.degrees(0.5 * math.atan2(2.0 * cxy, cxx - cyy))
        self.assertAlmostEqual(pca_deg, target_deg, places=4)

    def test_grain_orientation_classification_and_cli_flags(self) -> None:
        def classify_vertical(grain_mode: str, alignment_mode: str, span_xyz: tuple[float, float, float], thresh: float = 1.05) -> bool:
            if grain_mode == "vertical":
                return True
            if grain_mode == "horizontal":
                return False
            sx, sy, sz = span_xyz
            span_horiz = math.hypot(sx, sz) if alignment_mode == "angled_corner_face" else sx
            return sy > thresh * span_horiz

        # Stiles / vertical moldings -> vertical
        self.assertTrue(classify_vertical("auto", "front_face_frame", (4.0, 26.0, 0.5)))
        self.assertTrue(classify_vertical("auto", "angled_corner_face", (2.5, 25.7, 2.7)))
        self.assertTrue(classify_vertical("vertical", "stair_edge_stile", (0.2, 3.0, 3.0)))

        # Rails / friezes / recessed flowers / rear fence -> horizontal
        self.assertFalse(classify_vertical("auto", "front_face_frame", (28.0, 6.0, 0.5)))
        self.assertFalse(classify_vertical("auto", "front_face_frame", (14.5, 6.2, 1.24)))
        self.assertFalse(classify_vertical("auto", "angled_corner_face", (7.0, 3.5, 7.6)))
        self.assertFalse(classify_vertical("horizontal", "rear_fence_top", (75.0, 6.0, 2.5)))

        ps1_text = RUNNER_PS1_PATH.read_text(encoding="utf-8")
        self.assertIn("$RetextureOnly", ps1_text)
        self.assertIn("$TextureMode", ps1_text)
        self.assertIn("legacy_single", ps1_text)
        self.assertIn("$RandomSeed", ps1_text)

    def test_documentation_and_workspace_skill_present(self) -> None:
        doc_path = REPO_ROOT / "AspireGraphicsSync.md"
        readme_path = REPO_ROOT / "README.md"
        skill_path = REPO_ROOT / ".agents" / "skills" / "aspire-graphics-sync" / "SKILL.md"

        self.assertTrue(doc_path.is_file())
        self.assertTrue(readme_path.is_file())
        self.assertTrue(skill_path.is_file())

        doc_text = doc_path.read_text(encoding="utf-8")
        self.assertIn("-RetextureOnly", doc_text)
        self.assertIn("legacy_single", doc_text)
        self.assertIn("alignment_mode", doc_text)

        readme_text = readme_path.read_text(encoding="utf-8")
        self.assertIn("AspireGraphicsSync.md", readme_text)

        skill_text = skill_path.read_text(encoding="utf-8")
        self.assertTrue(skill_text.startswith("---\nname: aspire-graphics-sync\ndescription:"))
        self.assertIn("RunFromJson", skill_text)

    def test_glue_up_tone_matching_rejects_pale_and_dark_mix(self) -> None:
        import random

        cfg = json.loads(CONFIG_PATH.read_text(encoding="utf-8"))
        tex = cfg["texture"]
        min_luma = float(tex["glue_up_luma_min"])
        max_luma = float(tex["glue_up_luma_max"])
        max_luma_spread = float(tex["max_glue_up_luma_spread"])
        max_tone_dist = float(tex["max_glue_up_tone_distance"])
        self.assertGreaterEqual(min_luma, 56.0)
        self.assertLessEqual(max_luma, 96.0)
        self.assertLess(min_luma, max_luma)
        self.assertLessEqual(max_luma_spread, 15.0)
        self.assertGreater(float(tex["glue_up_tone_harmonize"]), 0.0)

        # Representative measured (R, G, B, luma) boards across sheets 1-3 (including pale sapwood & dark outliers)
        boards = [
            (119.4, 50.1, 42.5, 70.0),
            (192.4, 93.0, 76.7, 120.9),
            (86.9, 28.0, 31.8, 46.0),
            (142.9, 62.9, 49.3, 85.3),
            (106.5, 44.6, 53.8, 64.1),
            (171.2, 83.4, 70.4, 108.2),
            (100.9, 39.7, 48.8, 59.0),
            (124.8, 54.2, 45.1, 74.3),
            (131.1, 58.0, 47.4, 78.7),
        ]
        heartwood = [b for b in boards if min_luma <= b[3] <= max_luma]

        def tone_dist(a: tuple[float, float, float, float], b: tuple[float, float, float, float]) -> float:
            return math.sqrt(
                2.0 * (a[3] - b[3]) ** 2
                + 0.5 * ((a[0] - b[0]) ** 2 + (a[1] - b[1]) ** 2 + (a[2] - b[2]) ** 2)
            )

        valid_groups = []
        for idx, anchor in enumerate(heartwood):
            others = sorted([b for j, b in enumerate(heartwood) if j != idx], key=lambda b: tone_dist(anchor, b))
            grp = [anchor, others[0], others[1]]
            spread = max(b[3] for b in grp) - min(b[3] for b in grp)
            pair_d = max(tone_dist(grp[i], grp[j]) for i in range(3) for j in range(i + 1, 3))
            if spread <= max_luma_spread and pair_d <= max_tone_dist:
                valid_groups.append(grp)

        self.assertGreater(len(valid_groups), 0)
        rng = random.Random(123)
        for _ in range(50):
            picked = rng.choice(valid_groups)
            lumas = [b[3] for b in picked]
            self.assertLessEqual(max(lumas) - min(lumas), max_luma_spread)
            self.assertGreaterEqual(min(lumas), min_luma)
            self.assertLessEqual(max(lumas), max_luma)


if __name__ == "__main__":
    unittest.main()

"""Offline checks for the 24-rule QA report, series consistency, export parsing and layouts.

Pure standard library: imports the GeoCarto Python package directly, no ArcGIS Pro needed.
"""

import pathlib
import struct
import sys
import tempfile

ROOT = pathlib.Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "addin" / "ArcGISProMCP" / "GeoCarto" / "python"))

from geocarto_pro import cartography_rules as cr  # noqa: E402
from geocarto_pro import export_check  # noqa: E402
from geocarto_pro import map_qa_checker as qa  # noqa: E402


SPEC = {
    "export_dpi": 300,
    "title": "研究区概况",
    "font": "SimSun",
    "journal": True,
    "source_note": "CLCD 2020",
    "crs_note": "WKID 102012",
    "export": {"format": "pdf", "dpi": 600},
    "figure_title": "caption_below",
    "titles": ["(a) 2016", "(b) 2020", "(c) 2024"],
    "colors": [[30, 80, 160], [60, 140, 200], [200, 200, 200]],
}
LAYOUT_META = {
    "fill_ratio": 0.8,
    "page_mm": [150.0, 106.0],
    "elements": [
        {"name": "legend", "kind": "legend", "rect": [100.0, 10.0, 30.0, 20.0],
         "items": ["2016", "2020", "2024"]},
        {"name": "scale", "kind": "scalebar", "rect": [10.0, 10.0, 30.0, 5.0],
         "map_frame": "main"},
        {"name": "main", "kind": "map_frame", "rect": [10.0, 20.0, 120.0, 80.0], "map": "Map"},
        {"name": "title", "kind": "text", "rect": [10.0, 95.0, 80.0, 8.0],
         "text": "(a) 2016", "font_name": "SimSun", "font_size_pt": 9.0},
    ],
    "overlap_ratio": 0.02,
    "broken_sources": [],
}
PROFILE = {
    "width_mm": 150.0,
    "figure_title": "caption_below",
    "final_font_pt": {"legend_item": 7.0, "panel_heading": 9.0},
    "export": {"formats": ["pdf", "png"]},
}


def test_qa_rule_count_and_missing_is_not_pass():
    assert len(qa.QA_RULES) == 24
    report = qa.run_map_qa({"export_dpi": 300, "font": "SimSun"}, {})
    assert report["passed"] is True or report["fail_count"] > 0
    assert "QA02_MIN_FONT_SIZE" in report["missing"]
    assert "QA05_TEXT_OVERFLOW" in report["missing"]
    assert "QA08_BROKEN_SOURCES" in report["missing"]
    assert report["complete"] is False
    assert "score" not in report and "coverage" not in report
    assert "缺数据" in qa.format_qa_markdown(report)


def test_qa_full_figure_passes_with_manual_compliance():
    report = qa.run_map_qa(SPEC, LAYOUT_META, PROFILE)
    assert report["failed"] == []
    assert report["passed"] is True
    assert "QA19_COMPLIANCE" in report["manual"]
    assert report["complete"] is False
    assert report["checks"][0]["status"] == "pass"  # width 150 matches profile


def test_qa_font_size_and_bounds_fail():
    meta = dict(LAYOUT_META, font_sizes_pt=[6.5, 9.0])
    report = qa.run_map_qa(SPEC, meta, PROFILE)
    assert "QA02_MIN_FONT_SIZE" in report["failed"]
    bad = dict(LAYOUT_META, elements=[
        {"name": "legend", "kind": "legend", "rect": [140.0, 10.0, 30.0, 20.0]},
        {"name": "main", "kind": "map_frame", "rect": [10.0, 20.0, 120.0, 80.0], "map": "Map"},
    ])
    report2 = qa.run_map_qa(SPEC, bad, PROFILE)
    assert "QA07_ELEMENT_IN_BOUNDS" in report2["failed"]


def test_qa_series_and_consistency():
    series = [
        {"name": "2016", "extent": [0, 0, 100, 100], "breaks": [0, 1, 2], "colors": [[1, 2, 3], [4, 5, 6]]},
        {"name": "2020", "extent": [0, 0, 100, 100], "breaks": [0, 1, 2], "colors": [[1, 2, 3], [4, 5, 6]]},
    ]
    report = qa.run_map_qa(dict(SPEC, series=series), LAYOUT_META, PROFILE)
    assert report["checks"][16]["id"] == "QA17_SERIES_EXTENT"
    assert report["checks"][16]["status"] == "pass"
    assert report["checks"][17]["status"] == "pass"
    changed = [series[0], dict(series[1], extent=[0, 0, 200, 100], breaks=[0, 2, 3])]
    result = qa.check_series_consistency(changed)
    assert result["ok"] is False
    fields = {item["field"] for item in result["differences"]}
    assert fields == {"extent", "breaks"}


def test_export_check_pdf_and_png():
    pdf = (b"%PDF-1.4\n1 0 obj << /Type /Page /MediaBox [0 0 425.2 300.5] >>\n"
           b"<< /BaseFont /TimesNewRomanPSMT /FontFile2 5 0 R >>\n%%EOF")
    with tempfile.TemporaryDirectory() as folder:
        path = pathlib.Path(folder) / "figure.pdf"
        path.write_bytes(pdf)
        info = export_check.inspect_export(str(path))
        assert info["format"] == "pdf"
        assert info["fonts"] == ["TimesNewRomanPSMT"]
        assert info["fonts_embedded"] is True and info["has_type3"] is False
        assert info["page_mm"][0] == 150.0
        spec = dict(SPEC, export=export_check.export_qa_spec(info))
        report = qa.run_map_qa(spec, LAYOUT_META, PROFILE)
        assert "QA24_PDF_FONTS" not in report["failed"]

        png_path = pathlib.Path(folder) / "figure.png"
        ihdr = struct.pack(">IIBBBBB", 1200, 848, 8, 2, 0, 0, 0)
        png = (b"\x89PNG\r\n\x1a\n" + struct.pack(">I", len(ihdr)) + b"IHDR" + ihdr
               + b"\x00\x00\x00\x00" + b"\x00\x00\x00\x00IEND\x00\x00\x00\x00")
        png_path.write_bytes(png)
        info2 = export_check.inspect_export(str(png_path), placed_width_mm=150.0)
        assert info2["pixel_size"] == [1200, 848]
        assert abs(info2["effective_dpi"] - 203.2) < 0.2


def test_small_multiples_fit_journal_widths():
    for page in ((150.0, 100.0), (160.0, 100.0), (75.0, 53.0)):
        out = cr.plan_small_multiples(
            3, region_aspect=1.0, titles=["2016", "2020", "2024"], page_mm=page)
        assert out["grid"]["panel_width_mm"] > 0
        for item in out["panels"] + out["legends"] + out["scalebars"] + out["north_arrows"]:
            x, y, w, h = item["rect"]
            assert w > 0 and h > 0 and x >= -1e-6 and y >= -1e-6, (page, item)
            assert x + w <= page[0] + 1e-6 and y + h <= page[1] + 1e-6, (page, item)


def test_study_area_layout_scales_down_to_single_column():
    out = cr.plan_study_area_layout("triple", page_mm=(75.0, 53.0))
    assert out["page_mm"] == [75.0, 53.0]
    for panel in out["panels"]:
        assert panel["rect"][2] > 0 and panel["rect"][3] > 0


def test_publication_profiles_are_valid():
    profile = cr.get_publication_profile("journal_double")
    assert profile["page_mm"] == [150.0, 106.0]
    assert profile["final_font_pt"]["legend_item"] == 7.0
    try:
        cr.get_publication_profile("missing_profile")
    except cr.CartographyRulesError:
        pass
    else:
        raise AssertionError("unknown profile must raise CartographyRulesError")


if __name__ == "__main__":
    for name, func in list(globals().items()):
        if name.startswith("test_") and callable(func):
            func()
    print("OK -- 24-rule QA, consistency, export parsing and layout checks")

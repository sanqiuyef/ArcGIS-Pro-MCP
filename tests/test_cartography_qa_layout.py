"""Offline checks for the QA report shape and small-page layout planning.

Pure standard library: imports the GeoCarto Python package directly, no ArcGIS Pro needed.
"""

import pathlib
import sys

ROOT = pathlib.Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "addin" / "ArcGISProMCP" / "GeoCarto" / "python"))

from geocarto_pro import cartography_rules as cr  # noqa: E402
from geocarto_pro import map_qa_checker as qa  # noqa: E402


SPEC = {
    "export_dpi": 300,
    "title": "研究区概况",
    "font": "SimSun",
    "journal": True,
    "source_note": "CLCD 2020",
    "crs_note": "WKID 102012",
}
LAYOUT_META = {
    "fill_ratio": 0.8,
    "page_mm": [150.0, 100.0],
    "elements": {"legend": [100.0, 10.0, 30.0, 20.0], "scale": [10.0, 10.0, 30.0, 5.0]},
    "overlap_ratio": 0.02,
}


def test_qa_missing_layout_is_unchecked_not_passed():
    report = qa.run_map_qa(SPEC)
    assert report["passed"] is False
    assert report["complete"] is False
    assert report["missing"] == [
        "QA09_FRAME_FILL_RATIO",
        "QA10_ELEMENT_IN_BOUNDS",
        "QA11_ELEMENT_NON_OVERLAP",
        "QA12_DATA_OVERLAP_RATIO",
    ]
    assert "score" not in report and "coverage" not in report
    assert "缺数据" in qa.format_qa_markdown(report)


def test_qa_full_layout_passes():
    report = qa.run_map_qa(SPEC, LAYOUT_META)
    assert report["passed"] is True
    assert report["failed"] == [] and report["missing"] == []


def test_qa_out_of_bounds_fails():
    meta = dict(LAYOUT_META, elements={
        "legend": [140.0, 10.0, 30.0, 20.0],
        "scale": [146.0, 10.0, 10.0, 5.0],
    })
    report = qa.run_map_qa(SPEC, meta)
    assert report["passed"] is False
    assert "QA10_ELEMENT_IN_BOUNDS" in report["failed"]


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
    test_qa_missing_layout_is_unchecked_not_passed()
    test_qa_full_layout_passes()
    test_qa_out_of_bounds_fails()
    test_small_multiples_fit_journal_widths()
    test_study_area_layout_scales_down_to_single_column()
    test_publication_profiles_are_valid()
    print("OK -- QA report shape and small-page layout planning")

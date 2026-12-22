"""The Cartography tools must stay wired to C# commands in the add-in.

The add-in is what serves the merged catalog over HTTP. A tool listed in the
catalog whose name is not registered by a CommandRouter.Register / RegisterAsync
call would be accepted by tools/list and fail only when called.
"""

import pathlib
import re

ROOT = pathlib.Path(__file__).resolve().parents[1]
CARTOGRAPHY = {
    # GeoCarto C# Pro SDK operations
    "assemble_academic_layout",
    "assemble_multipanel_layout",
    "inspect_layout",
    "tweak_layout_element",
    "batch_tweak_layout",
    "add_layout_picture_card",
    "save_layout_template",
    "style_layer",
    "create_layout_from_template",
    "ensure_project",
    "add_layer_styled",
    # GeoCarto offline Python cartography engine
    "classify_values",
    "get_thematic_preset",
    "get_landcover_table",
    "sample_palette",
    "run_map_qa",
    "academic_preflight",
    "check_figure_consistency",
    "inspect_raster_symbology",
    "cloud_cache_stats",
    "optimize_layout",
    "render_academic_map",
    "list_academic_templates",
    "analyze_water_context",
    "plan_multipanel_layout",
    "get_spatial_stats_symbology",
    "discover_local_data",
    "fetch_admin_boundary",
    "analyze_spatiotemporal_evolution",
    "generate_terrain_profile",
}


def csharp_commands():
    names = set()
    for path in (ROOT / "addin" / "ArcGISProMCP" / "Commands").glob("*.cs"):
        text = path.read_text(encoding="utf-8")
        names.update(re.findall(
            r'CommandRouter\.Register(?:Async)?\(\s*"([a-z_0-9]+)"', text))
        if path.name == "GeoCartoPythonCommands.cs":
            names.update(re.findall(r'\bAdd\("([a-z_0-9]+)",', text))
    return names


def test_cartography_tools_have_csharp_commands():
    missing = sorted(CARTOGRAPHY - csharp_commands())
    assert not missing, f"Cartography tools without a C# command: {missing}"


def test_geocarto_sources_are_present():
    folder = ROOT / "addin" / "ArcGISProMCP" / "GeoCarto"
    for name in ("ProOperations.cs", "AcademicLayoutBuilder.cs",
                 "MultipanelLayoutBuilder.cs", "LayoutEditEngine.cs"):
        assert (folder / name).is_file(), name
    wrapper = ROOT / "addin" / "ArcGISProMCP" / "Commands" / "GeoCartoCommands.cs"
    assert wrapper.is_file()


def test_geocarto_python_engine_is_kept_for_reference():
    package = ROOT / "addin" / "ArcGISProMCP" / "GeoCarto" / "python" / "geocarto_pro"
    assert (package / "mcp_server.py").is_file()
    for asset in ("academic-templates.json", "cartography-rules.json",
                  "china-water-context.json", "journal-presets.json",
                  "publication-profiles.json"):
        assert (package / "assets" / asset).is_file(), asset
    csproj = (ROOT / "addin" / "ArcGISProMCP" / "ArcGISProMCP.csproj").read_text(
        encoding="utf-8")
    # Runtime is pure C#: the Python engine is kept as source reference only and is not embedded.
    assert r"geocarto_pro\*.py" not in csproj
    assert "python\geocarto_pro\assets\*.json" in csproj


if __name__ == "__main__":
    test_cartography_tools_have_csharp_commands()
    test_geocarto_sources_are_present()
    test_geocarto_python_engine_is_kept_for_reference()
    print(f"OK -- {len(CARTOGRAPHY)} cartography commands registered in C#")

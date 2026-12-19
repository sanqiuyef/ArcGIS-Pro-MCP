"""The Cartography tools must stay wired to C# commands in the add-in.

The add-in is what serves the merged catalog over HTTP. A tool listed in the
catalog whose name is not registered by a CommandRouter.Register / RegisterAsync
call would be accepted by tools/list and fail only when called.
"""

import pathlib
import re

ROOT = pathlib.Path(__file__).resolve().parents[1]
CARTGRAPHY = {
    "assemble_academic_layout",
    "assemble_multipanel_layout",
    "inspect_layout",
    "tweak_layout_element",
    "batch_tweak_layout",
    "add_layout_picture_card",
    "save_layout_template",
    "style_layer",
    "create_layout_from_template",
}


def csharp_commands():
    names = set()
    for path in (ROOT / "addin" / "ArcGISProMCP" / "Commands").glob("*.cs"):
        text = path.read_text(encoding="utf-8")
        names.update(re.findall(r'CommandRouter\.Register(?:Async)?\(\s*"([a-z_0-9]+)"', text))
    return names


def test_cartography_tools_have_csharp_commands():
    missing = sorted(CARTGRAPHY - csharp_commands())
    assert not missing, f"Cartography tools without a C# command: {missing}"


def test_geocarto_sources_are_present():
    folder = ROOT / "addin" / "ArcGISProMCP" / "GeoCarto"
    for name in ("ProOperations.cs", "AcademicLayoutBuilder.cs",
                 "MultipanelLayoutBuilder.cs", "LayoutEditEngine.cs"):
        assert (folder / name).is_file(), name
    wrapper = ROOT / "addin" / "ArcGISProMCP" / "Commands" / "GeoCartoCommands.cs"
    assert wrapper.is_file()


if __name__ == "__main__":
    test_cartography_tools_have_csharp_commands()
    test_geocarto_sources_are_present()
    print(f"OK -- {len(CARTGRAPHY)} cartography commands registered in C#")

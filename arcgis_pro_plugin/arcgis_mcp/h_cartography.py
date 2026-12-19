# -*- coding: utf-8 -*-
"""Academic cartography commands (implemented by the ArcGIS Pro MCP add-in).

The layout assembly, in-place tweak and advanced styling tools come from
GeoCarto-Pro's Pro SDK operations and run inside the C# add-in. They are
registered here only so the command registry stays complete for
``get_capabilities``; the all-Python bridge cannot run them.
"""

from .registry import command

GROUP = "cartography"


def _addin_only(name):
    raise NotImplementedError(
        "'{}' is implemented by the ArcGIS Pro MCP add-in. Install or enable "
        "the add-in to use it.".format(name)
    )


@command("assemble_academic_layout", GROUP)
def assemble_academic_layout(params):
    """Assemble a native academic layout with neatline and surrounds."""
    _addin_only("assemble_academic_layout")


@command("assemble_multipanel_layout", GROUP)
def assemble_multipanel_layout(params):
    """Assemble a multi-panel academic layout."""
    _addin_only("assemble_multipanel_layout")


@command("inspect_layout", GROUP)
def inspect_layout(params):
    """Inspect a layout element by element with its native styling."""
    _addin_only("inspect_layout")


@command("tweak_layout_element", GROUP)
def tweak_layout_element(params):
    """Edit one existing layout element in place."""
    _addin_only("tweak_layout_element")


@command("batch_tweak_layout", GROUP)
def batch_tweak_layout(params):
    """Apply several in-place layout edits in one transaction."""
    _addin_only("batch_tweak_layout")


@command("add_layout_picture_card", GROUP)
def add_layout_picture_card(params):
    """Embed a local image on a layout at a millimetre rectangle."""
    _addin_only("add_layout_picture_card")


@command("save_layout_template", GROUP)
def save_layout_template(params):
    """Save a live layout as a reusable .pagx template."""
    _addin_only("save_layout_template")


@command("style_layer", GROUP)
def style_layer(params):
    """Apply an academic CIM style to a layer."""
    _addin_only("style_layer")


@command("create_layout_from_template", GROUP)
def create_layout_from_template(params):
    """Create a layout from a .pagx template or a blank page."""
    _addin_only("create_layout_from_template")

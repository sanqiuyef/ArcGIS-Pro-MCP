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


@command("ensure_project", GROUP)
def ensure_project(params):
    """Open an existing .aprx or create one if missing."""
    _addin_only("ensure_project")


@command("add_layer_styled", GROUP)
def add_layer_styled(params):
    """Add a map layer with transparency, blend mode and position options."""
    _addin_only("add_layer_styled")


@command("classify_values", GROUP)
def classify_values(params):
    """Skew-aware adaptive breaks for a numeric sample."""
    _addin_only("classify_values")


@command("get_thematic_preset", GROUP)
def get_thematic_preset(params):
    """Resolve a thematic map preset by ID or alias."""
    _addin_only("get_thematic_preset")


@command("get_landcover_table", GROUP)
def get_landcover_table(params):
    """Land-cover classes as unique-value colour rows."""
    _addin_only("get_landcover_table")


@command("sample_palette", GROUP)
def sample_palette(params):
    """Interpolate a publication palette to N RGB classes."""
    _addin_only("sample_palette")


@command("run_map_qa", GROUP)
def run_map_qa(params):
    """Run the academic cartography QA rules."""
    _addin_only("run_map_qa")


@command("cloud_cache_stats", GROUP)
def cloud_cache_stats(params):
    """Inspect the GeoCarto raster hot-cache directory."""
    _addin_only("cloud_cache_stats")


@command("optimize_layout", GROUP)
def optimize_layout(params):
    """Collision-free journal layout placement."""
    _addin_only("optimize_layout")


@command("render_academic_map", GROUP)
def render_academic_map(params):
    """Plan or render an academic figure."""
    _addin_only("render_academic_map")


@command("list_academic_templates", GROUP)
def list_academic_templates(params):
    """List GeoCarto academic templates and composite presets."""
    _addin_only("list_academic_templates")


@command("analyze_water_context", GROUP)
def analyze_water_context(params):
    """Detect coastal/lake context and recommend basemaps."""
    _addin_only("analyze_water_context")


@command("plan_multipanel_layout", GROUP)
def plan_multipanel_layout(params):
    """Plan multi-panel academic layouts."""
    _addin_only("plan_multipanel_layout")


@command("get_spatial_stats_symbology", GROUP)
def get_spatial_stats_symbology(params):
    """Return CIM symbology for spatial statistics and rivers."""
    _addin_only("get_spatial_stats_symbology")


@command("discover_local_data", GROUP)
def discover_local_data(params):
    """Find offline GIS datasets and custom COG catalogs."""
    _addin_only("discover_local_data")


@command("fetch_admin_boundary", GROUP)
def fetch_admin_boundary(params):
    """Fetch Chinese administrative boundaries from DataV."""
    _addin_only("fetch_admin_boundary")


@command("analyze_spatiotemporal_evolution", GROUP)
def analyze_spatiotemporal_evolution(params):
    """Analyze multi-period spatial evolution."""
    _addin_only("analyze_spatiotemporal_evolution")


@command("generate_terrain_profile", GROUP)
def generate_terrain_profile(params):
    """Generate an A-A' terrain profile."""
    _addin_only("generate_terrain_profile")


@command("academic_preflight", GROUP)
def academic_preflight(params):
    """Inspect a live layout and run the 24 academic cartography QA rules."""
    _addin_only("academic_preflight")


@command("check_figure_consistency", GROUP)
def check_figure_consistency(params):
    """Compare extent, breaks and colors across a figure series."""
    _addin_only("check_figure_consistency")

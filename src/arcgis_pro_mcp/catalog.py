"""The MCP tool catalog -- one entry per bridge command.

This is the single source of truth for the tools exposed to AI assistants.
``server.py`` turns each entry into a real MCP tool, so adding a capability is
a handler in ``arcgis_pro_plugin/arcgis_mcp/`` plus one entry here.
"""

from dataclasses import dataclass, field
from typing import Any, Dict, List

REQUIRED = object()


@dataclass
class Param:
    name: str
    type: str = "str"
    default: Any = REQUIRED
    description: str = ""

    @property
    def required(self) -> bool:
        return self.default is REQUIRED


@dataclass
class Tool:
    name: str
    group: str
    description: str
    params: List[Param] = field(default_factory=list)
    returns_image: bool = False
    destructive: bool = False


def P(name, type="str", default=REQUIRED, description=""):
    return Param(name, type, default, description)


def T(name, group, description, *params, returns_image=False, destructive=False):
    return Tool(name, group, description, list(params),
                returns_image=returns_image, destructive=destructive)


MAP_NAME = P("map_name", "str", None, "Map to act on; defaults to the active map.")
LAYER = P("layer_name", "str", REQUIRED,
          "Layer or table name as shown by get_layers, or a full dataset path.")

CATALOG: List[Tool] = [

    # --- session / project ---------------------------------------------------
    T("ping", "Session",
      "Check that the ArcGIS Pro bridge is reachable and see which project it "
      "is attached to."),

    T("get_capabilities", "Session",
      "List every command the connected bridge supports, grouped by area. Use "
      "this to discover functionality beyond the named tools."),

    T("diagnose", "Session",
      "Self-check the connection: ArcGIS Pro version, licence, open project, "
      "active map, open map view and write access. Run this first when "
      "something does not work."),

    T("get_arcgis_info", "Session",
      "ArcGIS Pro version, licence level, available extensions and the current "
      "project path."),

    T("get_project_info", "Session",
      "Project paths, default geodatabase and toolbox, maps, layouts, folder "
      "and database connections."),

    T("project_snapshot", "Session",
      "FAST orientation in one call: project paths, maps, layouts, active view and "
      "a compact layer list (name/visibility/type). Prefer this over calling "
      "get_project_info + get_layers + get_active_context separately.",
      P("map_name", "str", None, "Map whose layers to return; defaults to the active/first map."),
      P("include_basemap", "bool", False, "Include basemap layers.")),

    T("save_project", "Session",
      "Save the ArcGIS Pro project (.aprx), or save a copy elsewhere.",
      P("save_as_path", "str", None,
        "Optional path for a copy; the open project is left untouched.")),

    T("list_maps", "Session",
      "List all maps and scenes with coordinate system and layer counts."),

    T("create_map", "Session",
      "Create a new map or scene in the project.",
      P("name", "str", REQUIRED, "Name for the new map."),
      P("map_type", "str", "MAP", "MAP or SCENE."),
      P("epsg", "int", None, "Optional coordinate system WKID, e.g. 32647."),
      P("basemap", "str", None, "Optional basemap to add, e.g. 'Topographic'.")),

    T("remove_map", "Session",
      "Delete a map from the project.",
      P("map_name", "str", REQUIRED, "Map to delete."), destructive=True),

    T("activate_map", "Session",
      "Open/activate a map's view in the ArcGIS Pro UI. Needed before camera "
      "commands and export_map_view.",
      P("map_name", "str", REQUIRED, "Map to activate.")),

    T("set_map_properties", "Session",
      "Rename a map or change its coordinate system.",
      MAP_NAME,
      P("new_name", "str", None, "New map name."),
      P("epsg", "int", None, "New coordinate system WKID.")),

    T("get_map_extent", "Session",
      "The combined extent of all data layers in a map.", MAP_NAME),

    T("get_environment", "Session",
      "Read the current arcpy geoprocessing environment settings."),

    T("set_environment", "Session",
      "Set arcpy geoprocessing environment settings such as workspace, "
      "outputCoordinateSystem, extent, mask, cellSize, overwriteOutput or "
      "parallelProcessingFactor.",
      P("settings", "dict", REQUIRED,
        'Environment name/value pairs, e.g. {"overwriteOutput": true, '
        '"workspace": "D:/data/project.gdb"}.')),

    # --- layers --------------------------------------------------------------
    T("get_layers", "Layers",
      "List the layers (with draw order and group nesting) and standalone "
      "tables in a map. Start here to see what is in the project.",
      MAP_NAME,
      P("include_basemap", "bool", False, "Include basemap layers.")),

    T("get_layer_info", "Layers",
      "Full detail for one layer: data source, coordinate system, extent, "
      "fields, feature count, renderer and label state.",
      LAYER, MAP_NAME),

    T("add_layer", "Layers",
      "Add data to a map from a path or service URL: feature class, shapefile, "
      "raster, table, .lyrx layer file or web service.",
      P("path", "str", REQUIRED, "Dataset path or service URL."),
      MAP_NAME,
      P("group_layer", "str", None, "Optional group layer to add it into."),
      P("position", "str", "AUTO_ARRANGE", "AUTO_ARRANGE, TOP or BOTTOM.")),

    T("add_web_layer", "Layers",
      "Add a web service layer (Feature/Map/Image service, WMS, WMTS, vector "
      "tile) by URL.",
      P("url", "str", REQUIRED, "Service URL."),
      MAP_NAME),

    T("remove_layer", "Layers",
      "Remove a layer or standalone table from a map.",
      LAYER, MAP_NAME, destructive=True),

    T("rename_layer", "Layers",
      "Rename a layer in the table of contents.",
      LAYER,
      P("new_name", "str", REQUIRED, "New display name."),
      MAP_NAME),

    T("duplicate_layer", "Layers",
      "Copy a layer within the map so it can be symbolised differently.",
      LAYER,
      P("new_name", "str", None, "Name for the copy."),
      MAP_NAME),

    T("set_layer_visibility", "Layers",
      "Show or hide one layer, several layers, or every layer in the map.",
      P("visible", "bool", REQUIRED, "True to show, False to hide."),
      P("layer_name", "str", None, "Single layer to change."),
      P("layer_names", "list[str]", None, "Several layers to change."),
      MAP_NAME),

    T("set_layer_transparency", "Layers",
      "Set layer transparency (0 = opaque, 100 = fully transparent).",
      LAYER,
      P("transparency", "int", REQUIRED, "0-100."),
      MAP_NAME),

    T("set_layer_scale_range", "Layers",
      "Limit the scale range a layer draws at.",
      LAYER,
      P("min_scale", "float", None,
        "Zoomed-out limit, e.g. 100000 (0 = no limit)."),
      P("max_scale", "float", None,
        "Zoomed-in limit, e.g. 1000 (0 = no limit)."),
      MAP_NAME),

    T("set_definition_query", "Layers",
      "Set a layer's definition query (SQL where clause). Empty string clears it.",
      LAYER,
      P("query", "str", "", "SQL where clause, e.g. \"POP > 10000\"."),
      MAP_NAME),

    T("move_layer", "Layers",
      "Reorder a layer relative to another, or move it into a group layer.",
      LAYER,
      P("reference_layer", "str", None, "Layer to position relative to."),
      P("group_layer", "str", None, "Group layer to move it into instead."),
      P("position", "str", "BEFORE", "BEFORE or AFTER the reference layer."),
      MAP_NAME),

    T("create_group_layer", "Layers",
      "Create a group layer, optionally moving existing layers into it.",
      P("name", "str", REQUIRED, "Group layer name."),
      P("layer_names", "list[str]", None, "Layers to move into the group."),
      MAP_NAME),

    T("zoom_to_layer", "Layers",
      "Zoom the map view to a layer's extent.",
      LAYER,
      P("expand_factor", "float", None,
        "Optional padding, e.g. 0.1 for 10% extra around the extent."),
      MAP_NAME),

    T("set_basemap", "Layers",
      "Set the basemap: Topographic, Imagery, Imagery Hybrid, Streets, "
      "Navigation, Light Gray Canvas, Dark Gray Canvas, Terrain, Oceans, "
      "OpenStreetMap, National Geographic Style Map.",
      P("basemap_name", "str", REQUIRED, "Basemap name."),
      MAP_NAME),

    T("get_broken_layers", "Layers",
      "List layers across all maps whose data source is missing."),

    T("repair_layer_source", "Layers",
      "Repoint a layer at a new workspace or dataset to fix a broken source.",
      LAYER,
      P("new_source", "str", REQUIRED,
        "New workspace (folder/.gdb) or full dataset path."),
      P("dataset_name", "str", None, "Dataset name inside the new workspace."),
      MAP_NAME),

    T("add_join", "Layers",
      "Join a table to a layer on a common field.",
      LAYER,
      P("layer_field", "str", REQUIRED, "Field on the layer."),
      P("join_table", "str", REQUIRED, "Table layer name or dataset path."),
      P("join_field", "str", REQUIRED, "Field on the join table."),
      P("keep_all", "str", "KEEP_ALL", "KEEP_ALL or KEEP_COMMON."),
      MAP_NAME),

    T("remove_join", "Layers",
      "Remove a join from a layer.",
      LAYER,
      P("join_name", "str", None, "Join to remove; defaults to the last one."),
      MAP_NAME),

    # --- data ----------------------------------------------------------------
    T("get_features", "Data",
      "Read attribute rows from a layer, table or dataset path, with an "
      "optional where clause, field subset, ordering and WKT geometry.",
      LAYER,
      P("where", "str", None, "SQL where clause."),
      P("fields", "list[str]", None, "Fields to return; default all."),
      P("limit", "int", 50, "Maximum rows to return (max 5000)."),
      P("offset", "int", 0, "Rows to skip -- use for paging."),
      P("order_by", "str", None, 'ORDER BY clause, e.g. "POP DESC".'),
      P("include_geometry", "bool", False,
        "Add SHAPE@WKT geometry (can be very large)."),
      MAP_NAME),

    T("count_features", "Data",
      "Count features, optionally matching a where clause.",
      LAYER,
      P("where", "str", None, "SQL where clause."),
      MAP_NAME),

    T("get_unique_values", "Data",
      "Distinct values of a field with the count of rows for each.",
      LAYER,
      P("field", "str", REQUIRED, "Field name."),
      P("where", "str", None, "SQL where clause."),
      P("limit", "int", 200, "Maximum distinct values to return."),
      MAP_NAME),

    T("get_field_statistics", "Data",
      "min / max / mean / median / sum / standard deviation of a numeric field.",
      LAYER,
      P("field", "str", REQUIRED, "Field name."),
      P("where", "str", None, "SQL where clause."),
      MAP_NAME),

    T("summarize_features", "Data",
      "Group rows by one or more fields and aggregate -- the fast way to "
      "answer 'how many / how much per category' without geoprocessing.",
      LAYER,
      P("group_by", "list[str]", REQUIRED, "Field(s) to group by."),
      P("value_field", "str", None,
        "Numeric field to sum/average per group."),
      P("where", "str", None, "SQL where clause."),
      P("limit", "int", 200, "Maximum groups to return."),
      MAP_NAME),

    T("insert_features", "Data",
      "Insert new rows into a layer or table. Switches editing on if the "
      "project requires it.",
      LAYER,
      P("features", "list[dict]", REQUIRED,
        'Rows, e.g. [{"attributes": {"NAME": "A"}, "geometry": '
        '"POINT (100 15)"}]. geometry accepts WKT, [x, y] or Esri JSON.'),
      P("geometry_spatial_reference", "int", None,
        "WKID of the supplied geometry; defaults to the layer's."),
      P("use_edit_session", "bool", True,
        "Wrap in an edit session (needed for enterprise/versioned data)."),
      P("save_edits", "bool", False,
        "Commit the edits immediately instead of leaving them pending."),
      MAP_NAME),

    T("update_features", "Data",
      "Update attributes and/or geometry of rows matching a where clause. "
      "Switches editing on if the project requires it.",
      LAYER,
      P("attributes", "dict", None, 'Field/value pairs to write.'),
      P("geometry", "str", None, "New geometry as WKT, applied to every match."),
      P("where", "str", None,
        "SQL where clause selecting the rows to update."),
      P("limit", "int", 0, "Stop after this many rows (0 = no limit)."),
      P("allow_update_all", "bool", False,
        "Required confirmation when no where clause is given."),
      P("geometry_spatial_reference", "int", None, "WKID of the geometry."),
      P("use_edit_session", "bool", True, "Wrap in an edit session."),
      P("save_edits", "bool", False,
        "Commit the edits immediately instead of leaving them pending."),
      MAP_NAME, destructive=True),

    T("delete_features", "Data",
      "Delete rows matching a where clause. Switches editing on if the project "
      "requires it.",
      LAYER,
      P("where", "str", None, "SQL where clause selecting rows to delete."),
      P("allow_delete_all", "bool", False,
        "Required confirmation when no where clause is given."),
      P("use_edit_session", "bool", True, "Wrap in an edit session."),
      P("save_edits", "bool", False,
        "Commit the edits immediately instead of leaving them pending."),
      MAP_NAME, destructive=True),

    T("save_edits", "Data",
      "Commit pending edits. ArcGIS Pro keeps edits open so they can be undone, "
      "which also leaves the data locked until they are saved -- deleting or "
      "overwriting an edited dataset fails until then."),

    T("discard_edits", "Data",
      "Throw away pending edits."),

    T("xy_table_to_point", "Data",
      "Make a point feature class from a table or CSV that has coordinate "
      "columns, such as lon/lat in WGS 84, and add it to the map.",
      P("table", "str", REQUIRED, "Table in the map, or a CSV / table path."),
      P("x_field", "str", REQUIRED, "Column with x or longitude."),
      P("y_field", "str", REQUIRED, "Column with y or latitude."),
      P("z_field", "str", None, "Optional column with z."),
      P("epsg", "int", 4326, "Coordinate system of the x/y values (4326 = WGS 84 lon/lat)."),
      P("out_path", "str", None,
        "Output feature class; default <table>_points in the project geodatabase."),
      P("add_to_map", "bool", True, "Add the result to the map.")),

    T("calculate_field", "Data",
      "Calculate field values across a layer, e.g. expression \"!Shape_Area! "
      "/ 10000\".",
      LAYER,
      P("field_name", "str", REQUIRED, "Field to write to."),
      P("expression", "str", REQUIRED, "Expression."),
      P("expression_type", "str", "PYTHON3", "PYTHON3, ARCADE or SQL."),
      P("code_block", "str", None, "Optional helper function definitions."),
      MAP_NAME),

    # --- selection -----------------------------------------------------------
    T("select_features", "Selection",
      "Select features by SQL where clause.",
      LAYER,
      P("where", "str", REQUIRED, "SQL where clause."),
      P("method", "str", "NEW_SELECTION",
        "NEW_SELECTION, ADD_TO_SELECTION, REMOVE_FROM_SELECTION, "
        "SUBSET_SELECTION, SWITCH_SELECTION or CLEAR_SELECTION."),
      P("invert", "str", "NON_INVERT",
        "INVERT to select everything the clause does not match."),
      MAP_NAME),

    T("select_by_location", "Selection",
      "Select features by spatial relationship to another layer.",
      LAYER,
      P("select_features", "str", REQUIRED,
        "Layer or path whose features define the relationship."),
      P("relationship", "str", "INTERSECT",
        "INTERSECT, WITHIN_A_DISTANCE, CONTAINS, WITHIN, COMPLETELY_WITHIN, "
        "HAVE_THEIR_CENTER_IN, CROSSED_BY_THE_OUTLINE_OF, ..."),
      P("search_distance", "str", None,
        'Distance for WITHIN_A_DISTANCE, e.g. "500 Meters".'),
      P("method", "str", "NEW_SELECTION", "How to combine with the current selection."),
      P("invert", "str", "NOT_INVERT",
        "INVERT to select everything the relationship does not match."),
      MAP_NAME),

    T("get_selection", "Selection",
      "Report what is currently selected, per layer, with ObjectIDs and "
      "optionally the attribute rows.",
      P("layer_name", "str", None, "Single layer; default every feature layer."),
      P("limit", "int", 100, "Maximum ObjectIDs/rows per layer."),
      P("include_attributes", "bool", False, "Also return the selected rows."),
      MAP_NAME),

    T("set_selection", "Selection",
      "Select specific features by ObjectID.",
      LAYER,
      P("oids", "list[int]", REQUIRED, "ObjectIDs to select."),
      P("method", "str", "NEW", "NEW, DIFFERENCE, INTERSECT, SYMDIFFERENCE, UNION."),
      MAP_NAME),

    T("clear_selection", "Selection",
      "Clear the selection on one layer, or on every layer in the map.",
      P("layer_name", "str", None, "Layer to clear; default all layers."),
      MAP_NAME),

    T("zoom_to_selection", "Selection",
      "Zoom the map view to the currently selected features.",
      LAYER, MAP_NAME),

    # --- schema --------------------------------------------------------------
    T("list_fields", "Schema",
      "List a layer's fields with type, alias, length and domain.",
      LAYER,
      P("wildcard", "str", None, 'Optional name filter, e.g. "POP*".'),
      MAP_NAME),

    T("add_field", "Schema",
      "Add a field to a layer or table.",
      LAYER,
      P("field_name", "str", REQUIRED, "New field name."),
      P("field_type", "str", "TEXT",
        "TEXT, LONG, SHORT, DOUBLE, FLOAT, DATE, BIGINTEGER, GUID or BLOB."),
      P("field_length", "int", None, "Length for TEXT fields."),
      P("field_alias", "str", None, "Display alias."),
      P("field_precision", "int", None, "Numeric precision."),
      P("field_scale", "int", None, "Numeric scale."),
      P("field_domain", "str", None, "Attribute domain to assign."),
      P("nullable", "str", "NULLABLE", "NULLABLE or NON_NULLABLE."),
      MAP_NAME),

    T("add_fields", "Schema",
      "Add several fields in one call.",
      LAYER,
      P("fields", "list[dict]", REQUIRED,
        'e.g. [{"name": "AREA_HA", "type": "DOUBLE", "alias": "Area (ha)"}].'),
      MAP_NAME),

    T("delete_field", "Schema",
      "Delete one or more fields.",
      LAYER,
      P("field_name", "str", None, "Single field to delete."),
      P("field_names", "list[str]", None, "Several fields to delete."),
      MAP_NAME, destructive=True),

    T("alter_field", "Schema",
      "Rename a field or change its alias/length.",
      LAYER,
      P("field_name", "str", REQUIRED, "Existing field name."),
      P("new_name", "str", None, "New field name."),
      P("new_alias", "str", None, "New alias."),
      P("field_length", "int", None, "New length for TEXT fields."),
      MAP_NAME),

    T("create_feature_class", "Schema",
      "Create an empty feature class, by default in the project's default "
      "geodatabase, and add it to the map.",
      P("name", "str", REQUIRED, "Feature class name."),
      P("geometry_type", "str", "POLYGON",
        "POINT, MULTIPOINT, POLYLINE or POLYGON."),
      P("epsg", "int", None, "Coordinate system WKID, e.g. 32647."),
      P("out_path", "str", None, "Target geodatabase or folder."),
      P("template", "str", None, "Dataset to copy the schema from."),
      P("fields", "list[dict]", None,
        'Fields to create, e.g. [{"name": "NAME", "type": "TEXT", '
        '"length": 50}].'),
      P("has_z", "str", "DISABLED", "ENABLED or DISABLED."),
      P("has_m", "str", "DISABLED", "ENABLED or DISABLED."),
      P("add_to_map", "bool", True, "Add the result to the map."),
      MAP_NAME),

    T("create_table", "Schema",
      "Create an empty standalone table.",
      P("name", "str", REQUIRED, "Table name."),
      P("out_path", "str", None, "Target geodatabase or folder."),
      P("template", "str", None, "Table to copy the schema from."),
      P("fields", "list[dict]", None, "Fields to create."),
      P("add_to_map", "bool", True, "Add the result to the map."),
      MAP_NAME),

    T("create_file_geodatabase", "Schema",
      "Create a new file geodatabase.",
      P("name", "str", REQUIRED, "Geodatabase name (.gdb is added if missing)."),
      P("folder", "str", None, "Parent folder; default the project home folder.")),

    T("truncate_table", "Schema",
      "Delete every row from a table or feature class, keeping the schema.",
      LAYER, MAP_NAME, destructive=True),

    T("delete_dataset", "Schema",
      "Delete a dataset from disk or a geodatabase. This cannot be undone.",
      P("path", "str", REQUIRED, "Dataset path."), destructive=True),

    T("export_features", "Schema",
      "Export a layer -- honouring its current selection and definition query "
      "-- to a new dataset.",
      LAYER,
      P("out_path", "str", REQUIRED, "Output dataset path."),
      P("where", "str", None, "Extra where clause."),
      P("add_to_map", "bool", True, "Add the result to the map."),
      MAP_NAME),

    # --- geoprocessing -------------------------------------------------------
    T("run_geoprocessing_tool", "Geoprocessing",
      "Run any arcpy geoprocessing tool -- the universal escape hatch for "
      "analysis. Layer names resolve to live layers so selections and "
      "definition queries apply. Call describe_geoprocessing_tool first if the "
      "parameter names are not known.",
      P("tool_name", "str", REQUIRED,
        'e.g. "analysis.Buffer", "management.Dissolve", "sa.Slope" or '
        '"Buffer_analysis".'),
      P("parameters", "dict", None,
        'Keyword parameters, e.g. {"in_features": "roads", '
        '"out_feature_class": "roads_buf", "buffer_distance_or_field": '
        '"500 Meters"}.'),
      P("args", "list", None, "Positional parameters instead of keywords."),
      P("add_to_map", "bool", False, "Add the tool's outputs to the map."),
      P("overwrite", "bool", None, "Temporarily allow overwriting outputs."),
      P("checkout_extension", "str", None,
        'Extension to check out for this run, e.g. "Spatial" or "3D".'),
      MAP_NAME),

    T("list_geoprocessing_tools", "Geoprocessing",
      "Search the available geoprocessing tools by name.",
      P("wildcard", "str", "*", 'Name pattern, e.g. "*Buffer*".'),
      P("toolbox", "str", None,
        'Restrict to one toolbox alias, e.g. "analysis" or "management".'),
      P("limit", "int", 500, "Maximum tool names to return.")),

    T("list_toolboxes", "Geoprocessing",
      "List the arcpy toolbox modules and any toolboxes in the project."),

    T("describe_geoprocessing_tool", "Geoprocessing",
      "Get a tool's parameters, data types, defaults and usage text before "
      "running it.",
      P("tool_name", "str", REQUIRED,
        'e.g. "analysis.Buffer" or "Buffer_analysis".')),

    T("run_python_toolbox_tool", "Geoprocessing",
      "Run a tool from a custom .pyt / .atbx / .tbx toolbox on disk.",
      P("toolbox_path", "str", REQUIRED, "Path to the toolbox."),
      P("tool_name", "str", REQUIRED, "Tool name inside the toolbox."),
      P("alias", "str", None, "Toolbox alias to import under."),
      P("parameters", "dict", None, "Keyword parameters."),
      P("args", "list", None, "Positional parameters.")),

    T("check_extension", "Geoprocessing",
      "Check, and optionally check out, an ArcGIS extension licence.",
      P("extension", "str", REQUIRED,
        '"Spatial", "3D", "Network", "ImageAnalyst", "GeoStats", ...'),
      P("checkout", "bool", False, "Check the licence out if it is available.")),

    T("get_messages", "Geoprocessing",
      "Messages from the most recent geoprocessing operation.",
      P("severity", "int", 0, "0 all, 1 warnings, 2 errors.")),

    # --- symbology -----------------------------------------------------------
    T("set_layer_renderer", "Symbology",
      "Change a layer's symbology: a single symbol, unique values by "
      "category, or a classified/continuous colour scheme by numeric field.",
      LAYER,
      P("renderer_type", "str", "simple",
        "simple, unique_values, graduated_colors, graduated_symbols or "
        "unclassed_colors."),
      P("field", "str", None, "Field to symbolise by (all types except simple)."),
      P("fields", "list[str]", None,
        "Several fields for unique_values symbology."),
      P("color", "list[int]", None,
        "Fill colour for simple symbology as [r, g, b] or [r, g, b, alpha]."),
      P("outline_color", "list[int]", None, "Outline colour as [r, g, b]."),
      P("outline_width", "float", None, "Outline width in points."),
      P("symbol_size", "float", None, "Point/line symbol size in points."),
      P("color_ramp", "str", None,
        'Colour ramp name, e.g. "Viridis" -- see list_color_ramps.'),
      P("break_count", "int", 5, "Number of classes for graduated symbology."),
      P("classification_method", "str", None,
        "NaturalBreaks, EqualInterval, Quantile, StandardDeviation, "
        "GeometricInterval or DefinedInterval."),
      P("min_symbol_size", "float", None, "Smallest size for graduated_symbols."),
      P("max_symbol_size", "float", None, "Largest size for graduated_symbols."),
      P("value_colors", "dict", None,
        'Explicit colours per category for unique_values, e.g. '
        '{"Forest": [34, 139, 34]}.'),
      P("class_colors", "list[list]", None,
        "Explicit colour per class for graduated symbology, lowest class "
        "first, e.g. [[244,166,166],[249,220,164],[147,203,163]]. Use it when "
        "no built-in ramp has the colours you want."),
      P("transparency", "int", None, "Layer transparency 0-100."),
      P("label", "str", None, "Legend label for simple symbology."),
      MAP_NAME),

    T("get_layer_symbology", "Symbology",
      "Inspect a layer's current renderer, class breaks, unique values and "
      "label settings.",
      LAYER, MAP_NAME),

    T("inspect_raster_symbology", "Symbology",
      "Read a raster layer's colorizer: class breaks, unique values, colors, "
      "stretch limits and resampling.",
      LAYER, MAP_NAME),

    T("list_color_ramps", "Symbology",
      "List the colour ramps available in the project.",
      P("wildcard", "str", "*", 'Name filter, e.g. "*Viridis*".'),
      P("limit", "int", 500, "Maximum names to return.")),

    T("set_layer_labeling", "Symbology",
      "Turn labels on or off and set the expression, font and halo.",
      LAYER,
      P("enabled", "bool", True, "Show labels."),
      P("expression", "str", None,
        'Label expression, Arcade by default, e.g. "$feature.NAME".'),
      P("expression_engine", "str", "Arcade", "Arcade, Python or VBScript."),
      P("where", "str", None, "Only label features matching this SQL clause."),
      P("font_size", "float", None, "Font size in points."),
      P("font_family", "str", None, 'Font name, e.g. "Tahoma".'),
      P("font_color", "list[int]", None, "Font colour as [r, g, b]."),
      P("bold", "bool", None, "Bold text."),
      P("italic", "bool", None, "Italic text."),
      P("halo_size", "float", None, "Halo size in points."),
      MAP_NAME),

    T("apply_symbology_from_layer", "Symbology",
      "Copy symbology from a .lyrx file or another layer.",
      LAYER,
      P("symbology_source", "str", REQUIRED,
        "Path to a .lyrx file, or the name of another layer."),
      P("update_symbology", "str", "MAINTAIN",
        "MAINTAIN, UPDATE or DEFAULT -- how to handle differing field values."),
      MAP_NAME),

    T("save_layer_file", "Symbology",
      "Save a layer with its symbology to a .lyrx file for reuse.",
      LAYER,
      P("output_path", "str", REQUIRED, "Output .lyrx path."),
      P("relative_paths", "str", "ABSOLUTE", "ABSOLUTE or RELATIVE."),
      MAP_NAME),

    # --- view ----------------------------------------------------------------
    T("get_map_view", "View",
      "Current camera position: centre, scale, rotation and visible extent. "
      "Requires the map's tab to be open in ArcGIS Pro.",
      MAP_NAME),

    T("get_active_context", "View",
      "Report the active ArcGIS Pro view: whether it is a layout or map, its "
      "name, the active map frame, and the selected layout elements. Use "
      "before acting on 'this / selected' to resolve the target."),

    T("activate_view", "View",
      "Activate an existing layout or map view in the Pro UI, reusing an "
      "already-open pane instead of opening a duplicate tab. Pass exactly one "
      "of layout_name or map_name.",
      P("layout_name", "str", None, "Layout to activate."),
      P("map_name", "str", None, "Map to activate.")),

    T("set_map_view", "View",
      "Move the map view: set an extent, a centre point, a scale and/or a "
      "rotation.",
      P("extent", "dict", None,
        'Extent as {"xmin": ..., "ymin": ..., "xmax": ..., "ymax": ...}.'),
      P("x", "float", None, "Centre X in map units."),
      P("y", "float", None, "Centre Y in map units."),
      P("scale", "float", None, "Map scale denominator, e.g. 50000."),
      P("rotation", "float", None, "Rotation in degrees."),
      P("epsg", "int", None, "WKID the extent coordinates are in."),
      MAP_NAME),

    T("export_map_view", "View",
      "Render the map view to PNG and return the image so it can be looked "
      "at -- the way to visually check a map. Requires the map's tab to be "
      "open in ArcGIS Pro. For drafts pass width=800, height=600, dpi=72; "
      "reserve full resolution for the final check.",
      P("output_path", "str", None,
        "Optional file to save to; omit for a temporary image."),
      P("width", "int", 1200, "Image width in pixels."),
      P("height", "int", 800, "Image height in pixels."),
      P("dpi", "int", 96, "Resolution."),
      P("zoom_to_layer", "str", None, "Zoom to this layer before exporting."),
      P("return_image", "bool", True, "Return the image inline."),
      MAP_NAME, returns_image=True),

    T("list_bookmarks", "View",
      "List the spatial bookmarks defined on a map.", MAP_NAME),

    T("create_bookmark", "View",
      "Save the current view, or a given extent, as a named bookmark.",
      P("name", "str", REQUIRED, "Bookmark name."),
      P("extent", "dict", None, "Extent to bookmark instead of the current view."),
      P("description", "str", None, "Optional bookmark description."),
      MAP_NAME),

    T("apply_bookmark", "View",
      "Zoom the map view to a bookmark.",
      P("bookmark_name", "str", REQUIRED, "Bookmark to apply."),
      MAP_NAME),

    T("delete_bookmark", "View",
      "Delete a bookmark from a map.",
      P("bookmark_name", "str", REQUIRED, "Bookmark to delete."),
      MAP_NAME, destructive=True),

    # --- layouts -------------------------------------------------------------
    T("list_layouts", "Layouts",
      "List the print layouts with page size and element counts."),

    T("get_layout_info", "Layouts",
      "Inspect a layout: page setup and every element with position and size, "
      "and the text of text elements such as the title.",
      P("layout_name", "str", REQUIRED, "Layout name.")),

    T("create_layout", "Layouts",
      "Create a new layout page, by default with a map frame filling it.",
      P("name", "str", REQUIRED, "Layout name."),
      P("page_width", "float", 11, "Page width."),
      P("page_height", "float", 8.5, "Page height."),
      P("page_units", "str", "INCH", "INCH, CENTIMETER, MILLIMETER or POINT."),
      P("add_map_frame", "bool", True, "Add a map frame filling the page."),
      P("margin", "float", 0.5, "Margin around the map frame, in page units."),
      P("map_frame_name", "str", "Map Frame", "Name for the map frame."),
      MAP_NAME),

    T("delete_layout", "Layouts",
      "Delete a layout from the project.",
      P("layout_name", "str", REQUIRED, "Layout to delete."), destructive=True),

    T("add_map_frame", "Layouts",
      "Add a map frame to a layout at a page position.",
      P("layout_name", "str", REQUIRED, "Layout name."),
      P("x", "float", 0.5, "Lower-left X in page units."),
      P("y", "float", 0.5, "Lower-left Y in page units."),
      P("width", "float", 6, "Frame width in page units."),
      P("height", "float", 5, "Frame height in page units."),
      P("name", "str", "Map Frame", "Element name."),
      MAP_NAME),

    T("set_map_frame_extent", "Layouts",
      "Point a layout's map frame at a layer, an extent or a scale.",
      P("layout_name", "str", REQUIRED, "Layout name."),
      P("map_frame_name", "str", "Map Frame", "Map frame element name."),
      P("layer_name", "str", None, "Zoom the frame to this layer."),
      P("selection_only", "bool", False,
        "Zoom to the layer's selected features only."),
      P("extent", "dict", None, "Explicit extent to show."),
      P("zoom_to_all", "bool", False, "Zoom to all layers in the frame's map."),
      P("scale", "float", None, "Fixed scale denominator."),
      P("rotation", "float", None, "Frame rotation in degrees.")),

    T("add_layout_text", "Layouts",
      "Add a text element such as a title or credits to a layout.",
      P("layout_name", "str", REQUIRED, "Layout name."),
      P("text", "str", REQUIRED, "Text to display."),
      P("x", "float", 0.5, "X position in page units."),
      P("y", "float", 8.0, "Y position in page units."),
      P("font_size", "float", 14, "Font size in points."),
      P("font", "str", "Tahoma", "Font family."),
      P("color", "list[int]", None, "Text colour as [r, g, b]."),
      P("bold", "bool", None, "Bold text."),
      P("italic", "bool", None, "Italic text."),
      P("name", "str", None, "Element name.")),

    T("add_layout_legend", "Layouts",
      "Add a legend tied to a layout's map frame.",
      P("layout_name", "str", REQUIRED, "Layout name."),
      P("map_frame_name", "str", "Map Frame", "Map frame to describe."),
      P("x", "float", 0.5, "X position in page units."),
      P("y", "float", 0.5, "Y position in page units."),
      P("width", "float", None, "Width in page units."),
      P("height", "float", None, "Height in page units."),
      P("title", "str", None, "Legend title."),
      P("layers", "list[str]", None, "Only show these layers in the legend."),
      P("style_item", "str", None, "Legend style item name."),
      P("name", "str", None, "Element name.")),

    T("add_layout_scale_bar", "Layouts",
      "Add a scale bar tied to a layout's map frame.",
      P("layout_name", "str", REQUIRED, "Layout name."),
      P("map_frame_name", "str", "Map Frame", "Map frame to measure."),
      P("x", "float", 0.5, "X position in page units."),
      P("y", "float", 0.5, "Y position in page units."),
      P("width", "float", None, "Width in page units."),
      P("height", "float", None, "Height in page units."),
      P("style_item", "str", None, "Scale bar style item name."),
      P("name", "str", None, "Element name.")),

    T("add_layout_north_arrow", "Layouts",
      "Add a north arrow tied to a layout's map frame.",
      P("layout_name", "str", REQUIRED, "Layout name."),
      P("map_frame_name", "str", "Map Frame", "Map frame to orient to."),
      P("x", "float", 0.5, "X position in page units."),
      P("y", "float", 0.5, "Y position in page units."),
      P("width", "float", None, "Width in page units."),
      P("height", "float", None, "Height in page units."),
      P("style_item", "str", None, "North arrow style item name."),
      P("name", "str", None, "Element name.")),

    T("add_layout_picture", "Layouts",
      "Place an image such as a logo on a layout.",
      P("layout_name", "str", REQUIRED, "Layout name."),
      P("picture_path", "str", REQUIRED, "Image file path."),
      P("x", "float", 0.5, "X position in page units."),
      P("y", "float", 0.5, "Y position in page units."),
      P("width", "float", 1.5, "Width in page units."),
      P("height", "float", 1.0, "Height in page units."),
      P("name", "str", "Picture", "Element name.")),

    T("set_layout_element", "Layouts",
      "Move, resize, rename, hide or change the text of any layout element.",
      P("layout_name", "str", REQUIRED, "Layout name."),
      P("element_name", "str", REQUIRED, "Element to change."),
      P("x", "float", None, "New X position."),
      P("y", "float", None, "New Y position."),
      P("width", "float", None, "New width."),
      P("height", "float", None, "New height."),
      P("text", "str", None, "New text (text elements only)."),
      P("visible", "bool", None, "Show or hide the element."),
      P("new_name", "str", None, "Rename the element.")),

    T("delete_layout_element", "Layouts",
      "Remove an element from a layout.",
      P("layout_name", "str", REQUIRED, "Layout name."),
      P("element_name", "str", REQUIRED, "Element to delete."), destructive=True),

    T("export_layout", "Layouts",
      "Export a layout to PDF / PNG / JPEG / SVG / TIFF. PNG and JPEG come "
      "back as an inline image so the result can be checked. Prefer finalize_layout "
      "when you also want a low-dpi preview in the same round trip.",
      P("layout_name", "str", REQUIRED, "Layout name."),
      P("output_path", "str", REQUIRED,
        "Output file; the format follows the extension."),
      P("dpi", "int", 200, "Export resolution."),
      P("return_image", "bool", True, "Return PNG/JPEG output inline."),
      returns_image=True),

    T("preview_layout", "Layouts",
      "Render a layout to a temporary image and return it, without writing a "
      "file -- use it to visually check a layout while building it. For the final "
      "step prefer finalize_layout (preview + full-dpi export in one call).",
      P("layout_name", "str", REQUIRED, "Layout name."),
      P("dpi", "int", 100, "Render resolution."), returns_image=True),

    T("finalize_layout", "Layouts",
      "FAST one-call finish: export the final layout (PDF/PNG/JPG/TIF at full dpi) AND "
      "render a low-dpi preview image in the same round trip. Use this instead of "
      "preview_layout + export_layout. Iterate at low preview_dpi, finish once.",
      P("layout_name", "str", REQUIRED, "Layout name."),
      P("output_path", "str", REQUIRED,
        "Final output file; the format follows the extension."),
      P("dpi", "int", 300, "Final export resolution."),
      P("preview", "bool", True, "Also render and return a low-dpi preview image."),
      P("preview_dpi", "int", 100, "Preview render resolution."),
      returns_image=True),

    T("export_map_series", "Layouts",
      "Export a layout's map series (map book) to a multi-page PDF.",
      P("layout_name", "str", REQUIRED, "Layout name."),
      P("output_path", "str", REQUIRED, "Output PDF path."),
      P("page_range", "str", None, 'Pages to export, e.g. "1-5,8".'),
      P("dpi", "int", 200, "Export resolution.")),

    # --- cartography (ported from GeoCarto-Pro, MIT) -------------------------
    T("assemble_academic_layout", "Cartography",
      "Assemble a native, editable academic layout: double neatline, title, "
      "legend, scale bar, north arrow, optional locator map, graticule, notes "
      "and connector lines. Sizes are millimetres. Existing elements are "
      "cleared first unless clear_existing=false.",
      P("layout_name", "str", REQUIRED, "Layout to assemble."),
      P("map_name", "str", REQUIRED, "Map shown by the main map frame."),
      P("title", "str", REQUIRED, "Figure title."),
      P("english", "bool", False, "English typography defaults instead of Chinese."),
      P("font", "str", None, "Main font; defaults to SimSun (or Times New Roman if english)."),
      P("latin_font", "str", "Times New Roman", "Font for Latin text and numbers."),
      P("legend_title", "str", None, "Legend heading."),
      P("source_note", "str", None, "Data-source note under the map."),
      P("crs_note", "str", None, "Coordinate-system note."),
      P("frame_rect", "list[float]", None, "[x, y, width, height] of the main map frame in mm."),
      P("data_extent", "list[float]", None, "[xmin, ymin, xmax, ymax] shown by the main frame."),
      P("placements", "dict", None, "Named rects (locator, legend, scalebar, north_arrow) in mm."),
      P("locator_map_name", "str", None, "Map used for the locator inset."),
      P("locator_extent", "list[float]", None, "Locator frame extent."),
      P("locator_background_rgb", "list[int]", None, "Locator fill colour [r, g, b]."),
      P("legend_exclude_layers", "list[str]", None, "Layers to omit from the legend."),
      P("legend_columns", "int", None, "Legend column count."),
      P("double_neatline", "bool", True, "Draw the outer and inner neatlines."),
      P("graticule", "bool", True, "Add a graticule around the main frame."),
      P("open_view", "bool", True, "Open the layout view when done."),
      P("template_style", "dict", None, "Overrides for scalebar/legend/graticule/neatline typography."),
      P("north_arrow_style", "str", None, "default, compass or compass_rose."),
      P("south_sea_map_name", "str", None, "Map for the South China Sea inset."),
      P("south_sea_rect", "list[float]", None, "[x, y, width, height] mm of the inset."),
      P("connector_lines", "list[dict]", None, "Connector lines between inset and extent."),
      P("clear_existing", "bool", True, "Remove existing elements before assembling.")),

    T("assemble_multipanel_layout", "Cartography",
      "Assemble a multi-panel academic layout from panel descriptions: study "
      "triple/pair/inset or a small-multiples grid, with shared legend, scale "
      "bars, north arrows, connector lines and optional outer neatline.",
      P("layout_name", "str", REQUIRED, "Layout to assemble."),
      P("panels", "list[dict]", REQUIRED, "Panel objects: name, map_name, rect, heading, etc."),
      P("title", "str", None, "Figure title."),
      P("english", "bool", False, "English typography defaults."),
      P("font", "str", None, "Main font."),
      P("latin_font", "str", "Times New Roman", "Font for Latin text and numbers."),
      P("source_note", "str", None, "Data-source note."),
      P("crs_note", "str", None, "Coordinate-system note."),
      P("legends", "list[dict]", None, "Legend specs (map_name, rect, ...)."),
      P("scalebars", "list[dict]", None, "Scale bar specs."),
      P("north_arrows", "list[dict]", None, "North arrow specs."),
      P("connector_lines", "list[dict]", None, "Connector line specs."),
      P("double_neatline", "bool", False, "Draw outer and inner neatlines."),
      P("outer_neatline_rect", "list[float]", None, "Outer neatline [x, y, width, height] mm."),
      P("open_view", "bool", True, "Open the layout view when done."),
      P("heading_pt", "float", 13.0, "Panel heading size in points."),
      P("template_style", "dict", None, "Scalebar/legend/graticule/neatline overrides."),
      P("clear_existing", "bool", True, "Remove existing elements before assembling."),
      P("legend_exclude_layers", "list[str]", None, "Layers omitted from legends."),
      P("legend_columns", "int", None, "Legend column count.")),

    T("inspect_layout", "Cartography",
      "Inspect a layout element by element: name, type, coordinates, font and "
      "size, scalebar/legend/north-arrow/graticule settings. Omit layout_name "
      "to inspect the active layout. Use before editing an existing layout.",
      P("layout_name", "str", None, "Layout name; omit to inspect the active layout.")),

    T("tweak_layout_element", "Cartography",
      "Edit one existing layout element in place without re-assembling the "
      "page: move/resize/retext/toggle visibility plus typography, scalebar, "
      "north-arrow, legend and graticule styling.",
      P("layout_name", "str", REQUIRED, "Layout name."),
      P("element_name", "str", REQUIRED, "Element name as shown by inspect_layout."),
      P("dx_mm", "float", None, "Relative horizontal shift in mm."),
      P("dy_mm", "float", None, "Relative vertical shift in mm."),
      P("x_mm", "float", None, "Absolute X origin in mm."),
      P("y_mm", "float", None, "Absolute Y origin in mm."),
      P("width_mm", "float", None, "New width in mm."),
      P("height_mm", "float", None, "New height in mm."),
      P("text", "str", None, "Replacement text (text elements only)."),
      P("visible", "bool", None, "Show or hide the element."),
      P("include_background", "bool", True, "Mirror move/visibility onto a paired _background card."),
      P("font_name", "str", None, "Font family, e.g. Times New Roman."),
      P("font_size_pt", "float", None, "Font size in points."),
      P("bold", "bool", None, "Bold text."),
      P("italic", "bool", None, "Italic text."),
      P("color_rgb", "list[int]", None, "Text colour [r, g, b]."),
      P("scalebar_style", "str", None, "Scalebar style, e.g. single_line / double_line."),
      P("scalebar_unit", "str", None, "kilometers or meters."),
      P("scalebar_divisions", "int", None, "Scalebar divisions."),
      P("scalebar_subdivisions", "int", None, "Scalebar subdivisions."),
      P("north_arrow_style", "str", None, "ArcGIS Pro north-arrow style identifier."),
      P("legend_title", "str", None, "Legend heading text."),
      P("legend_title_pt", "float", None, "Legend heading size in points."),
      P("legend_item_pt", "float", None, "Legend item size in points."),
      P("legend_columns", "int", None, "Legend column count."),
      P("legend_show_layer_name", "bool", None, "Show layer names in the legend."),
      P("legend_show_heading", "bool", None, "Show the legend heading."),
      P("legend_exclude_layers", "list[str]", None, "Layers to omit from the legend."),
      P("patch_width_pt", "float", None, "Legend patch width in points."),
      P("patch_height_pt", "float", None, "Legend patch height in points."),
      P("graticule_size_pt", "float", None, "Graticule label size in points."),
      P("graticule_font", "str", None, "Graticule label font."),
      P("graticule_interval", "float", None, "Graticule interval."),
      P("graticule_visible", "bool", None, "Show or hide the graticule.")),

    T("batch_tweak_layout", "Cartography",
      "Apply several in-place layout edits in a single transaction. Each edit "
      "selects elements by element_name, element_names, or match_kind with "
      "match_prefix/match_suffix, then applies position/visibility/style fields.",
      P("layout_name", "str", REQUIRED, "Layout name."),
      P("edits", "list[dict]", REQUIRED,
        "Edit objects: selector fields plus any tweak_layout_element style fields.")),

    T("add_layout_picture_card", "Cartography",
      "Embed a local image on a layout at an exact millimetre rectangle, "
      "optionally behind a framed card for profiles or charts.",
      P("layout_name", "str", REQUIRED, "Layout name."),
      P("image_path", "str", REQUIRED, "Local PNG/JPG/BMP/TIFF path."),
      P("rect", "list[float]", REQUIRED, "[x_mm, y_mm, width_mm, height_mm] on the page."),
      P("name", "str", "picture", "Element name."),
      P("border_rgb", "list[int]", None, "Card border colour [r, g, b]."),
      P("border_width_pt", "float", None, "Card border width in points."),
      P("background_rgb", "list[int]", None, "Card background colour [r, g, b].")),

    T("save_layout_template", "Cartography",
      "Save a live layout as a reusable .pagx template.",
      P("layout_name", "str", REQUIRED, "Layout name."),
      P("output_path", "str", REQUIRED, "Destination .pagx path.")),

    T("style_layer", "Cartography",
      "Apply an academic CIM style to a layer: classified/unique/stretch "
      "raster, outline/unique/graduated/hatch polygons, point markers and line "
      "symbols, with optional labels, transparency and blend mode.",
      P("map_name", "str", REQUIRED, "Map containing the layer."),
      P("layer_name", "str", REQUIRED, "Layer name."),
      P("style_kind", "str", REQUIRED,
        "raster_classify, raster_unique, raster_stretch, polygon_outline, "
        "polygon_unique, polygon_graduated, polygon_hatch, point_symbol or line_symbol."),
      P("breaks", "list[float]", None, "Strictly increasing class breaks."),
      P("labels", "list[str]", None, "Class labels."),
      P("colors", "list", None, "Class RGB triples, or a stretch colour ramp."),
      P("unique_values", "list", None, "[[code, label, [r, g, b]], ...] for unique-value styles."),
      P("outline_rgb", "list[int]", None, "Outline colour [r, g, b]."),
      P("outline_width_pt", "float", None, "Outline width in points."),
      P("fill_rgb", "list[int]", None, "Fill colour [r, g, b]."),
      P("fill_alpha", "float", None, "Fill opacity 0-100."),
      P("transparency", "float", 0.0, "Layer transparency 0-100."),
      P("resampling", "str", None, "bilinear, nearest or cubic."),
      P("blend_mode", "str", None, "normal, multiply, screen, overlay, darken or lighten."),
      P("field", "str", None, "Field for graduated or unique-value styles."),
      P("label_field", "str", None, "Field to label from."),
      P("label_font", "str", None, "Label font family."),
      P("label_size_pt", "float", 9.5, "Label size in points."),
      P("label_color_rgb", "list[int]", None, "Label colour [r, g, b]."),
      P("marker_style", "str", None, "circle, double_circle, square, triangle, diamond, star, cross, plus or city_seat."),
      P("size_pt", "float", None, "Marker size in points."),
      P("dash_pattern", "list[float]", None, "Line dash pattern."),
      P("line_widths", "list[float]", None, "Line widths per class."),
      P("min_value", "float", None, "Stretch lower limit."),
      P("max_value", "float", None, "Stretch upper limit."),
      P("label_low", "str", None, "Low-end stretch label."),
      P("label_high", "str", None, "High-end stretch label."),
      P("hatch_rgb", "list[int]", None, "Hatch colour [r, g, b]."),
      P("hatch_angle_deg", "float", None, "Hatch angle in degrees."),
      P("hatch_separation_pt", "float", None, "Hatch spacing in points."),
      P("hatch_width_pt", "float", None, "Hatch line width in points."),
      P("legend_heading", "str", None, "Semantic legend heading for the layer.")),

    T("create_layout_from_template", "Cartography",
      "Create a layout from a .pagx template (or a blank page at the given "
      "millimetre size) and open it.",
      P("name", "str", REQUIRED, "New layout name."),
      P("width_mm", "float", 420.0, "Page width in mm when not using a template."),
      P("height_mm", "float", 297.0, "Page height in mm when not using a template."),
      P("open_view", "bool", True, "Open the layout view when done."),
      P("template_pagx", "str", None, "Path to a .pagx template to import.")),

    T("ensure_project", "Cartography",
      "Open an existing .aprx or create one if missing, optionally switching "
      "away from the currently open project.",
      P("aprx_path", "str", None, ".aprx path to open or create."),
      P("create_if_missing", "bool", False, "Create the project when the path does not exist."),
      P("switch_project", "bool", False,
        "Switch to aprx_path even when another project is open; requires aprx_path.")),

    T("add_layer_styled", "Cartography",
      "Add data or a service URL to a map with cartography options: layer name, "
      "visibility, transparency, blend mode (e.g. multiply for hillshade) and "
      "top/bottom insertion.",
      P("map_name", "str", REQUIRED, "Map to add the layer to."),
      P("data_path", "str", REQUIRED, "Dataset path or service URL."),
      P("layer_name", "str", None, "Display name for the new layer."),
      P("visible", "bool", True, "Layer visibility."),
      P("transparency", "float", None, "Layer transparency 0-100."),
      P("blend_mode", "str", None,
        "normal, multiply, screen, overlay, darken or lighten."),
      P("position", "str", None, "top or bottom in the draw order.")),

    T("classify_values", "Cartography",
      "Run the T01 adaptive classification engine on a numeric sample and "
      "return breaks, labels, method_used, skewness and capped.",
      P("values", "list[float]", REQUIRED, "Numeric sample."),
      P("classes", "int", 7, "Number of classes."),
      P("method", "str", "auto", "auto, jenks, nice or log.")),

    T("get_thematic_preset", "Cartography",
      "Resolve a thematic map preset by canonical ID or Chinese/English alias.",
      P("topic", "str", REQUIRED, "Preset ID or alias, e.g. 人口 / DEM / NTL."),
      P("english", "bool", False, "English labels.")),

    T("get_landcover_table", "Cartography",
      "Return land-cover classes as unique_values rows [[code, label, [r,g,b]], ...].",
      P("system_name", "str", REQUIRED, "esa_worldcover, esri_lulc, clcd or cnlucc."),
      P("english", "bool", False, "English labels."),
      P("level", "str", "all", "all, primary or secondary.")),

    T("sample_palette", "Cartography",
      "Linearly interpolate a publication palette to exactly n_classes RGB triples.",
      P("palette_name", "str", REQUIRED, "Palette name such as viridis or batlow."),
      P("n_classes", "int", REQUIRED, "Number of RGB triples to return."),
      P("reverse", "bool", False, "Reverse the palette.")),

    T("run_map_qa", "Cartography",
      "Run all 24 academic cartography QA rules on a figure specification; "
      "missing data is reported as unknown (never a pass). "
      "Set as_markdown=true to also append the Markdown verification table.",
      P("spec", "dict", REQUIRED, "Figure specification."),
      P("layout_meta", "dict", None, "Optional layout metrics."),
      P("profile", "str", None, "Publication profile name from publication-profiles.json."),
      P("as_markdown", "bool", False, "Include a Markdown QA table.")),

    T("academic_preflight", "Cartography",
      "Inspect a live ArcGIS Pro layout and run the 24 academic cartography QA rules on "
      "the real layout. Returns passed/failed/missing/manual lists (no score).",
      P("layout_name", "str", None, "Layout name; omit for the active layout."),
      P("profile", "str", None, "Publication profile from publication-profiles.json."),
      P("spec", "dict", None, "Optional figure specification overrides."),
      P("output_path", "str", None, "Exported PDF/PNG to inspect."),
      P("placed_width_mm", "float", None, "Final placed width of the exported raster in mm."),
      P("as_markdown", "bool", False, "Include a Markdown QA table.")),

    T("check_figure_consistency", "Cartography",
      "Compare page_mm, extent, breaks and colors across a figure series; no score.",
      P("figures", "list[dict]", REQUIRED, "Figures with name and optional page_mm/extent/breaks/colors."),
      P("fields", "list[str]", None, "Subset of page_mm, extent, breaks, colors.")),

    T("cloud_cache_stats", "Cartography",
      "Return cache statistics for a GeoCarto raster hot-cache directory.",
      P("cache_dir", "str", REQUIRED, "Cache directory."),
      P("max_cache_mb", "float", 1024, "Cache budget in MB.")),

    T("optimize_layout", "Cartography",
      "Run the adaptive journal layout optimizer (T05) for a polygon set or a "
      "built-in sample kind; returns placements, metrics and QA layout metadata.",
      P("polygons", "list", None, "Polygon rings, a single ring, or a bbox; exclusive with sample_kind."),
      P("sample_kind", "str", None, "compact, wide, tall, diagonal or multi_part."),
      P("frame_rect", "list[float]", None, "Frame rectangle [x, y, width, height]."),
      P("margin", "float", None, "Outer margin."),
      P("pad", "float", None, "Pad around the frame."),
      P("grid_size", "int", 80, "Optimizer grid resolution.")),

    T("render_academic_map", "Cartography",
      "Run the standalone academic renderer in plan mode (deterministic JSON "
      "blueprint: classification, layout, QA, live steps) or live mode (plan "
      "first, then create/assemble/style and export in the open ArcGIS Pro "
      "session through the in-process Pro SDK).",
      P("mode", "str", "plan", "plan or live."),
      P("title", "str", REQUIRED, "Figure title."),
      P("english", "bool", False, "English typography."),
      P("topic", "str", None, "Thematic preset topic."),
      P("landcover_system", "str", None, "Land-cover system for unique-value classification."),
      P("data_path", "str", None, "Local dataset path."),
      P("cloud_request", "dict", None, "Cloud STAC/COG request."),
      P("values", "list[float]", None, "Numeric sample for classification."),
      P("polygons", "list", None, "Region polygons."),
      P("sample_kind", "str", None, "compact, wide, tall, diagonal or multi_part."),
      P("bbox_wgs84", "list[float]", None, "Study-area bbox [west, south, east, north]."),
      P("classes", "int", None, "Class count."),
      P("classify_method", "str", None, "auto, jenks, nice or log."),
      P("breaks", "list[float]", None, "Explicit class breaks."),
      P("class_labels", "list[str]", None, "Explicit class labels."),
      P("colors", "list", None, "Explicit class colours."),
      P("legend_title", "str", None, "Legend title."),
      P("source_note", "str", None, "Source note."),
      P("crs_note", "str", None, "CRS note."),
      P("export_dpi", "int", 300, "Export resolution."),
      P("output_path", "str", None, "Output image path."),
      P("map_name", "str", None, "Map name."),
      P("layout_name", "str", None, "Layout name."),
      P("layer_name", "str", None, "Layer name."),
      P("frame_rect", "list[float]", None, "Map frame [x, y, width, height] mm."),
      P("page_mm", "list[float]", None, "Page [width, height] mm."),
      P("open_view", "bool", True, "Open the layout view."),
      P("save_project", "bool", True, "Save the project after live steps."),
      P("font", "str", None, "Main font."),
      P("template", "str", None, "Academic template name."),
      P("template_pagx", "str", None, ".pagx template path."),
      P("template_style", "dict", None, "Template style overrides."),
      P("auto_basemap", "bool", False, "Add recommended basemaps automatically."),
      P("locator_size", "list", None, "Locator size [width, height]."),
      P("legend_size", "list", None, "Legend size [width, height]."),
      P("scalebar_size", "list", None, "Scale bar size [width, height]."),
      P("north_arrow_size", "list", None, "North arrow size [width, height]."),
      P("margin", "float", None, "Margin."),
      P("pad", "float", None, "Pad."),
      P("strict_qa", "bool", True, "Block on QA failures."),
      P("create_project_if_missing", "bool", False, "Create a project when missing."),
      P("aprx_path", "str", None, "Project path for live mode.")),

    T("list_academic_templates", "Cartography",
      "List the academic render templates (page geometry, language/font "
      "defaults, template_style) plus composite study-area presets."),

    T("analyze_water_context", "Cartography",
      "Detect coastal ocean or major inland water bodies from a WGS84 bbox "
      "and recommend the basemap stack.",
      P("bbox_wgs84", "list[float]", REQUIRED, "Bounding box [west, south, east, north]."),
      P("raster_path", "str", None, "Optional raster path."),
      P("landcover_system", "str", None, "Optional land-cover system."),
      P("grid_size", "int", 64, "Analysis grid resolution.")),

    T("plan_multipanel_layout", "Cartography",
      "Plan publication-grade multi-panel layouts: study triple, pair with "
      "connectors, inset or small-multiples grid with outer-edge graticules.",
      P("family", "str", REQUIRED, "triple, pair, inset, study_triple, study_pair, study_inset or small_multiples."),
      P("n_panels", "int", None, "Panel count for small_multiples."),
      P("region_aspect", "float", 1.0, "Region aspect ratio."),
      P("titles", "list[str]", None, "Panel titles."),
      P("columns", "int", None, "Grid columns."),
      P("page_mm", "list[float]", None, "Page [width, height] mm."),
      P("profile", "str", None, "Publication profile from publication-profiles.json; its page_mm is used when page_mm is omitted."),
      P("english", "bool", False, "English labels."),
      P("include_south_sea", "bool", True, "Reserve the South China Sea inset."),
      P("shared_legend", "bool", True, "One shared legend.")),

    T("get_spatial_stats_symbology", "Cartography",
      "Return ready-to-apply CIM symbology for Gi_Bin hotspots, LISA COType, "
      "GWR diverging values, ordered rivers, seats and the ten-dash line.",
      P("kind", "str", REQUIRED, "gi_bin, lisa_cotype, signed_diverging, river_order, admin_seat, ten_dash_line or rules."),
      P("field", "str", None, "Field name."),
      P("values", "list[float]", None, "Values for signed diverging symbology."),
      P("classes", "int", 7, "Class count."),
      P("level", "str", "city", "city or county."),
      P("english", "bool", False, "English labels.")),

    T("discover_local_data", "Cartography",
      "Discover offline GIS datasets under a local data directory and inspect "
      "configured custom COG catalog URLs.",
      P("data_root", "str", None, "Data root directory (defaults to GEOCARTO_DATA_ROOT)."),
      P("cog_catalog", "str", None, "COG catalog JSON path (defaults to GEOCARTO_COG_CATALOG).")),

    T("fetch_admin_boundary", "Cartography",
      "Fetch Chinese province/city/county boundaries from DataV GeoAtlas "
      "(or an explicit local file) and export them in the requested CRS.",
      P("query", "str", REQUIRED, "Chinese region name or 6-digit adcode."),
      P("include_sub_districts", "bool", False, "Return child units."),
      P("output_format", "str", "geojson", "geojson, shapefile or gpkg."),
      P("target_crs", "str", "EPSG:4326", "Target CRS (EPSG:4326, CGCS2000, Albers, LCC, EPSG code or PROJ string)."),
      P("output_path", "str", None, "Destination file or directory."),
      P("local_path", "str", None, "Explicit local boundary file; bypasses cache and network."),
      P("cache_dir", "str", None, "Override the boundary cache directory.")),

    T("analyze_spatiotemporal_evolution", "Cartography",
      "Analyze multi-period rasters or weighted points: expansion ratios, "
      "weighted centroid tracks, 1-sigma standard deviational ellipses and "
      "optional Gaussian KDE grids.",
      P("snapshots", "list[dict]", REQUIRED, "Chronological periods; each item has raster_path, points or vector_path."),
      P("min_value", "float", None, "Inclusive lower threshold."),
      P("unit_scale", "float", None, "Positive multiplier on retained values."),
      P("weight_field", "str", None, "Weight field for vector snapshots."),
      P("kde_bandwidth_m", "float", None, "Gaussian KDE bandwidth in metres."),
      P("kde_grid_size", "int", 128, "Point-mode KDE grid resolution."),
      P("include_kde_matrix", "bool", True, "Embed the density matrix in the result."),
      P("ellipse_vertices", "int", 72, "SDE ring vertices."),
      P("output_dir", "str", None, "Directory for exported shapefiles and summary JSON."),
      P("crs", "str", None, "CRS recorded on exported datasets.")),

    T("generate_terrain_profile", "Cartography",
      "Generate a publication-grade A-A' terrain profile from a DEM GeoTIFF or "
      "offline distance/elevation arrays; returns statistics and optional SVG/PNG.",
      P("dem_path", "str", None, "DEM GeoTIFF path."),
      P("line_coords", "list[list]", None, "Profile polyline vertices in DEM CRS (or WGS84 lon/lat)."),
      P("coords_wgs84", "bool", False, "Interpret line_coords as WGS84 lon/lat."),
      P("n_samples", "int", 200, "Equidistant DEM samples."),
      P("distances_km", "list[float]", None, "Offline mode cumulative distances in km."),
      P("elevations_m", "list[float]", None, "Offline mode elevations in m."),
      P("output_svg", "str", None, "Write an SVG profile here."),
      P("output_png", "str", None, "Write a PNG profile here (needs Pillow)."),
      P("width_px", "int", 1400, "PNG width in pixels."),
      P("height_px", "int", 460, "PNG height in pixels."),
      P("dpi", "int", 300, "PNG resolution."),
      P("compact", "bool", True, "Tight card margins."),
      P("font_scale", "float", 1.0, "Font size multiplier."),
      P("title", "str", None, "Profile title."),
      P("start_label", "str", "A", "Start endpoint label."),
      P("end_label", "str", "A'", "End endpoint label."),
      P("markers", "list[dict]", None, "Landmark vertical rules, e.g. [{distance_km, label}]."),
      P("palette", "str", None, "academic_teal, caramel, hypsometric, mono, nature_hypsometric or sage."),
      P("fill_rgb", "list[int]", None, "Explicit terrain fill [r, g, b]."),
      P("line_rgb", "list[int]", None, "Explicit terrain outline [r, g, b]."),
      P("nodata_value", "float", None, "DEM NoData override.")),

    # --- raster --------------------------------------------------------------
    T("get_raster_info", "Raster",
      "Raster detail: bands, size, cell size, pixel type, statistics and CRS.",
      LAYER, MAP_NAME),

    T("set_raster_symbology", "Raster",
      "Set a raster layer's colorizer and colour ramp.",
      LAYER,
      P("colorizer", "str", "stretch",
        "stretch, classify, unique_values or rgb."),
      P("stretch_type", "str", None,
        "MinimumMaximum, StandardDeviation, PercentClip, HistogramEqualize, ..."),
      P("break_count", "int", None, "Number of classes for classify."),
      P("classification_method", "str", None, "Classification method."),
      P("color_ramp", "str", None, 'Colour ramp name, e.g. "Elevation #1".'),
      P("transparency", "int", None, "Layer transparency 0-100."),
      MAP_NAME),

    T("raster_calculator", "Raster",
      "Map algebra. Bind rasters to short names, then write a Python "
      "expression over them. Requires the Spatial Analyst extension.",
      P("rasters", "dict", REQUIRED,
        'Alias to layer name or path, e.g. {"dem": "elevation", "slp": '
        '"slope.tif"}.'),
      P("expression", "str", REQUIRED,
        'Expression over the aliases, e.g. "(dem - 100) / slp". arcpy.sa '
        'functions such as Con, Abs and Log are available by name.'),
      P("output_path", "str", REQUIRED, "Where to save the result raster."),
      P("add_to_map", "bool", True, "Add the result to the map."),
      MAP_NAME),

    T("sample_raster_values", "Raster",
      "Read raster cell values at map coordinates or at a point layer's features.",
      LAYER,
      P("points", "list[dict]", None,
        'Coordinates to sample, e.g. [{"x": 100.5, "y": 13.7}].'),
      P("point_layer", "str", None, "Point layer to sample at instead."),
      P("band", "str", None, "Band to read for multiband rasters."),
      P("limit", "int", 100, "Maximum points to sample from a layer."),
      MAP_NAME),

    T("tabulate_area", "Raster",
      "Area of each class of a categorical raster (land cover, zoning) inside "
      "each zone polygon, with the rows returned. Columns VALUE_<class> hold "
      "areas in the zone layer's square units; a raster that codes missing "
      "data as a value (often 0) gets its own column, which a share usually "
      "leaves out. Requires the Spatial Analyst extension.",
      P("zone_layer", "str", REQUIRED, "Polygon layer defining the zones."),
      P("zone_field", "str", REQUIRED, "Field identifying each zone."),
      P("class_raster", "str", REQUIRED, "Categorical raster layer or path."),
      P("class_field", "str", "Value", "Raster field holding the class."),
      P("output_table", "str", None,
        "Where to write the table; default <zone layer>_tabulate_area in the "
        "project geodatabase."),
      P("cell_size", "str", None, "Processing cell size; default the raster's."),
      MAP_NAME),

    T("zonal_statistics", "Raster",
      "Summarise raster values inside zone polygons and return the table. "
      "Requires the Spatial Analyst extension.",
      P("zone_layer", "str", REQUIRED, "Polygon layer defining the zones."),
      P("zone_field", "str", REQUIRED, "Field identifying each zone."),
      P("raster_layer", "str", REQUIRED, "Raster to summarise."),
      P("statistics_type", "str", "ALL",
        "ALL, MEAN, SUM, MINIMUM, MAXIMUM, MEDIAN, MAJORITY, ..."),
      P("output_table", "str", None, "Where to write the statistics table."),
      P("ignore_nodata", "str", "DATA", "DATA or NODATA."),
      MAP_NAME),

    # --- catalog -------------------------------------------------------------
    T("list_workspace_contents", "Catalog",
      "List the datasets inside a geodatabase or folder. Defaults to the "
      "project's default geodatabase.",
      P("workspace", "str", None, "Geodatabase or folder path."),
      P("wildcard", "str", None, 'Name filter, e.g. "road*".'),
      P("include_details", "bool", False,
        "Also describe each feature class (type, CRS, row count)."),
      P("limit", "int", 500, "Maximum names per category.")),

    T("list_folder", "Catalog",
      "List GIS files and subfolders on disk. Defaults to the project home "
      "folder.",
      P("folder", "str", None, "Folder to list."),
      P("pattern", "str", None, "Substring filter on the file name."),
      P("recursive", "bool", False, "Walk subfolders."),
      P("only_data", "bool", True, "Only list recognised GIS/data files."),
      P("limit", "int", 500, "Maximum entries to return.")),

    T("describe_dataset", "Catalog",
      "Describe any dataset by path -- type, geometry, CRS, extent, fields and "
      "row count -- without adding it to a map.",
      P("path", "str", REQUIRED, "Dataset path.")),

    T("search_data", "Catalog",
      "Find datasets by name across the project's geodatabase, home folder and "
      "folder connections. The quickest way to locate data before adding it.",
      P("name", "str", None, "Substring to search for."),
      P("workspaces", "list[str]", None, "Restrict the search to these workspaces."),
      P("limit", "int", 100, "Maximum matches to return.")),

    T("get_project_items", "Catalog",
      "Folder connections, database connections and toolboxes registered in "
      "the project."),

    T("add_folder_connection", "Catalog",
      "Register a folder with the project so its data is easy to browse.",
      P("folder", "str", REQUIRED, "Folder path."),
      P("alias", "str", None, "Display name.")),

    # --- utility -------------------------------------------------------------
    T("execute_arcpy_code", "Utility",
      "Run Python inside ArcGIS Pro. arcpy is already imported and "
      "arcpy.mp.ArcGISProject('CURRENT') is the open project. Variables "
      "persist between calls, print() output is captured, and the value of a "
      "final expression is returned. Use this whenever no dedicated tool "
      "covers the task.",
      P("code", "str", REQUIRED, "Python source to run."),
      P("reset_namespace", "bool", False,
        "Forget variables kept from earlier calls."),
      P("timeout_seconds", "int", 600,
        "Stop the code after this many seconds (0 = no limit). A call blocked "
        "inside a tool or an external process stops when it returns.")),

    T("get_pump_status", "Utility",
      "Report whether the optional Python bridge's main-thread dispatcher is "
      "running. The add-in itself needs no pump (it uses QueuedTask.Run on "
      "Pro's Main CIM Thread); when the bridge is absent this reports that."),

    T("stop_pump", "Utility",
      "Stop the optional Python bridge's main-thread dispatcher, if one is "
      "running. The add-in itself has no pump to stop."),

    T("run_batch", "Utility",
      "Run several commands in one round trip -- use this instead of separate tool "
      "calls for multi-step workflows (consecutive C# commands also share one MCT task).",
      P("commands", "list[dict]", REQUIRED,
        'e.g. [{"command": "set_layer_visibility", "params": {"layer_name": '
        '"roads", "visible": true}}].'),
      P("continue_on_error", "bool", False,
        "Keep going after a failed step instead of stopping.")),
]

BY_NAME = {tool.name: tool for tool in CATALOG}


def groups() -> Dict[str, List[Tool]]:
    out: Dict[str, List[Tool]] = {}
    for tool in CATALOG:
        out.setdefault(tool.group, []).append(tool)
    return out

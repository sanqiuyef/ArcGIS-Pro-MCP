using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using ArcGIS.Desktop.Core;
using ArcGIS.Desktop.Layouts;
using ArcGIS.Desktop.Mapping;
using ArcGISProMCP.Bridge;

namespace ArcGISProMCP.Commands
{
    /// <summary>
    /// Fast-path helpers added to cut agent round trips and wall time.
    ///
    /// project_snapshot returns the orientation state (project, maps, layouts,
    /// active view, compact layer list) in one call instead of three or four.
    ///
    /// finalize_layout renders one preview at low DPI and exports the final
    /// file at full DPI in the same round trip, so the model can look at the
    /// result and deliver it without an extra preview->export turn.
    /// </summary>
    internal static class PerformanceCommands
    {
        private const string SessionGroup = "session";
        private const string LayoutGroup = "layout";

        public static void Register()
        {
            CommandRouter.Register("project_snapshot", SessionGroup,
                "One-call orientation: project paths, maps, layouts, active view and "
                + "a compact layer list (names/visibility/type only).",
                Snapshot);
            CommandRouter.Register("finalize_layout", LayoutGroup,
                "Preview (low DPI, returned as image) and export the final layout "
                + "(PDF/PNG/JPG/TIF, full DPI) in one call.",
                FinalizeLayout);
        }

        private static object Snapshot(Params parameters)
        {
            var project = MapHelpers.RequireProject();
            var includeBasemap = parameters.GetBool("include_basemap");

            var maps = project.GetItems<MapProjectItem>().Select(item =>
            {
                var m = item.GetMap();
                return new Dictionary<string, object>
                {
                    ["name"] = m.Name,
                    ["map_type"] = m.MapType.ToString(),
                    ["layer_count"] = m.GetLayersAsFlattenedList().Count,
                    ["table_count"] = m.GetStandaloneTablesAsFlattenedList().Count,
                    ["spatial_reference"] = m.SpatialReference?.Name,
                };
            }).ToList();

            var activeLayout = LayoutView.Active?.Layout;
            var activeMap = MapView.Active?.Map;
            var view = new Dictionary<string, object>
            {
                ["view_type"] = activeLayout != null ? "layout" : (activeMap != null ? "map" : "none"),
                ["active_layout"] = activeLayout?.Name,
                ["active_map"] = activeMap?.Name,
                ["active_map_frame"] = LayoutView.Active?.ActivatedMapFrame?.Name,
            };
            try
            {
                var selected = LayoutView.Active?.GetSelectedElements();
                view["selected_count"] = selected?.Count() ?? 0;
            }
            catch { /* layout view may not be ready */ }

            Map target = activeMap;
            var requested = parameters.GetString("map_name");
            if (!string.IsNullOrWhiteSpace(requested))
            {
                var item = project.GetItems<MapProjectItem>().FirstOrDefault(
                    i => string.Equals(i.Name, requested, StringComparison.OrdinalIgnoreCase));
                if (item == null)
                {
                    throw new ArgumentException(
                        $"Map not found: {requested}. Available maps: "
                        + (maps.Count == 0 ? "(none)" : string.Join(", ", maps.Select(m => (string)m["name"]))));
                }
                target = item.GetMap();
            }
            else if (target == null)
            {
                target = project.GetItems<MapProjectItem>().FirstOrDefault()?.GetMap();
            }

            Dictionary<string, object> mapSection = null;
            if (target != null)
            {
                var layers = new List<Dictionary<string, object>>();
                var all = target.GetLayersAsFlattenedList();
                for (var i = 0; i < all.Count; i++)
                {
                    var layer = all[i];
                    var isBasemap = layer is TiledServiceLayer || layer is VectorTileLayer;
                    if (!includeBasemap && isBasemap) continue;
                    var compact = new Dictionary<string, object>
                    {
                        ["index"] = i,
                        ["name"] = layer.Name,
                        ["visible"] = layer.IsVisible,
                        ["layer_type"] = layer.GetType().Name,
                        ["is_group"] = layer is GroupLayer,
                        ["is_basemap"] = isBasemap,
                    };
                    try
                    {
                        if (layer is BasicFeatureLayer basic && !string.IsNullOrEmpty(basic.DefinitionQuery))
                            compact["definition_query"] = basic.DefinitionQuery;
                    }
                    catch { }
                    try
                    {
                        if (layer is FeatureLayer feature)
                            compact["geometry_type"] = feature.ShapeType.ToString();
                    }
                    catch { }
                    layers.Add(compact);
                }
                mapSection = new Dictionary<string, object>
                {
                    ["name"] = target.Name,
                    ["layer_count"] = layers.Count,
                    ["layers"] = layers,
                };
            }

            var result = new Dictionary<string, object>
            {
                ["project"] = new Dictionary<string, object>
                {
                    ["path"] = project.URI,
                    ["name"] = project.Name,
                    ["home_folder"] = project.HomeFolderPath,
                    ["default_geodatabase"] = project.DefaultGeodatabasePath,
                },
                ["maps"] = maps,
                ["layouts"] = project.GetItems<LayoutProjectItem>().Select(i => i.Name).ToList(),
                ["view"] = view,
                ["hint"] = "Compact overview. Use get_layer_info / inspect_layout for one layer or layout in detail.",
            };
            if (mapSection != null) result["map"] = mapSection;
            return result;
        }

        private static object FinalizeLayout(Params parameters)
        {
            var project = MapHelpers.RequireProject();
            var name = parameters.Require("layout_name");
            var items = project.GetItems<LayoutProjectItem>().ToList();
            var match = items.FirstOrDefault(
                            item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            if (match == null)
                throw new ArgumentException(
                    $"Layout not found: {name}. Available: "
                    + (items.Count == 0 ? "(none)" : string.Join(", ", items.Select(i => i.Name))));
            var layout = match.GetLayout();

            var outputPath = parameters.Require("output_path");
            if (!Path.IsPathRooted(outputPath))
                outputPath = Path.Combine(project.HomeFolderPath, outputPath);
            var directory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var dpi = parameters.GetInt("dpi", 300);
            var format = LayoutFormatFor(outputPath, dpi);
            if (!format.ValidateOutputFilePath())
                throw new InvalidOperationException($"ArcGIS Pro will not write to {outputPath}");

            var preview = parameters.GetBool("preview", true);
            var previewDpi = parameters.GetInt("preview_dpi", 100);
            var result = new Dictionary<string, object>
            {
                ["layout"] = layout.Name,
                ["exported"] = outputPath,
                ["dpi"] = dpi,
            };

            var started = Stopwatch.StartNew();
            layout.Export(format);
            result["export_seconds"] = Math.Round(started.Elapsed.TotalSeconds, 3);
            if (File.Exists(outputPath))
                result["size_bytes"] = new FileInfo(outputPath).Length;

            if (preview)
            {
                var temp = Path.Combine(Path.GetTempPath(),
                    $"arcgis_mcp_layout_{Guid.NewGuid():N}.png");
                try
                {
                    layout.Export(new PNGFormat { OutputFileName = temp, Resolution = previewDpi });
                    if (File.Exists(temp))
                    {
                        result["preview_dpi"] = previewDpi;
                        result["image_base64"] = Convert.ToBase64String(File.ReadAllBytes(temp));
                        result["image_format"] = "png";
                        result["preview_note"] = "Low-DPI preview rendered in the same call; "
                                               + "the exported file above is the full-DPI deliverable.";
                    }
                }
                finally
                {
                    try { File.Delete(temp); } catch { /* temp file */ }
                }
            }
            return result;
        }

        private static ExportFormat LayoutFormatFor(string path, int dpi)
        {
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".pdf": return new PDFFormat { OutputFileName = path, Resolution = dpi };
                case ".png": return new PNGFormat { OutputFileName = path, Resolution = dpi };
                case ".jpg":
                case ".jpeg": return new JPEGFormat { OutputFileName = path, Resolution = dpi };
                case ".tif":
                case ".tiff": return new TIFFFormat { OutputFileName = path, Resolution = dpi };
                default:
                    throw new ArgumentException(
                        $"Unsupported export format '{Path.GetExtension(path)}'. Use .pdf, .png, .jpg or .tif.");
            }
        }
    }
}

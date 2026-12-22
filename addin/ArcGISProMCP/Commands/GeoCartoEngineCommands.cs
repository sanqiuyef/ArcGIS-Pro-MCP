using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using ArcGISProMCP.Bridge;
using ArcGISProMCP.GeoCarto;
using GeoCartoBridge;

namespace ArcGISProMCP.Commands
{
    /// <summary>
    /// The GeoCarto cartography tools, all in-process C# (no Python child
    /// processes). The algorithms live in ArcGISProMCP.GeoCarto.* and the JSON
    /// presets/assets are embedded in the assembly.
    /// </summary>
    internal static class GeoCartoEngineCommands
    {
        private const string Group = "cartography";

        public static void Register()
        {
            CommandRouter.RegisterAsync("classify_values", Group,
                "Skew-aware adaptive breaks for a numeric sample.",
                p => Task.FromResult<object>(Out(ClassifyEngine.AutoBreaks(
                    ArrayOf(p, "values"), p.GetInt("classes", 7), p.GetString("method", "auto")))));

            CommandRouter.RegisterAsync("run_map_qa", Group,
                "Run the 24 academic cartography QA rules.",
                RunMapQaAsync);

            CommandRouter.RegisterAsync("academic_preflight", Group,
                "Inspect a real layout and run the 24 QA rules.",
                AcademicPreflightAsync);

            CommandRouter.RegisterAsync("check_figure_consistency", Group,
                "Compare extent/breaks/colors across a figure series.",
                CheckFigureConsistencyAsync);

            CommandRouter.RegisterAsync("cloud_cache_stats", Group,
                "Inspect the GeoCarto raster hot-cache directory.",
                CloudCacheStatsAsync);

            CommandRouter.RegisterAsync("optimize_layout", Group,
                "Collision-free journal layout placement (T05).",
                OptimizeLayoutAsync);

            CommandRouter.RegisterAsync("render_academic_map", Group,
                "Plan an academic figure (or drive the live project).",
                RenderAcademicAsync);

            CommandRouter.RegisterAsync("analyze_water_context", Group,
                "Detect coastal/lake context and recommend basemaps.",
                AnalyzeWaterContextAsync);

            CommandRouter.RegisterAsync("plan_multipanel_layout", Group,
                "Plan triple, pair, inset or small-multiples panels.",
                PlanMultipanelAsync);

            CommandRouter.RegisterAsync("get_spatial_stats_symbology", Group,
                "CIM symbology for spatial statistics and rivers.",
                SpatialStatsSymbologyAsync);

            CommandRouter.RegisterAsync("discover_local_data", Group,
                "Find offline DEM/landcover/population/admin data.",
                DiscoverLocalDataAsync);

            CommandRouter.RegisterAsync("fetch_admin_boundary", Group,
                "Fetch Chinese admin boundaries from DataV.",
                FetchAdminBoundaryAsync);

            CommandRouter.RegisterAsync("analyze_spatiotemporal_evolution", Group,
                "Centroids, SDE ellipses and KDE over periods.",
                SpatiotemporalAsync);

            CommandRouter.RegisterAsync("generate_terrain_profile", Group,
                "A-A' terrain profile from a DEM or arrays.",
                TerrainProfileAsync);
        }

        // ------------------------------------------------------------ helpers

        private static object Out(JsonNode node)
        {
            return node == null ? null : JsonSerializer.SerializeToElement(node);
        }

        private static JsonObject Args(Params parameters)
        {
            if (parameters.Root.ValueKind == JsonValueKind.Object)
                return JsonNode.Parse(parameters.Root.GetRawText()) as JsonObject ?? new JsonObject();
            return new JsonObject();
        }

        private static JsonNode Node(Params parameters, string name)
        {
            if (!parameters.Has(name)) return null;
            var raw = parameters.Raw(name);
            if (raw.ValueKind == JsonValueKind.Undefined || raw.ValueKind == JsonValueKind.Null) return null;
            return JsonNode.Parse(raw.GetRawText());
        }

        private static JsonArray ArrayOf(Params parameters, string name)
        {
            return Node(parameters, name) as JsonArray ?? throw new ArgumentException($"{name} must be an array");
        }

        private static JsonObject ObjectOf(Params parameters, string name)
        {
            return Node(parameters, name) as JsonObject;
        }

        private static JsonNode OutNode(object value)
        {
            if (value == null) return null;
            if (value is JsonNode node) return node;
            return JsonSerializer.SerializeToNode(value);
        }

        // ------------------------------------------------------------ QA

        private static Task<object> RunMapQaAsync(Params parameters)
        {
            var spec = ObjectOf(parameters, "spec") ?? new JsonObject();
            var layoutMeta = ObjectOf(parameters, "layout_meta");
            JsonNode profile = null;
            var profileName = parameters.GetString("profile");
            if (!string.IsNullOrWhiteSpace(profileName))
                profile = CartographyRules.GetPublicationProfile(profileName);
            var report = MapQaChecker.RunMapQa(spec, layoutMeta, profile);
            if (parameters.GetBool("as_markdown"))
                report["markdown"] = MapQaChecker.FormatQaMarkdown(report);
            return Task.FromResult<object>(Out(report));
        }

        private static Task<object> CheckFigureConsistencyAsync(Params parameters)
        {
            var figures = ArrayOf(parameters, "figures");
            var fields = Node(parameters, "fields") as JsonArray;
            return Task.FromResult<object>(Out(MapQaChecker.CheckSeriesConsistency(figures, fields)));
        }

        private static async Task<object> AcademicPreflightAsync(Params parameters)
        {
            var args = Args(parameters);
            var layout = args["layout"] as JsonObject;
            if (layout == null || layout["elements"] is not JsonArray)
                throw new InvalidOperationException(
                    "academic_preflight requires the ArcGIS Pro add-in inspect_layout step (layout data is missing)");

            var spec = (args["spec"] as JsonObject)?.DeepClone() as JsonObject ?? new JsonObject();
            JsonNode profile = null;
            var profileName = args["profile"]?.ToString();
            if (!string.IsNullOrWhiteSpace(profileName))
                profile = CartographyRules.GetPublicationProfile(profileName);

            var elements = layout["elements"] as JsonArray ?? new JsonArray();
            var layoutMeta = new JsonObject
            {
                ["elements"] = elements.DeepClone(),
                ["broken_sources"] = args["broken_sources"]?.DeepClone() ?? new JsonArray(),
            };
            var widthNode = layout["page_width_mm"];
            var heightNode = layout["page_height_mm"];
            if (widthNode != null && heightNode != null
                && double.TryParse(widthNode.ToString(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var pw)
                && double.TryParse(heightNode.ToString(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var ph))
            {
                layoutMeta["page_mm"] = new JsonArray(pw, ph);
            }

            var frames = new JsonArray();
            var scalebars = new JsonArray();
            var fonts = new JsonArray();
            var sizes = new JsonArray();
            var legendItems = new JsonArray();
            var headings = new JsonArray();
            var crsNoteMissing = string.IsNullOrEmpty(spec["crs_note"]?.ToString());
            var sourceNoteMissing = string.IsNullOrEmpty(spec["source_note"]?.ToString());
            foreach (var elementNode in elements)
            {
                if (elementNode is not JsonObject element) continue;
                var kind = element["kind"]?.ToString();
                if (kind == "map_frame")
                    frames.Add(new JsonObject { ["name"] = element["name"]?.DeepClone(), ["map"] = element["map"]?.DeepClone() });
                if (kind == "scalebar")
                    scalebars.Add(new JsonObject
                    {
                        ["name"] = element["name"]?.DeepClone(),
                        ["map_frame"] = element["map_frame"]?.DeepClone(),
                        ["unit"] = element["unit"]?.DeepClone(),
                    });
                var fontName = element["font_name"]?.ToString();
                if (kind != null && !string.IsNullOrWhiteSpace(fontName)) fonts.Add(fontName);
                foreach (var key in new[] { "font_size_pt", "title_size_pt", "item_size_pt" })
                {
                    if (element[key] != null && double.TryParse(element[key].ToString(),
                            System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var size))
                        sizes.Add(size);
                }
                if (kind == "legend" && element["items"] is JsonArray items)
                {
                    foreach (var item in items)
                        if (item != null && !string.IsNullOrWhiteSpace(item.ToString())) legendItems.Add(item.ToString());
                }
                if (kind == "text")
                {
                    var text = element["text"]?.ToString() ?? "";
                    var lower = text.ToLowerInvariant();
                    if (crsNoteMissing && (lower.Contains("坐标系") || lower.Contains("coordinate")
                                           || lower.Contains("projection") || lower.Contains("wkid")))
                    {
                        spec["crs_note"] = text;
                        crsNoteMissing = false;
                    }
                    if (sourceNoteMissing && (lower.Contains("来源") || lower.Contains("source")
                                              || lower.Contains("数据")))
                    {
                        spec["source_note"] = text;
                        sourceNoteMissing = false;
                    }
                    if (System.Text.RegularExpressions.Regex.IsMatch(text, @"^\s*[(（][a-zA-Z][)）]\s*\S"))
                        headings.Add(text);
                }
            }
            if (frames.Count > 0) layoutMeta["frames"] = frames;
            if (scalebars.Count > 0) layoutMeta["scalebars"] = scalebars;
            if (fonts.Count > 0) layoutMeta["fonts"] = fonts;
            if (sizes.Count > 0) layoutMeta["font_sizes_pt"] = sizes;
            if (legendItems.Count > 0) layoutMeta["legend_items"] = legendItems;
            if (headings.Count > 0 && (spec["titles"] == null))
                spec["titles"] = headings.DeepClone();

            var outputPath = args["output_path"]?.ToString();
            if (!string.IsNullOrWhiteSpace(outputPath))
            {
                double? placed = null;
                if (args["placed_width_mm"] != null && double.TryParse(args["placed_width_mm"].ToString(),
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var placedValue))
                    placed = placedValue;
                var info = MapQaChecker.InspectExport(outputPath, placed);
                var exportNode = spec["export"] as JsonObject ?? new JsonObject();
                var addition = MapQaChecker.ExportQaSpec(info, placed);
                if (addition != null)
                    foreach (var kv in addition)
                        exportNode[kv.Key] = kv.Value?.DeepClone();
                spec["export"] = exportNode;
            }
            var report = MapQaChecker.RunMapQa(spec, layoutMeta, profile);
            report["layout"] = layout["layout"]?.DeepClone();
            if (args["as_markdown"] is JsonValue md && md.TryGetValue<bool>(out var asMarkdown) && asMarkdown)
                report["markdown"] = MapQaChecker.FormatQaMarkdown(report);
            return Out(report);
        }

        // ------------------------------------------------------------ simple lookups

        private static Task<object> CloudCacheStatsAsync(Params parameters)
        {
            var args = Args(parameters);
            var cacheDir = args["cache_dir"]?.ToString() ?? "";
            var maxMb = args["max_cache_mb"] != null
                && double.TryParse(args["max_cache_mb"].ToString(),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var parsed)
                ? parsed : 1024;
            return Task.FromResult<object>(Out(CloudDataEngine.CacheStats(cacheDir, maxMb)));
        }

        private static Task<object> OptimizeLayoutAsync(Params parameters)
        {
            var args = Args(parameters);
            var hasPolygons = args.ContainsKey("polygons") && args["polygons"] != null;
            var hasSample = args.ContainsKey("sample_kind") && args["sample_kind"] != null;
            if (hasPolygons == hasSample)
                throw new InvalidOperationException("Provide exactly one of polygons or sample_kind");
            JsonArray polygons;
            if (hasPolygons) polygons = args["polygons"] as JsonArray ?? throw new ArgumentException("polygons must be an array");
            else polygons = LayoutOptimizer.SampleRegionPolygons(args["sample_kind"]?.ToString());
            var options = new JsonObject();
            foreach (var key in new[] { "frame_rect", "margin", "pad", "grid_size" })
                if (args.ContainsKey(key) && args[key] != null) options[key] = args[key].DeepClone();
            return Task.FromResult<object>(Out(LayoutOptimizer.OptimizeJournalLayout(polygons, options)));
        }

        private static Task<object> AnalyzeWaterContextAsync(Params parameters)
        {
            var args = Args(parameters);
            var bbox = new List<double>();
            if (args["bbox_wgs84"] is JsonArray arr)
                foreach (var v in arr)
                    if (v != null && double.TryParse(v.ToString(), System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var d))
                        bbox.Add(d);
            var gridSize = args["grid_size"] != null && int.TryParse(args["grid_size"].ToString(), out var g) ? g : 64;
            var result = WaterContext.AnalyzeWaterContext(
                bbox.ToArray(),
                args["raster_path"]?.ToString(),
                args["landcover_system"]?.ToString(),
                gridSize);
            return Task.FromResult<object>(Out(result));
        }

        private static Task<object> PlanMultipanelAsync(Params parameters)
        {
            var args = Args(parameters);
            var family = (args["family"]?.ToString() ?? "").Trim().ToLowerInvariant();
            double[] pageMm = null;
            if (args["page_mm"] is JsonArray pageArr)
            {
                pageMm = pageArr.Where(v => v != null)
                    .Select(v => double.Parse(v.ToString(), System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            }
            else if (!string.IsNullOrWhiteSpace(args["profile"]?.ToString()))
            {
                var profile = CartographyRules.GetPublicationProfile(args["profile"].ToString());
                if (profile?["page_mm"] is JsonArray pp)
                    pageMm = pp.Where(v => v != null)
                        .Select(v => double.Parse(v.ToString(), System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            }
            if (pageMm == null && family != "small_multiples")
                pageMm = new[] { 420.0, 297.0 };
            var english = args["english"] != null && bool.TryParse(args["english"].ToString(), out var en) && en;
            if (family == "small_multiples")
            {
                int nPanels = args["n_panels"] != null && int.TryParse(args["n_panels"].ToString(), out var np) ? np : 4;
                int? columns = args["columns"] != null && int.TryParse(args["columns"].ToString(), out var col) ? col : null;
                double aspect = args["region_aspect"] != null
                    && double.TryParse(args["region_aspect"].ToString(),
                        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
                        out var ra) ? ra : 1.0;
                bool sharedLegend = !(args["shared_legend"] != null && bool.TryParse(args["shared_legend"].ToString(), out var sl) && !sl);
                var result = CartographyRules.PlanSmallMultiples(
                    nPanels, aspect, args["titles"] as JsonArray, columns,
                    pageMm ?? new[] { 420.0, 297.0 }, english, sharedLegend);
                return Task.FromResult<object>(Out(result));
            }
            bool includeSouthSea = !(args["include_south_sea"] != null && bool.TryParse(args["include_south_sea"].ToString(), out var ss) && !ss);
            return Task.FromResult<object>(Out(CartographyRules.PlanStudyAreaLayout(family, pageMm, english, includeSouthSea)));
        }

        private static Task<object> SpatialStatsSymbologyAsync(Params parameters)
        {
            var args = Args(parameters);
            var kind = (args["kind"]?.ToString() ?? "").Trim().ToLowerInvariant();
            var english = args["english"] != null && bool.TryParse(args["english"].ToString(), out var en) && en;
            switch (kind)
            {
                case "gi_bin":
                    return Task.FromResult<object>(Out(CartographyRules.GiBinSymbology(
                        args["field"]?.ToString() ?? "Gi_Bin", english)));
                case "lisa_cotype":
                    return Task.FromResult<object>(Out(CartographyRules.LisaCotypeSymbology(
                        args["field"]?.ToString() ?? "COType", english)));
                case "signed_diverging":
                    if (args["values"] == null || args["field"] == null)
                        throw new InvalidOperationException("signed_diverging requires values and field");
                    int classes = args["classes"] != null && int.TryParse(args["classes"].ToString(), out var cl) ? cl : 7;
                    return Task.FromResult<object>(Out(CartographyRules.SignedDivergingSymbology(
                        args["values"] as JsonArray, args["field"].ToString(), classes, english)));
                case "river_order":
                    return Task.FromResult<object>(Out(CartographyRules.RiverOrderSymbology(
                        args["field"]?.ToString() ?? "ORDER", english)));
                case "admin_seat":
                    return Task.FromResult<object>(Out(CartographyRules.AdminSeatSymbology(
                        args["level"]?.ToString() ?? "city", english, args["label_field"]?.ToString())));
                case "ten_dash_line":
                    return Task.FromResult<object>(Out(CartographyRules.TenDashLineSymbology(english)));
                default:
                    return Task.FromResult<object>(Out(CartographyRules.LoadRules()));
            }
        }

        private static Task<object> DiscoverLocalDataAsync(Params parameters)
        {
            var args = Args(parameters);
            var root = args["data_root"]?.ToString();
            if (string.IsNullOrWhiteSpace(root)) root = Environment.GetEnvironmentVariable("GEOCARTO_DATA_ROOT");
            var catalog = args["cog_catalog"]?.ToString();
            if (string.IsNullOrWhiteSpace(catalog)) catalog = Environment.GetEnvironmentVariable("GEOCARTO_COG_CATALOG");
            var result = new JsonObject
            {
                ["local_data"] = !string.IsNullOrWhiteSpace(root) ? CloudDataEngine.DiscoverLocalDataSources(root)?.DeepClone() : null,
                ["custom_cog_catalog"] = !string.IsNullOrWhiteSpace(catalog) ? CloudDataEngine.LoadCustomCogCatalog(catalog)?.DeepClone() : new JsonObject(),
            };
            return Task.FromResult<object>(Out(result));
        }

        private static Task<object> FetchAdminBoundaryAsync(Params parameters)
        {
            var args = Args(parameters);
            var query = args["query"]?.ToString();
            var includeSub = args["include_sub_districts"] != null && bool.TryParse(args["include_sub_districts"].ToString(), out var sub) && sub;
            var result = AdminBoundaryEngine.FetchAdminBoundary(
                query,
                includeSubDistricts: includeSub,
                outputFormat: args["output_format"]?.ToString() ?? "geojson",
                targetCrs: args["target_crs"]?.ToString() ?? "EPSG:4326",
                outputPath: args["output_path"]?.ToString(),
                localPath: args["local_path"]?.ToString(),
                cacheDir: args["cache_dir"]?.ToString());
            return Task.FromResult<object>(Out(result));
        }

        private static Task<object> SpatiotemporalAsync(Params parameters)
        {
            return Task.FromResult<object>(Out(SpatialEvolution.AnalyzeSpatiotemporalEvolution(Args(parameters))));
        }

        private static Task<object> TerrainProfileAsync(Params parameters)
        {
            return Task.FromResult<object>(Out(TerrainProfile.GenerateTerrainProfile(Args(parameters))));
        }

        // ------------------------------------------------------------ render plan/live

        private static async Task<object> RenderAcademicAsync(Params parameters)
        {
            var args = Args(parameters);
            var mode = args["mode"]?.ToString() ?? "plan";
            if (!string.Equals(mode, "live", StringComparison.OrdinalIgnoreCase))
            {
                var plan0 = StandaloneAcademicRenderer.BuildPlan(args);
                return Out(plan0);
            }

            var started = DateTime.UtcNow;
            var requestNode = (JsonObject)args.DeepClone();
            requestNode["mode"] = "plan";
            var planNode = StandaloneAcademicRenderer.BuildPlan(requestNode);
            var plan = JsonSerializer.SerializeToElement(planNode);

            var strictQa = !(args["strict_qa"] is JsonValue sq && sq.TryGetValue<bool>(out var sqv) && !sqv);
            var qa = planNode["qa_report"];
            var qaPassed = qa?["passed"] is JsonValue pv && pv.TryGetValue<bool>(out var pass) && pass;
            if (strictQa && !qaPassed)
            {
                var fails = qa?["fail_count"]?.ToString() ?? "0";
                var warns = qa?["warn_count"]?.ToString() ?? "0";
                var missing = qa?["unknown_count"]?.ToString() ?? "0";
                throw new InvalidOperationException(
                    $"QA preflight failed ({fails} fail, {warns} warn, {missing} unknown); export blocked");
            }

            var ops = new ProOperations();
            var results = new Dictionary<string, object>();
            var completed = new List<string>();
            var mapName = planNode["map_name"]?.ToString() ?? "GeoCartoMap";
            var layoutName = planNode["layout_name"]?.ToString() ?? "GeoCartoLayout";
            var layerName = planNode["layer_name"]?.ToString() ?? "";
            var autoBasemapDone = false;
            var outputPath = planNode["output_path"]?.ToString();
            if (!string.IsNullOrWhiteSpace(outputPath))
            {
                try
                {
                    var dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                }
                catch { }
            }

            if (plan.TryGetProperty("live_steps", out var steps) && steps.ValueKind == JsonValueKind.Array)
            {
                foreach (var step in steps.EnumerateArray())
                {
                    if (!step.TryGetProperty("enabled", out var enabled) || enabled.ValueKind != JsonValueKind.True)
                        continue;
                    var name = Text(step, "name") ?? "";
                    var stepArgs = RewriteNames(
                        step.GetProperty("arguments"),
                        Text(plan, "map_name"), mapName,
                        Text(plan, "layer_name"), layerName,
                        Text(plan, "layout_name"), layoutName);
                    if (name == "ensure_project")
                    {
                        var obj = JsonNode.Parse(stepArgs.GetRawText())!.AsObject();
                        if (args["aprx_path"] != null && args["aprx_path"] is JsonValue apv)
                            obj["aprx_path"] = apv.ToString();
                        obj["create_if_missing"] = args["create_project_if_missing"] != null
                            && bool.TryParse(args["create_project_if_missing"].ToString(), out var cpm) && cpm;
                        stepArgs = JsonSerializer.SerializeToElement(obj);
                    }

                    var stepResult = await RunLiveStepAsync(ops, name, stepArgs).ConfigureAwait(false);
                    results[name] = stepResult;
                    completed.Add(name);
                    if (name == "create_map")
                    {
                        mapName = ResultName(stepResult, "map") ?? mapName;
                        if (!autoBasemapDone && plan.TryGetProperty("auto_basemap", out var ab) && ab.ValueKind == JsonValueKind.True)
                        {
                            autoBasemapDone = true;
                            var basemaps = await AddRecommendedBasemapsAsync(ops, plan, mapName).ConfigureAwait(false);
                            if (basemaps.Count > 0) results["auto_basemaps"] = basemaps;
                        }
                    }
                    else if (name == "add_layer")
                    {
                        layerName = ResultName(stepResult, "layer") ?? layerName;
                    }
                    else if (name == "create_layout")
                    {
                        layoutName = ResultName(stepResult, "layout") ?? layoutName;
                    }
                }
            }

            return new Dictionary<string, object>
            {
                ["mode"] = "live",
                ["ok"] = true,
                ["output_path"] = outputPath,
                ["qa_passed"] = qaPassed,
                ["plan"] = plan,
                ["bridge_results"] = results,
                ["steps_completed"] = completed,
                ["map_name"] = mapName,
                ["layout_name"] = layoutName,
                ["elapsed_ms"] = (DateTime.UtcNow - started).TotalMilliseconds,
            };
        }

        private static Task<object> RunLiveStepAsync(ProOperations ops, string name, JsonElement args)
        {
            switch (name)
            {
                case "ensure_project": return ops.EnsureProjectAsync(args);
                case "create_map": return ops.CreateMapAsync(args);
                case "add_layer": return ops.AddLayerAsync(args);
                case "style_layer": return ops.StyleLayerAsync(args);
                case "create_layout": return ops.CreateLayoutAsync(args);
                case "assemble_academic_layout": return ops.AssembleAcademicLayoutAsync(args);
                case "export_layout": return ops.ExportLayoutAsync(args);
                case "save_project": return ops.SaveProjectAsync();
                default:
                    throw new InvalidOperationException("Unsupported live render step: " + name);
            }
        }

        private static async Task<List<object>> AddRecommendedBasemapsAsync(ProOperations ops, JsonElement plan, string mapName)
        {
            var added = new List<object>();
            if (!plan.TryGetProperty("water_context", out var wc)
                || wc.ValueKind != JsonValueKind.Object
                || !wc.TryGetProperty("recommended_basemaps", out var rec)
                || rec.ValueKind != JsonValueKind.Array)
                return added;
            foreach (var basemap in rec.EnumerateArray())
            {
                if (basemap.ValueKind != JsonValueKind.Object) continue;
                var url = Text(basemap, "url");
                if (string.IsNullOrWhiteSpace(url)) continue;
                var node = new JsonObject
                {
                    ["map_name"] = mapName,
                    ["data_path"] = url,
                    ["layer_name"] = Text(basemap, "name") ?? "basemap",
                    ["visible"] = true,
                };
                if (basemap.TryGetProperty("transparency", out var tr) && tr.ValueKind == JsonValueKind.Number)
                    node["transparency"] = tr.GetDouble();
                var blend = Text(basemap, "blend_mode");
                if (!string.IsNullOrWhiteSpace(blend)) node["blend_mode"] = blend;
                var result = await ops.AddLayerAsync(JsonSerializer.SerializeToElement(node)).ConfigureAwait(false);
                added.Add(new Dictionary<string, object>
                {
                    ["name"] = Text(basemap, "name"),
                    ["result"] = result,
                });
            }
            return added;
        }

        private static string Text(JsonElement element, string key)
        {
            return element.ValueKind == JsonValueKind.Object
                   && element.TryGetProperty(key, out var value)
                   && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
        }

        private static string ResultName(object result, string key)
        {
            if (result is IDictionary<string, object> dictionary
                && dictionary.TryGetValue(key, out var value))
                return value as string;
            return null;
        }

        private static JsonElement RewriteNames(JsonElement args,
            string oldMap, string newMap, string oldLayer, string newLayer,
            string oldLayout, string newLayout)
        {
            if (args.ValueKind != JsonValueKind.Object) return args;
            if (oldMap == newMap && oldLayer == newLayer && oldLayout == newLayout)
                return args;
            var node = JsonNode.Parse(args.GetRawText())!.AsObject();
            foreach (var pair in node.ToList())
            {
                if (pair.Value is not JsonValue value || !value.TryGetValue<string>(out var text)) continue;
                var replacement = pair.Key switch
                {
                    "map_name" when !string.IsNullOrEmpty(oldMap) && text == oldMap => newMap,
                    "layer_name" when !string.IsNullOrEmpty(oldLayer) && text == oldLayer => newLayer,
                    "layout_name" when !string.IsNullOrEmpty(oldLayout) && text == oldLayout => newLayout,
                    _ => null,
                };
                if (replacement != null) node[pair.Key] = replacement;
            }
            return JsonSerializer.SerializeToElement(node);
        }
    }
}

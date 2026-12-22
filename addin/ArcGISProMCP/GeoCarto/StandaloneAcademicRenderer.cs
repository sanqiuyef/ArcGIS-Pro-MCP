using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ArcGISProMCP.GeoCarto
{
    /// <summary>
    /// Pure-C# port of the GeoCarto standalone renderer's deterministic "plan" path
    /// (request validation, data resolution, classification, T05 layout optimisation,
    /// water context, texts, QA and live-step description).  It keeps the Python
    /// module's JSON contract field-for-field and never invokes Python, GDAL,
    /// ArcPy or any external process.  Raster sampling (GDAL) and cloud raster
    /// fetching are intentionally unsupported here and report a clear error;
    /// requests that carry values/breaks, polygons/sample_kind/bbox_wgs84 work
    /// identically to the Python implementation without an external runtime.
    /// </summary>
    internal static class StandaloneAcademicRenderer
    {
        // ------------------------------------------------------------------ constants -----
        private static readonly string[] CLASSIFY_METHODS = { "auto", "jenks", "nice", "log" };
        private static readonly string[] BLEND_MODES = { "normal", "multiply", "screen", "overlay", "darken", "lighten" };
        private static readonly string[] GEOMETRY_TYPES = { "compact", "wide", "tall", "diagonal", "multi_part" };
        private static readonly string[] ELEMENTS = { "locator", "legend", "scalebar", "north_arrow" };
        private static readonly Dictionary<string, string> BASELINE_LAYOUT = new Dictionary<string, string>
        {
            ["locator"] = "TR", ["legend"] = "BR", ["scalebar"] = "BL", ["north_arrow"] = "TL",
        };
        private static readonly Dictionary<string, string> LANDCOVER_ALIASES = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["esa"] = "esa_worldcover", ["worldcover"] = "esa_worldcover",
            ["esri"] = "esri_lulc", ["lulc"] = "esri_lulc",
        };
        private const int DEFAULT_CLASSES = 7;
        private const string DEFAULT_PALETTE = "viridis";
        private const string FONT_ZH = "SimSun";
        private const string FONT_EN = "Times New Roman";
        private const string LATIN_FONT = "Times New Roman";
        private const string CRS_NOTE_ZH = "坐标系：WGS 1984 / Asia Lambert Conformal Conic（WKID 102012）";
        private const string CRS_NOTE_EN = "Coordinate system: WGS 1984 / Asia Lambert Conformal Conic (WKID 102012)";
        private const string DEFAULT_MAP_NAME = "GeoCartoMap";
        private const string DEFAULT_LAYOUT_NAME = "GeoCartoLayout";
        private static readonly double[] DEFAULT_FRAME_RECT = { 25.8, 22.8, 368.4, 242.4 };
        private static readonly double[] DEFAULT_PAGE_MM = { 420.0, 297.0 };
        private const double METRES_PER_DEGREE_LAT = 110540.0;
        private const double METRES_PER_DEGREE_LON = 111320.0;
        private const double DEFAULT_DPI = 300.0;
        private const string DASH = "\u2013";

        private static readonly HashSet<string> REQUEST_KEYS = new HashSet<string>(StringComparer.Ordinal)
        {
            "title", "english", "topic", "landcover_system", "data_path", "cloud_request", "values", "polygons",
            "sample_kind", "bbox_wgs84", "classes", "classify_method", "breaks", "class_labels", "colors",
            "legend_title", "source_note", "crs_note", "export_dpi", "output_path", "map_name", "layout_name",
            "layer_name", "frame_rect", "page_mm", "open_view", "save_project", "font",
            "locator_size", "legend_size", "scalebar_size", "north_arrow_size", "margin", "pad",
            "template", "template_pagx", "template_style", "auto_basemap", "blend_mode",
        };
        private static readonly HashSet<string> CLOUD_REQUEST_KEYS = new HashSet<string>(StringComparer.Ordinal)
        {
            "dataset_kind", "bbox_wgs84", "year", "target_crs", "resolution_m", "force_refresh",
        };
        private static readonly string[] ALLOWED_REQUEST_KEYS_SORTED =
            REQUEST_KEYS.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        private static readonly string[] ALLOWED_CLOUD_KEYS_SORTED =
            CLOUD_REQUEST_KEYS.OrderBy(k => k, StringComparer.Ordinal).ToArray();

        // ----------------------------------------------------------------- exceptions -----
        private sealed class RenderConfigException : Exception
        {
            public RenderConfigException(string message) : base(message) { }
        }

        private sealed class RenderException : Exception
        {
            public RenderException(string message) : base(message) { }
        }

        private sealed class LayoutInputException : Exception
        {
            public LayoutInputException(string message) : base(message) { }
        }

        private sealed class ClassificationValueException : Exception
        {
            public ClassificationValueException(string message) : base(message) { }
        }

        // ------------------------------------------------------------- spec models --------
        private sealed class CloudRequestSpec
        {
            public string DatasetKind;
            public double[] BboxWgs84;
            public double? Year;
            public double? ResolutionM;
            public bool ForceRefresh;
            public bool TargetIsInt;
            public long TargetInt;
            public string TargetText;
            public bool HasTarget;
        }

        private sealed class LayoutOptions
        {
            public double[] LocatorSize;
            public double[] LegendSize;
            public double[] ScalebarSize;
            public double[] NorthArrowSize;
            public double? Margin;
            public double? Pad;
        }

        private sealed class Spec
        {
            public string Title;
            public bool English;
            public string Font;
            public bool ExportDpiIsInt;
            public double ExportDpi;
            public string OutputPath;
            public string MapName;
            public string LayoutName;
            public string LayerName;
            public bool OpenView;
            public bool SaveProject;
            public string Topic;
            public string LandcoverSystem;
            public string DataPath;
            public CloudRequestSpec CloudRequest;
            public double[] Values;
            public JsonNode Polygons;
            public string SampleKind;
            public double[] BboxWgs84;
            public int? Classes;
            public string ClassifyMethod;
            public double[] Breaks;
            public string[] ClassLabels;
            public int[][] Colors;
            public string NoteLegendTitle;
            public string NoteSourceNote;
            public string NoteCrsNote;
            public double[] FrameRect;
            public double[] PageMm;
            public string TemplateName;
            public string TemplatePagx;
            public JsonObject TemplateStyle;
            public bool AutoBasemap;
            public string BlendMode;
            public LayoutOptions Options;
        }

        private sealed class DataResult
        {
            public string Source;
            public string DataPath;
            public JsonNode CloudMeta;
        }

        private sealed class Texts
        {
            public string LegendTitle;
            public string SourceNote;
            public string CrsNote;
        }

        // =================================================================== entry ========

        public static JsonObject BuildPlan(JsonObject request)
        {
            if (request == null)
                throw new RenderConfigException("request must be a dict, got NoneType");

            Spec spec = ParseRequest(request);
            DataResult data = ResolveData(spec);
            spec.DataPath = data.DataPath;                          // cloud only knows its path after fetch

            JsonObject classification = Classify(spec);
            JsonObject layout = BuildLayout(spec);
            JsonNode waterContext = BuildWaterContext(spec, layout);
            string styleBlendMode = EffectiveStyleBlendMode(spec, waterContext);
            Texts texts = BuildTexts(spec, classification, data);
            layout["qa_layout_meta"].AsObject()["page_mm"] = NumArray(spec.PageMm);

            JsonObject qaSpec = BuildQaSpec(spec, classification, texts);
            JsonObject qaReport = MapQaChecker.RunMapQa(qaSpec, layout["qa_layout_meta"], null);
            string qaMarkdown = MapQaChecker.FormatQaMarkdown(qaReport);
            JsonArray liveSteps = BuildLiveSteps(spec, classification, layout, texts, waterContext);

            var plan = new JsonObject
            {
                ["title"] = spec.Title,
                ["english"] = spec.English,
                ["font"] = spec.Font,
                ["latin_font"] = LATIN_FONT,
                ["page_mm"] = NumArray(spec.PageMm),
                ["frame_rect"] = NumArray(spec.FrameRect),
                ["export_dpi"] = CreateDpiNode(spec),
                ["data_path"] = spec.DataPath,
                ["data_source"] = data.Source,
                ["cloud_meta"] = data.CloudMeta == null ? null : CloneNode(data.CloudMeta),
                ["map_name"] = spec.MapName,
                ["layout_name"] = spec.LayoutName,
                ["layer_name"] = spec.LayerName,
                ["template"] = spec.TemplateName,
                ["template_pagx"] = spec.TemplatePagx,
                ["template_style"] = spec.TemplateStyle,
                ["auto_basemap"] = spec.AutoBasemap,
                ["blend_mode"] = styleBlendMode,
                ["style_blend_mode"] = styleBlendMode,
                ["water_context"] = waterContext,
                ["output_path"] = spec.OutputPath,
                ["open_view"] = spec.OpenView,
                ["save_project"] = spec.SaveProject,
                ["classification"] = classification,
                ["layout"] = layout,
                ["legend_title"] = texts.LegendTitle,
                ["source_note"] = texts.SourceNote,
                ["crs_note"] = texts.CrsNote,
                ["qa_spec"] = qaSpec,
                ["qa_report"] = qaReport,
                ["qa_markdown"] = JsonValue.Create(qaMarkdown),
                ["live_steps"] = liveSteps,
            };
            return plan;
        }

        private static JsonNode CreateDpiNode(Spec spec)
        {
            if (spec.ExportDpiIsInt && Math.Abs(spec.ExportDpi) < 9e18)
                return JsonValue.Create((long)Math.Round(spec.ExportDpi, MidpointRounding.ToEven));
            return JsonValue.Create(spec.ExportDpi);
        }

        // ============================================================== request parse ======

        private static Spec ParseRequest(JsonObject request)
        {
            var unknown = new List<string>();
            foreach (var pair in request)
            {
                if (!REQUEST_KEYS.Contains(pair.Key)) unknown.Add(pair.Key);
            }
            if (unknown.Count > 0)
            {
                unknown.Sort(StringComparer.Ordinal);
                throw new RenderConfigException("unknown request key(s): " + string.Join(", ", unknown) +
                                                "; allowed: " + string.Join(", ", ALLOWED_REQUEST_KEYS_SORTED));
            }

            JsonObject template = null;
            JsonNode templateNode = GetNode(request, "template");
            if (!IsNil(templateNode))
            {
                if (!IsNonEmptyText(templateNode))
                    throw new RenderConfigException("template must be a non-empty string or None");
                try
                {
                    template = CartographyPresets.GetTemplate(TextOf(templateNode));
                }
                catch (RenderConfigException) { throw; }
                catch (Exception ex) { throw new RenderConfigException(ex.Message); }
            }

            JsonNode templatePagxNode = GetNode(request, "template_pagx");
            if (!IsNil(templatePagxNode) && !IsNonEmptyText(templatePagxNode))
                throw new RenderConfigException("template_pagx must be a non-empty string or None");
            string templatePagx = IsNil(templatePagxNode) ? null : TextOf(templatePagxNode).Trim();

            bool englishDefault = template != null && BoolAt(template, "english");
            JsonNode englishNode = GetNode(request, "english");
            bool english = IsNil(englishNode) ? englishDefault : Switch(englishNode, "english");

            JsonNode fontNode = GetNode(request, "font");
            string font = null;
            if (!IsNil(fontNode))
            {
                if (!IsNonEmptyText(fontNode)) throw new RenderConfigException("font must be a non-empty string or None");
                font = TextOf(fontNode);
            }
            else if (template != null)
            {
                font = TextOf(template["font"]);
            }

            JsonNode styleNode = GetNode(request, "template_style");
            JsonObject styleOverrides = null;
            if (!IsNil(styleNode))
            {
                if (styleNode.GetValueKind() != JsonValueKind.Object)
                    throw new RenderConfigException("template_style is invalid: overrides must be a dict or None");
                styleOverrides = styleNode.AsObject();
            }
            JsonObject templateStyle;
            try
            {
                string canonicalTemplateName = template != null ? TextOf(template["name"]) : null;
                templateStyle = CartographyPresets.BuildTemplateStyle(canonicalTemplateName, styleOverrides);
            }
            catch (RenderConfigException) { throw; }
            catch (Exception ex) { throw new RenderConfigException("template_style is invalid: " + ex.Message); }

            double dpi;
            if (request.TryGetPropertyValue("export_dpi", out var dpiNode))
            {
                if (!TryNumber(dpiNode, out dpi) || dpi <= 0)
                    throw new RenderConfigException("export_dpi must be a positive number");
            }
            else
            {
                dpi = DEFAULT_DPI;
            }
            bool dpiIsInt = dpi == Math.Truncate(dpi);

            JsonNode outputPathNode = GetNode(request, "output_path");
            if (!IsNil(outputPathNode) && !IsNonEmptyText(outputPathNode))
                throw new RenderConfigException("output_path must be a non-empty string or None");
            string outputPath = IsNil(outputPathNode) ? null : TextOf(outputPathNode).Trim();

            string noteLegend = ParseNote(request, "legend_title");
            string noteSource = ParseNote(request, "source_note");
            string noteCrs = ParseNote(request, "crs_note");

            JsonNode dataPathNode = GetNode(request, "data_path");
            if (!IsNil(dataPathNode) && !IsNonEmptyText(dataPathNode))
                throw new RenderConfigException("data_path must be a non-empty string or None");
            string dataPath = IsNil(dataPathNode) ? null : TextOf(dataPathNode).Trim();

            JsonNode layerNameNode = GetNode(request, "layer_name");
            if (!IsNil(layerNameNode) && !IsNonEmptyText(layerNameNode))
                throw new RenderConfigException("layer_name must be a non-empty string or None");
            string layerName = IsNil(layerNameNode) ? null : TextOf(layerNameNode).Trim();

            JsonNode topicNode = GetNode(request, "topic");
            JsonNode landcoverNode = GetNode(request, "landcover_system");
            if (!IsNil(topicNode) && !IsNonEmptyText(topicNode))
                throw new RenderConfigException("topic must be a non-empty string or None");
            if (!IsNil(landcoverNode) && !IsNonEmptyText(landcoverNode))
                throw new RenderConfigException("landcover_system must be a non-empty string or None");
            string topic = IsNil(topicNode) ? null : TextOf(topicNode).Trim();
            string landcover = IsNil(landcoverNode) ? null : TextOf(landcoverNode).Trim();
            if (topic != null && landcover != null)
                throw new RenderConfigException("topic and landcover_system are mutually exclusive");

            JsonNode classesNode = GetNode(request, "classes");
            int? classes = null;
            if (!IsNil(classesNode))
            {
                if (!TryStrictInt(classesNode, out long cval) || cval < 2)
                    throw new RenderConfigException("classes must be an integer >= 2");
                classes = (int)cval;
            }

            string method = "auto";
            JsonNode methodNode = GetNode(request, "classify_method");
            if (!IsNil(methodNode))
            {
                if (methodNode.GetValueKind() != JsonValueKind.String)
                    throw new RenderConfigException("classify_method must be one of " + string.Join(", ", CLASSIFY_METHODS));
                method = TextOf(methodNode).Trim().ToLowerInvariant();
                if (!CLASSIFY_METHODS.Contains(method))
                    throw new RenderConfigException("classify_method must be one of " + string.Join(", ", CLASSIFY_METHODS));
            }
            else if (request.TryGetPropertyValue("classify_method", out _))
            {
                throw new RenderConfigException("classify_method must be one of " + string.Join(", ", CLASSIFY_METHODS));
            }

            JsonNode polygonsNode = GetNode(request, "polygons");
            if (!IsNil(polygonsNode) && polygonsNode.GetValueKind() != JsonValueKind.Array)
                throw new RenderConfigException("polygons must be a list of rings of (x, y) points or a NumPy array");

            string sampleKind = null;
            JsonNode sampleKindNode = GetNode(request, "sample_kind");
            if (!IsNil(sampleKindNode))
            {
                string sk = IsNonEmptyText(sampleKindNode) ? TextOf(sampleKindNode).Trim().ToLowerInvariant() : null;
                if (sk == null || !GEOMETRY_TYPES.Contains(sk))
                    throw new RenderConfigException("sample_kind must be one of " + string.Join(", ", GEOMETRY_TYPES));
                sampleKind = sk;
            }

            JsonNode cloudNode = GetNode(request, "cloud_request");
            CloudRequestSpec cloud = null;
            if (!IsNil(cloudNode)) cloud = ParseCloudRequest(cloudNode);
            if (dataPath != null && cloud != null)
                throw new RenderConfigException("give either data_path or cloud_request, not both");
            if (dataPath == null && cloud == null)
                throw new RenderConfigException("a figure needs data: give data_path (local) or cloud_request (cloud fetch)");

            JsonNode bboxNode = GetNode(request, "bbox_wgs84");
            double[] bbox = null;
            if (!IsNil(bboxNode)) bbox = ParseBbox(bboxNode);
            else if (cloud != null) bbox = (double[])cloud.BboxWgs84.Clone();

            double[] frameDefault = template != null ? ReadNumberArray(template["frame_rect"]) : (double[])DEFAULT_FRAME_RECT.Clone();
            double[] pageDefault = template != null ? ReadNumberArray(template["page_mm"]) : (double[])DEFAULT_PAGE_MM.Clone();
            JsonNode frameValueNode = GetNode(request, "frame_rect");
            JsonNode pageValueNode = GetNode(request, "page_mm");
            double[] pageMm = ParsePair(IsNil(pageValueNode) ? (JsonNode)DoubleArrayNode(pageDefault) : pageValueNode, "page_mm");
            double[] frameRect;
            if (IsNil(frameValueNode) && !IsNil(pageValueNode))
            {
                double sx = pageMm[0] / pageDefault[0];
                double sy = pageMm[1] / pageDefault[1];
                frameRect = new[]
                {
                    Round2(frameDefault[0] * sx), Round2(frameDefault[1] * sy),
                    Round2(frameDefault[2] * sx), Round2(frameDefault[3] * sy),
                };
            }
            else
            {
                frameRect = ParseRect(IsNil(frameValueNode) ? (JsonNode)DoubleArrayNode(frameDefault) : frameValueNode, "frame_rect");
            }
            if (frameRect[0] + frameRect[2] > pageMm[0] + 1e-6 || frameRect[1] + frameRect[3] > pageMm[1] + 1e-6)
                throw new RenderConfigException("frame_rect " + FormatNumberList(frameRect) +
                                                " does not fit into page_mm " + FormatNumberList(pageMm));

            double pageScale = Math.Max(0.2, Math.Min(1.0, Math.Min(pageMm[0] / 420.0, pageMm[1] / 297.0)));
            var options = new LayoutOptions();
            ParseSizeOption(request, "locator_size", pageScale, 68.0, 58.0, v => options.LocatorSize = v);
            ParseSizeOption(request, "legend_size", pageScale, 68.0, 72.0, v => options.LegendSize = v);
            ParseSizeOption(request, "scalebar_size", pageScale, 72.0, 16.0, v => options.ScalebarSize = v);
            ParseSizeOption(request, "north_arrow_size", pageScale, 12.0, 22.0, v => options.NorthArrowSize = v);

            JsonNode marginNode = GetNode(request, "margin");
            if (IsNil(marginNode))
            {
                if (pageScale < 0.999) options.Margin = Round2(6.0 * pageScale);
            }
            else
            {
                if (!TryNumber(marginNode, out double mv) || mv <= 0)
                    throw new RenderConfigException("margin must be a positive number");
                options.Margin = mv;
            }
            JsonNode padNode = GetNode(request, "pad");
            if (!IsNil(padNode))
            {
                if (!TryNumber(padNode, out double pv) || pv <= 0)
                    throw new RenderConfigException("pad must be a positive number");
                options.Pad = pv;
            }

            if (dataPath != null) dataPath = dataPath.Trim();

            string blendMode = null;
            JsonNode blendNode = GetNode(request, "blend_mode");
            if (!IsNil(blendNode))
            {
                if (blendNode.GetValueKind() != JsonValueKind.String)
                    throw new RenderConfigException("blend_mode must be one of " + string.Join(", ", BLEND_MODES) + " or None");
                blendMode = TextOf(blendNode).Trim().ToLowerInvariant();
                if (!BLEND_MODES.Contains(blendMode))
                    throw new RenderConfigException("blend_mode must be one of " + string.Join(", ", BLEND_MODES) + " or None");
            }

            bool autoBasemap;
            if (request.TryGetPropertyValue("auto_basemap", out var abNode))
                autoBasemap = Switch(abNode, "auto_basemap");
            else autoBasemap = false;

            bool openView;
            if (request.TryGetPropertyValue("open_view", out var ovNode)) openView = Switch(ovNode, "open_view");
            else openView = true;

            bool saveProject;
            if (request.TryGetPropertyValue("save_project", out var spNode)) saveProject = Switch(spNode, "save_project");
            else saveProject = true;

            string mapName;
            if (request.TryGetPropertyValue("map_name", out _)) mapName = RequiredText(request, "map_name");
            else mapName = DEFAULT_MAP_NAME;

            string layoutName;
            if (request.TryGetPropertyValue("layout_name", out _)) layoutName = RequiredText(request, "layout_name");
            else layoutName = DEFAULT_LAYOUT_NAME;

            double[] values = ParseValues(GetNode(request, "values"));
            double[] breaks = ParseBreaks(GetNode(request, "breaks"));
            string[] classLabels = ParseLabels(GetNode(request, "class_labels"));
            int[][] colors = ParseColors(GetNode(request, "colors"));

            return new Spec
            {
                Title = RequiredText(request, "title"),
                English = english,
                Font = font != null ? font.Trim() : (english ? FONT_EN : FONT_ZH),
                ExportDpiIsInt = dpiIsInt,
                ExportDpi = dpi,
                OutputPath = outputPath,
                MapName = mapName,
                LayoutName = layoutName,
                LayerName = layerName,
                OpenView = openView,
                SaveProject = saveProject,
                Topic = topic,
                LandcoverSystem = landcover,
                DataPath = dataPath,
                CloudRequest = cloud,
                Values = values,
                Polygons = IsNil(polygonsNode) ? null : polygonsNode,
                SampleKind = sampleKind,
                BboxWgs84 = bbox,
                Classes = classes,
                ClassifyMethod = method,
                Breaks = breaks,
                ClassLabels = classLabels,
                Colors = colors,
                NoteLegendTitle = noteLegend,
                NoteSourceNote = noteSource,
                NoteCrsNote = noteCrs,
                FrameRect = frameRect,
                PageMm = pageMm,
                TemplateName = template != null ? TextOf(template["name"]) : null,
                TemplatePagx = templatePagx,
                TemplateStyle = templateStyle,
                AutoBasemap = autoBasemap,
                BlendMode = blendMode,
                Options = options,
            };
        }

        private static void ParseSizeOption(JsonObject request, string key, double pageScale,
            double defaultW, double defaultH, Action<double[]> assign)
        {
            JsonNode node = GetNode(request, key);
            if (!IsNil(node))
            {
                assign(ParsePair(node, key));
            }
            else if (pageScale < 0.999)
            {
                assign(new[] { Round2(defaultW * pageScale), Round2(defaultH * pageScale) });
            }
        }

        private static string ParseNote(JsonObject request, string key)
        {
            JsonNode node = GetNode(request, key);
            if (IsNil(node)) return null;
            if (node.GetValueKind() != JsonValueKind.String)
                throw new RenderConfigException(key + " must be a string or None");
            return TextOf(node);
        }

        private static CloudRequestSpec ParseCloudRequest(JsonNode node)
        {
            if (node.GetValueKind() != JsonValueKind.Object)
                throw new RenderConfigException("cloud_request must be a dict");
            JsonObject cloud = node.AsObject();
            var unknown = new List<string>();
            foreach (var pair in cloud)
                if (!CLOUD_REQUEST_KEYS.Contains(pair.Key)) unknown.Add(pair.Key);
            if (unknown.Count > 0)
            {
                unknown.Sort(StringComparer.Ordinal);
                throw new RenderConfigException("unknown cloud_request key(s): " + string.Join(", ", unknown) +
                                                "; allowed: " + string.Join(", ", ALLOWED_CLOUD_KEYS_SORTED));
            }
            var result = new CloudRequestSpec
            {
                DatasetKind = RequiredText(cloud, "dataset_kind"),
            };
            JsonNode bboxNode = GetNode(cloud, "bbox_wgs84");
            if (IsNil(bboxNode)) throw new RenderConfigException("cloud_request needs bbox_wgs84");
            result.BboxWgs84 = ParseBbox(bboxNode);
            foreach (var key in new[] { "year", "resolution_m" })
            {
                JsonNode value = GetNode(cloud, key);
                if (!IsNil(value) && !TryNumber(value, out _))
                    throw new RenderConfigException("cloud_request." + key + " must be a number or None");
                if (!IsNil(value))
                {
                    TryNumber(value, out double n);
                    if (key == "year") result.Year = n; else result.ResolutionM = n;
                }
            }
            JsonNode targetNode = GetNode(cloud, "target_crs");
            if (!IsNil(targetNode))
            {
                if (IsNonEmptyText(targetNode))
                {
                    result.HasTarget = true;
                    result.TargetText = TextOf(targetNode);
                }
                else if (TryStrictInt(targetNode, out long targetInt))
                {
                    result.HasTarget = true;
                    result.TargetIsInt = true;
                    result.TargetInt = targetInt;
                }
                else
                {
                    throw new RenderConfigException("cloud_request.target_crs must be a WKID, a CRS string or None");
                }
            }
            JsonNode refreshNode = GetNode(cloud, "force_refresh");
            if (!IsNil(refreshNode))
            {
                if (refreshNode.GetValueKind() != JsonValueKind.True && refreshNode.GetValueKind() != JsonValueKind.False)
                    throw new RenderConfigException("cloud_request.force_refresh must be a boolean");
                result.ForceRefresh = refreshNode.GetValueKind() == JsonValueKind.True;
            }
            return result;
        }

        private static double[] ParseBbox(JsonNode node)
        {
            if (node == null || node.GetValueKind() != JsonValueKind.Array)
                throw new RenderConfigException("bbox_wgs84 must be four numbers (min_lon, min_lat, max_lon, max_lat)");
            JsonArray arr = node.AsArray();
            if (arr.Count != 4)
                throw new RenderConfigException("bbox_wgs84 must be four numbers (min_lon, min_lat, max_lon, max_lat)");
            var values = new double[4];
            for (int i = 0; i < 4; i++)
            {
                if (!TryNumber(arr[i], out values[i]))
                    throw new RenderConfigException("bbox_wgs84 must be four numbers (min_lon, min_lat, max_lon, max_lat)");
            }
            double minLon = values[0], minLat = values[1], maxLon = values[2], maxLat = values[3];
            if (!(-180.0 <= minLon && minLon < maxLon && maxLon <= 180.0 &&
                  -90.0 <= minLat && minLat < maxLat && maxLat <= 90.0))
                throw new RenderConfigException("bbox_wgs84 must be ordered and inside lon -180..180, lat -90..90, got " +
                                                FormatNumberList(values));
            return values;
        }

        private static double[] ParseRect(JsonNode node, string name)
        {
            if (node.GetValueKind() != JsonValueKind.Array || node.AsArray().Count != 4)
                throw new RenderConfigException(name + " must be four numbers (x, y, width, height)");
            var arr = node.AsArray();
            var values = new double[4];
            for (int i = 0; i < 4; i++)
            {
                if (!TryNumber(arr[i], out values[i]))
                    throw new RenderConfigException(name + " must be four numbers (x, y, width, height)");
            }
            if (values[2] <= 0 || values[3] <= 0)
                throw new RenderConfigException(name + " width and height must be positive");
            return values;
        }

        private static double[] ParsePair(JsonNode node, string name)
        {
            if (node == null || node.GetValueKind() != JsonValueKind.Array || node.AsArray().Count != 2)
                throw new RenderConfigException(name + " must be two positive numbers");
            var arr = node.AsArray();
            if (!TryNumber(arr[0], out double w) || !TryNumber(arr[1], out double h) || w <= 0 || h <= 0)
                throw new RenderConfigException(name + " must be two positive numbers");
            return new[] { w, h };
        }

        private static double[] ParseBreaks(JsonNode node)
        {
            if (IsNil(node)) return null;
            if (node.GetValueKind() != JsonValueKind.Array || node.AsArray().Count < 2)
                throw new RenderConfigException("breaks must be a sequence of at least two finite numbers");
            var arr = node.AsArray();
            var breaks = new double[arr.Count];
            for (int i = 0; i < arr.Count; i++)
            {
                if (!TryNumber(arr[i], out breaks[i]))
                    throw new RenderConfigException("breaks must be a sequence of at least two finite numbers");
            }
            for (int i = 0; i + 1 < breaks.Length; i++)
            {
                if (breaks[i + 1] <= breaks[i])
                    throw new RenderConfigException("breaks must be strictly increasing, got " + FormatNumberList(breaks));
            }
            return breaks;
        }

        private static string[] ParseLabels(JsonNode node)
        {
            if (IsNil(node)) return null;
            if (node.GetValueKind() != JsonValueKind.Array)
                throw new RenderConfigException("class_labels must be a list of non-empty strings");
            var arr = node.AsArray();
            var labels = new string[arr.Count];
            for (int i = 0; i < arr.Count; i++)
            {
                if (!IsNonEmptyText(arr[i]))
                    throw new RenderConfigException("class_labels must be a list of non-empty strings");
                labels[i] = TextOf(arr[i]);
            }
            return labels;
        }

        private static int[][] ParseColors(JsonNode node)
        {
            if (IsNil(node)) return null;
            if (node.GetValueKind() != JsonValueKind.Array)
                throw new RenderConfigException("colors must be a list of [r, g, b] triples with integer channels 0..255");
            var arr = node.AsArray();
            var colors = new int[arr.Count][];
            for (int i = 0; i < arr.Count; i++)
            {
                JsonNode colorNode = arr[i];
                if (colorNode == null || colorNode.GetValueKind() != JsonValueKind.Array || colorNode.AsArray().Count != 3)
                    throw new RenderConfigException("colors must be a list of [r, g, b] triples with integer channels 0..255");
                var ca = colorNode.AsArray();
                var rgb = new int[3];
                for (int j = 0; j < 3; j++)
                {
                    if (!TryStrictInt(ca[j], out long ch) || ch < 0 || ch > 255)
                        throw new RenderConfigException("colors must be a list of [r, g, b] triples with integer channels 0..255");
                    rgb[j] = (int)ch;
                }
                colors[i] = rgb;
            }
            return colors;
        }

        private static double[] ParseValues(JsonNode node)
        {
            if (IsNil(node)) return null;
            if (node.GetValueKind() == JsonValueKind.Object || node.GetValueKind() == JsonValueKind.String)
                throw new RenderConfigException("values must be a flat sequence of numbers");
            var collected = new List<double>();
            CollectValues(node, collected);
            if (collected.Count == 0)
                throw new RenderConfigException("values must hold at least one number");
            return collected.ToArray();
        }

        private static void CollectValues(JsonNode node, List<double> collected)
        {
            if (node == null || node.GetValueKind() == JsonValueKind.Null)
            {
                collected.Add(double.NaN);
                return;
            }
            JsonValueKind kind = node.GetValueKind();
            if (kind == JsonValueKind.Array)
            {
                foreach (var child in node.AsArray()) CollectValues(child, collected);
                return;
            }
            if (kind == JsonValueKind.Number)
            {
                TryNumber(node, out double d);
                collected.Add(d);
                return;
            }
            if (kind == JsonValueKind.True) { collected.Add(1.0); return; }
            if (kind == JsonValueKind.False) { collected.Add(0.0); return; }
            if (kind == JsonValueKind.String)
            {
                string text = TextOf(node);
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                {
                    collected.Add(parsed);
                    return;
                }
            }
            throw new RenderConfigException("values must be a flat sequence of numbers");
        }

        // ================================================================ data stage ========

        private static DataResult ResolveData(Spec spec)
        {
            string source;
            string path;
            JsonNode meta = null;
            if (spec.DataPath != null)
            {
                source = "local";
                path = spec.DataPath;
            }
            else
            {
                CloudRequestSpec cloud = spec.CloudRequest;
                if (spec.LandcoverSystem != null && !cloud.DatasetKind.ToLowerInvariant().StartsWith("landcover", StringComparison.Ordinal))
                    throw new RenderConfigException("landcover_system needs a land-cover dataset, but cloud_request asks for '" +
                                                    cloud.DatasetKind + "'");
                // Pure C# has no STAC/COG/GDAL cloud engine; fail clearly rather than silently
                // returning a plan without raster data.
                throw new RenderException("cloud_request is not supported in the C# plan renderer: no cloud data engine " +
                                          "(STAC/COG + GDAL) is available; supply a local data_path instead");
            }
            if (spec.LayerName == null)
            {
                string stem = FileStem(path);
                spec.LayerName = string.IsNullOrEmpty(stem) ? "GeoCartoLayer" : stem;
            }
            return new DataResult { Source = source, DataPath = path, CloudMeta = meta };
        }

        // =============================================================== classification ======

        private static JsonObject Classify(Spec spec)
        {
            try
            {
                if (spec.LandcoverSystem != null) return ClassifyLandcover(spec);
                return ClassifyGraduated(spec);
            }
            catch (RenderConfigException) { throw; }
            catch (ClassificationValueException ex) { throw new RenderConfigException("classification failed: " + ex.Message); }
            catch (Exception ex) { throw new RenderConfigException("classification failed: " + ex.Message); }
        }

        private static readonly Lazy<JsonObject> JournalPresetsDoc =
            new Lazy<JsonObject>(() => GeoCartoAssets.LoadObject("journal-presets.json"));

        private static JsonObject ClassifyLandcover(Spec spec)
        {
            string system = spec.LandcoverSystem;
            if (spec.Breaks != null)
                throw new RenderConfigException("breaks does not apply to landcover_system (the classes are fixed)");

            JsonObject systems = JournalPresetsDoc.Value["landcover_systems"] as JsonObject;
            string systemKey = NormalizeSystemName(system);
            if (systems == null || !systems.ContainsKey(systemKey))
                throw new RenderConfigException("unknown landcover_system '" + system + "'");

            JsonNode tableNode = CartographyPresets.GetLandcoverTable(system, spec.English, "all");
            JsonArray tableRows = tableNode == null ? null : tableNode as JsonArray;
            if (tableRows == null)
                throw new RenderException("get_landcover_table returned no table");
            int count = tableRows.Count;
            var codes = new int[count];
            var defaultLabels = new string[count];
            var defaultColors = new int[count][];
            for (int i = 0; i < count; i++)
            {
                JsonArray row = tableRows[i] as JsonArray;
                if (row == null || row.Count < 3)
                    throw new RenderException("get_landcover_table returned a malformed row");
                TryNumber(row[0], out double codeNumber);
                codes[i] = (int)Math.Truncate(codeNumber);
                defaultLabels[i] = TextOf(row[1]);
                JsonArray rgb = row[2] as JsonArray;
                if (rgb == null || rgb.Count < 3)
                    throw new RenderException("get_landcover_table returned a malformed colour");
                defaultColors[i] = new int[3];
                for (int c = 0; c < 3; c++)
                {
                    TryNumber(rgb[c], out double channel);
                    defaultColors[i][c] = (int)Math.Truncate(channel);
                }
            }

            string[] labels = OverrideEntries(spec.ClassLabels, defaultLabels, "class_labels");
            int[][] colors = OverrideColorEntries(spec.Colors, defaultColors, "colors");

            string canonical = CanonicalLandcover(system, systems);
            string sourceNote = LandcoverNote(system, canonical, spec.English, systems);
            string legendTitle = spec.English ? "Land cover class" : "土地利用类型";

            var uniqueValues = new JsonArray();
            var cimClasses = new JsonArray();
            for (int i = 0; i < count; i++)
            {
                uniqueValues.Add(new JsonArray
                {
                    JsonValue.Create(codes[i]), labels[i], IntArray(colors[i]),
                });
                cimClasses.Add(new JsonObject
                {
                    ["values"] = new JsonArray { JsonValue.Create(codes[i]) },
                    ["label"] = labels[i],
                    ["rgb"] = IntArray(colors[i]),
                });
            }

            return new JsonObject
            {
                ["kind"] = "unique_values",
                ["type"] = "categorical",
                ["category"] = "categorical",
                ["system"] = canonical,
                ["topic"] = null,
                ["classes"] = count,
                ["breaks"] = null,
                ["class_labels"] = StringArray(labels),
                ["colors"] = ColorArray(colors),
                ["unique_values"] = uniqueValues,
                ["legend_title"] = legendTitle,
                ["unit"] = "",
                ["palette"] = null,
                ["source_note"] = sourceNote,
                ["method_requested"] = null,
                ["method_used"] = "landcover_table",
                ["breaks_source"] = "preset_table",
                ["skewness"] = null,
                ["capped"] = false,
                ["cim"] = new JsonObject
                {
                    ["type"] = "CIMRasterUniqueValueColorizer",
                    ["field"] = "Value",
                    ["classes"] = cimClasses,
                },
            };
        }

        private static readonly Dictionary<string, string> SYSTEM_ALIASES = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["esa"] = "esa_worldcover", ["esa_world_cover"] = "esa_worldcover",
            ["worldcover"] = "esa_worldcover", ["world_cover"] = "esa_worldcover",
            ["esa_worldcover_academic"] = "esa_worldcover_academic",
            ["esa_academic"] = "esa_worldcover_academic", ["worldcover_academic"] = "esa_worldcover_academic",
            ["academic"] = "esa_worldcover_academic", ["esri"] = "esri_lulc", ["esri_lulc"] = "esri_lulc",
            ["esri_10m_lulc"] = "esri_lulc", ["lulc"] = "esri_lulc", ["clcd"] = "clcd",
            ["cnlucc"] = "cnlucc", ["cn_lucc"] = "cnlucc", ["cas_cnlucc"] = "cnlucc",
        };

        private static string NormalizeSystemName(string name)
        {
            string lowered = name.Trim().ToLowerInvariant();
            lowered = System.Text.RegularExpressions.Regex.Replace(lowered, @"[\s\-]+", "_");
            return SYSTEM_ALIASES.TryGetValue(lowered, out string mapped) ? mapped : lowered;
        }

        private static string CanonicalLandcover(string system, JsonObject systems)
        {
            string lower = system.ToLowerInvariant();
            string canonical = LANDCOVER_ALIASES.TryGetValue(lower, out string alias) ? alias : lower;
            if (!LANDCOVER_ALIASES.ContainsKey(lower))
                canonical = canonical.Replace('-', '_').Replace(' ', '_');
            if (systems == null || !systems.ContainsKey(canonical)) canonical = system;
            return canonical;
        }

        private static string LandcoverNote(string system, string canonical, bool english, JsonObject systems)
        {
            string display = system;
            if (systems != null && systems.TryGetPropertyValue(canonical, out JsonNode entryNode) && entryNode is JsonObject entry)
            {
                string localized = TextOf(entry[english ? "name_en" : "name_zh"]);
                if (localized != null) display = localized;
            }
            return english ? "Data source: " + display : "数据来源：" + display;
        }

        private static string[] OverrideEntries(string[] given, string[] defaults, string name)
        {
            if (given == null) return (string[])defaults.Clone();
            if (given.Length != defaults.Length)
                throw new RenderConfigException(name + " must have " + defaults.Length + " entries (one per class), got " + given.Length);
            return (string[])given.Clone();
        }

        private static int[][] OverrideColorEntries(int[][] given, int[][] defaults, string name)
        {
            if (given == null)
            {
                var copy = new int[defaults.Length][];
                for (int i = 0; i < defaults.Length; i++) copy[i] = (int[])defaults[i].Clone();
                return copy;
            }
            if (given.Length != defaults.Length)
                throw new RenderConfigException(name + " must have " + defaults.Length + " entries (one per class), got " + given.Length);
            var result = new int[given.Length][];
            for (int i = 0; i < given.Length; i++) result[i] = (int[])given[i].Clone();
            return result;
        }

        private static JsonObject ClassifyGraduated(Spec spec)
        {
            JsonNode preset = null;
            if (spec.Topic != null)
            {
                try
                {
                    preset = CartographyPresets.GetThematicPreset(spec.Topic, spec.English);
                }
                catch (Exception)
                {
                    throw new RenderConfigException("unknown topic '" + spec.Topic + "'");
                }
            }

            int classes = spec.Classes ?? (preset != null && TryNumber(preset["default_classes"], out double dc)
                ? (int)Math.Truncate(dc) : DEFAULT_CLASSES);

            double[] breaks;
            string[] labels;
            string methodUsed;
            double? skewness;
            bool capped;
            string source;

            if (spec.Breaks != null)
            {
                breaks = (double[])spec.Breaks.Clone();
                labels = LabelsForBreaks(breaks);
                methodUsed = "manual";
                skewness = null;
                capped = false;
                source = "manual_breaks";
            }
            else
            {
                double[] values = spec.Values;
                if (values == null)
                {
                    if (spec.DataPath == null || !File.Exists(spec.DataPath))
                        throw new RenderConfigException("values or breaks are required: '" + spec.DataPath +
                                                        "' is not a local file to sample");
                    try
                    {
                        values = TerrainProfile.SampleRasterData(spec.DataPath, 65536);
                    }
                    catch (Exception sampleError)
                    {
                        throw new RenderConfigException("values or breaks are required: '" + spec.DataPath +
                                                        "' could not be sampled (" + sampleError.Message + ")");
                    }
                }
                AutoBreakResult result;
                try
                {
                    result = AutoBreaks(values, classes, spec.ClassifyMethod);
                }
                catch (ClassificationValueException ex)
                {
                    throw new RenderConfigException("the sample values could not be classified: " + ex.Message);
                }
                breaks = (double[])result.Breaks.Clone();
                labels = (string[])result.Labels.Clone();
                methodUsed = result.MethodUsed;
                skewness = result.Skewness;
                capped = result.Capped;
                source = "auto_breaks";
            }
            if (breaks.Length < 2)
                throw new RenderConfigException("a classification needs at least two classes with strictly increasing breaks (got " +
                                                FormatNumberList(breaks) + "); give values with more variation or explicit breaks");
            for (int i = 0; i + 1 < breaks.Length; i++)
            {
                if (breaks[i + 1] <= breaks[i])
                    throw new RenderConfigException("a classification needs at least two classes with strictly increasing breaks (got " +
                                                    FormatNumberList(breaks) + "); give values with more variation or explicit breaks");
            }
            int count = breaks.Length - 1;
            labels = OverrideEntries(spec.ClassLabels, labels, "class_labels");

            string palette = preset != null && !string.IsNullOrEmpty(TextOf(preset["palette_name"]))
                ? TextOf(preset["palette_name"]) : DEFAULT_PALETTE;
            int[][] colors;
            if (spec.Colors == null)
            {
                JsonNode sampled = CartographyPresets.SamplePalette(palette, count, false);
                colors = ParsePaletteColors(sampled, count);
            }
            else
            {
                if (spec.Colors.Length != count)
                    throw new RenderConfigException("colors must have " + count + " entries (one per class), got " + spec.Colors.Length);
                colors = new int[spec.Colors.Length][];
                for (int i = 0; i < spec.Colors.Length; i++) colors[i] = (int[])spec.Colors[i].Clone();
            }

            string category = "sequential";
            string topicId = null;
            string legendTitle = spec.English ? "Value" : "数值";
            string unit = "";
            string sourceNote = null;
            if (preset != null)
            {
                string pcat = TextOf(preset["category"]);
                if (!string.IsNullOrEmpty(pcat)) category = pcat;
                topicId = TextOf(preset["id"]);
                string pLegend = TextOf(preset["legend_title"]);
                if (!string.IsNullOrEmpty(pLegend)) legendTitle = pLegend;
                string pUnit = TextOf(preset["unit"]);
                unit = pUnit ?? "";
                string pSource = TextOf(preset["source_note"]);
                sourceNote = string.IsNullOrEmpty(pSource) ? null : pSource;
            }

            var cimClasses = new JsonArray();
            for (int i = 0; i < count; i++)
            {
                cimClasses.Add(new JsonObject
                {
                    ["upper_bound"] = breaks[i + 1],
                    ["label"] = labels[i],
                    ["rgb"] = IntArray(colors[i]),
                });
            }

            return new JsonObject
            {
                ["kind"] = "graduated",
                ["type"] = "graduated",
                ["category"] = category,
                ["system"] = null,
                ["topic"] = topicId,
                ["classes"] = count,
                ["breaks"] = NumArray(breaks),
                ["class_labels"] = StringArray(labels),
                ["colors"] = ColorArray(colors),
                ["unique_values"] = null,
                ["legend_title"] = legendTitle,
                ["unit"] = unit,
                ["palette"] = palette,
                ["source_note"] = sourceNote,
                ["method_requested"] = spec.ClassifyMethod,
                ["method_used"] = methodUsed,
                ["breaks_source"] = source,
                ["skewness"] = skewness.HasValue ? JsonValue.Create(skewness.Value) : null,
                ["capped"] = capped,
                ["cim"] = new JsonObject
                {
                    ["type"] = "CIMRasterClassifyColorizer",
                    ["field"] = "Value",
                    ["minimum_break"] = breaks[0],
                    ["classes"] = cimClasses,
                },
            };
        }

        private static int[][] ParsePaletteColors(JsonNode sampled, int count)
        {
            if (sampled == null || sampled.GetValueKind() != JsonValueKind.Array)
                throw new RenderException("sample_palette returned no colours");
            JsonArray arr = sampled.AsArray();
            if (arr.Count != count)
                throw new RenderException("sample_palette returned " + arr.Count + " colours for " + count + " classes");
            var colors = new int[arr.Count][];
            for (int i = 0; i < arr.Count; i++)
            {
                JsonArray rgb = arr[i] as JsonArray;
                if (rgb == null || rgb.Count < 3)
                    throw new RenderException("sample_palette returned a malformed colour");
                colors[i] = new int[3];
                for (int c = 0; c < 3; c++)
                {
                    TryNumber(rgb[c], out double value);
                    colors[i][c] = (int)Math.Truncate(value);
                }
            }
            return colors;
        }

        private static string[] LabelsForBreaks(double[] breaks)
        {
            var labels = new string[breaks.Length - 1];
            for (int i = 0; i + 1 < breaks.Length; i++)
                labels[i] = NumberText(breaks[i]) + DASH + NumberText(breaks[i + 1]);
            return labels;
        }

        // --------------------------------------------------- adaptive classification ------
        // Faithful C# port of classify_engine.auto_breaks (pure arithmetic, no NumPy).

        private sealed class AutoBreakResult
        {
            public double[] Breaks;
            public string[] Labels;
            public string MethodUsed;
            public double Skewness;
            public bool Capped;
        }

        private static readonly double[] NICE = { 1.0, 2.0, 2.5, 5.0, 10.0 };
        private const double TINY = 1e-15;

        private static AutoBreakResult AutoBreaks(double[] inputValues, int classes, string method)
        {
            method = method == null ? "auto" : method.Trim().ToLowerInvariant();
            if (!CLASSIFY_METHODS.Contains(method))
                throw new ClassificationValueException("method must be one of " + string.Join(", ", CLASSIFY_METHODS));
            if (classes < 1)
                throw new ClassificationValueException("classes must be a positive integer");

            var data = new List<double>();
            foreach (double value in inputValues)
            {
                if (double.IsFinite(value)) data.Add(value);
            }
            if (data.Count == 0)
                throw new ClassificationValueException("auto_breaks needs at least one finite numeric value");
            data.Sort();
            double lower = data[0], upper = data[data.Count - 1];
            if (lower == upper) return ConstantResult(lower);

            List<double> sample = Sample(data);
            double skewness = Skewness(sample);
            if (classes == 1) return SingleResult(lower, upper, method, skewness);

            if (method == "auto")
            {
                if (CrossesZero(lower, upper)) return ZeroCenteredResult(sample, lower, upper, classes, skewness);
                if (IsExtremeRight(sample, lower, upper, skewness)) return LogResult(sample, lower, upper, classes, skewness);
                return JenksResult(sample, lower, upper, classes, skewness);
            }
            if (method == "log") return LogResult(sample, lower, upper, classes, skewness);
            if (method == "nice") return NiceResult(lower, upper, classes, skewness);
            return JenksResult(sample, lower, upper, classes, skewness);
        }

        private static List<double> Sample(List<double> sorted, int limit = 1200)
        {
            if (sorted.Count <= limit) return new List<double>(sorted);
            double step = (sorted.Count - 1) / (double)(limit - 1);
            var result = new List<double>(limit);
            for (int i = 0; i < limit; i++)
                result.Add(sorted[(int)Math.Round(i * step, MidpointRounding.ToEven)]);
            return result;
        }

        private static double Quantile(List<double> sorted, double q)
        {
            if (sorted.Count == 0) throw new ClassificationValueException("quantile of empty data");
            if (q <= 0) return sorted[0];
            if (q >= 1) return sorted[sorted.Count - 1];
            double position = (sorted.Count - 1) * q;
            int low = (int)Math.Floor(position);
            int high = (int)Math.Ceiling(position);
            double fraction = position - low;
            return sorted[low] * (1.0 - fraction) + sorted[high] * fraction;
        }

        private static double Skewness(List<double> values)
        {
            int count = values.Count;
            if (count < 2) return 0.0;
            double mean = 0.0;
            foreach (double v in values) mean += v;
            mean /= count;
            double second = 0.0;
            foreach (double v in values)
            {
                double d = v - mean;
                second += d * d;
            }
            second /= count;
            if (second <= 0.0) return 0.0;
            double deviation = Math.Sqrt(second);
            double third = 0.0;
            foreach (double v in values)
            {
                double z = (v - mean) / deviation;
                third += z * z * z;
            }
            return third / count;
        }

        private static double Clean(double value)
        {
            if (Math.Abs(value) < TINY) return 0.0;
            if (Math.Abs(value - Math.Round(value, MidpointRounding.ToEven)) < Math.Max(TINY, 1e-12 * Math.Abs(value)))
                return Math.Round(value, MidpointRounding.ToEven);
            return Math.Round(value, 12, MidpointRounding.ToEven);
        }

        private static double NiceStep(double value)
        {
            if (!double.IsFinite(value) || value <= 0) return 1.0;
            int exponent = (int)Math.Floor(Math.Log10(value));
            double baseValue = Math.Pow(10.0, exponent);
            double tolerance = 1e-9 * Math.Max(baseValue, Math.Abs(value));
            foreach (double multiple in NICE)
            {
                if (multiple * baseValue >= value - tolerance) return Clean(multiple * baseValue);
            }
            return Clean(10.0 * baseValue);
        }

        private static double NiceCeil(double value)
        {
            if (!double.IsFinite(value) || value <= 0) return 0.0;
            int exponent = (int)Math.Floor(Math.Log10(value));
            double baseValue = Math.Pow(10.0, exponent);
            double tolerance = 1e-9 * Math.Max(baseValue, Math.Abs(value));
            foreach (double multiple in NICE)
            {
                if (multiple * baseValue >= value - tolerance) return Clean(multiple * baseValue);
            }
            return Clean(10.0 * baseValue);
        }

        private static double NiceFloor(double value)
        {
            if (!double.IsFinite(value) || value <= 0) return 0.0;
            int exponent = (int)Math.Floor(Math.Log10(value));
            double baseValue = Math.Pow(10.0, exponent);
            double tolerance = 1e-9 * Math.Max(baseValue, Math.Abs(value));
            for (int i = NICE.Length - 1; i >= 0; i--)
            {
                if (NICE[i] * baseValue <= value + tolerance) return Clean(NICE[i] * baseValue);
            }
            return Clean(baseValue);
        }

        private static int SpanDecimals(double span)
        {
            if (!double.IsFinite(span) || span <= 0) return 0;
            if (span >= 50) return 0;
            return Math.Min(8, Math.Max(0, (int)Math.Ceiling(-Math.Log10(span)) + 1));
        }

        private static int DecimalPlaces(IEnumerable<double> values)
        {
            int decimals = 0;
            foreach (double value in values)
            {
                if (!double.IsFinite(value) || Math.Abs(value) < TINY) continue;
                bool placed = false;
                for (int place = 0; place <= 6; place++)
                {
                    if (Math.Abs(value - Math.Round(value, place, MidpointRounding.ToEven)) <= Math.Max(TINY, 1e-9 * Math.Abs(value)))
                    {
                        decimals = Math.Max(decimals, place);
                        placed = true;
                        break;
                    }
                }
                if (!placed) decimals = Math.Max(decimals, 4);
            }
            return decimals;
        }

        private static readonly NumberFormatInfo NfiComma = new NumberFormatInfo
        {
            NumberGroupSeparator = ",",
            NumberDecimalSeparator = ".",
            NumberGroupSizes = new[] { 3 },
            NegativeSign = "-",
        };

        private static string FormatNumber(double value, int decimals)
        {
            if (Math.Abs(value) < TINY) value = 0.0;
            string sign = value < 0 ? "-" : "";
            double abs = Math.Abs(value);
            string text = Math.Round(abs, decimals, MidpointRounding.ToEven).ToString("N" + decimals, NfiComma);
            if (text.Contains(".")) text = text.TrimEnd('0').TrimEnd('.');
            return sign + text.Replace(",", " ");
        }

        private static string[] Labels(double[] breaks, bool capped = false, int? decimals = null, bool openLow = false)
        {
            int classes = breaks.Length - 1;
            bool useOpenLow = openLow && classes >= 2 && breaks[0] >= 0 && breaks[1] > 0 && breaks[0] < breaks[1] * 0.25;
            if (!decimals.HasValue)
            {
                int start = useOpenLow ? 1 : 0;
                int end = (capped && classes >= 2) ? breaks.Length - 1 : breaks.Length;
                IEnumerable<double> shown = end > start ? breaks.Skip(start).Take(end - start) : breaks;
                decimals = DecimalPlaces(shown);
            }
            int d = decimals.Value;
            var labels = new string[classes];
            for (int index = 0; index < classes; index++)
            {
                double lower = breaks[index], upper = breaks[index + 1];
                if (capped && index == classes - 1)
                {
                    labels[index] = "> " + FormatNumber(breaks[breaks.Length - 2], d);
                }
                else if (index == 0 && (lower <= 0 && 0 < upper || useOpenLow))
                {
                    labels[index] = "< " + FormatNumber(upper, d);
                }
                else
                {
                    string separator = (lower < 0 || upper < 0) ? " " + DASH + " " : DASH;
                    labels[index] = FormatNumber(lower, d) + separator + FormatNumber(upper, d);
                }
            }
            return labels;
        }

        private static AutoBreakResult Result(double[] breaks, string method, double skewness, bool capped = false,
            int? decimals = null, bool openLow = false)
        {
            var cleaned = new double[breaks.Length];
            for (int i = 0; i < breaks.Length; i++) cleaned[i] = Clean(breaks[i]);
            return new AutoBreakResult
            {
                Breaks = cleaned,
                Labels = Labels(breaks, capped, decimals, openLow),
                MethodUsed = method,
                Skewness = Math.Round(skewness, 6, MidpointRounding.ToEven),
                Capped = capped,
            };
        }

        private static AutoBreakResult ConstantResult(double value)
        {
            double cleaned = Clean(value);
            return new AutoBreakResult
            {
                Breaks = new[] { cleaned, cleaned },
                Labels = new[] { "= " + FormatNumber(value, DecimalPlaces(new[] { value })) },
                MethodUsed = "constant",
                Skewness = 0.0,
                Capped = false,
            };
        }

        private static AutoBreakResult SingleResult(double lower, double upper, string method, double skewness)
            => Result(new[] { lower, upper }, method, skewness, false);

        private static double[] JenksUpper(List<double> values, int classes)
        {
            List<double> sample = Sample(values);
            if (sample.Count > 1200)
            {
                double step = (sample.Count - 1) / 1199.0;
                var reduced = new List<double>(1200);
                for (int i = 0; i < 1200; i++) reduced.Add(sample[(int)Math.Round(i * step, MidpointRounding.ToEven)]);
                sample = reduced;
            }
            int n = sample.Count;
            int unique = sample.Distinct().Count();
            int k = Math.Max(1, Math.Min(classes, unique));
            if (k <= 1) return new[] { sample[sample.Count - 1] };

            int[][] lower = new int[n + 1][];
            double[][] cost = new double[n + 1][];
            for (int i = 0; i <= n; i++)
            {
                lower[i] = new int[k + 1];
                cost[i] = new double[k + 1];
            }
            for (int j = 1; j <= k; j++)
            {
                lower[1][j] = 1;
                for (int i = 2; i <= n; i++) cost[i][j] = double.PositiveInfinity;
            }
            for (int length = 2; length <= n; length++)
            {
                double firstSum = 0.0, secondSum = 0.0, count = 0.0, variance = 0.0;
                for (int offset = 1; offset <= length; offset++)
                {
                    int index = length - offset + 1;
                    double value = sample[index - 1];
                    firstSum += value;
                    secondSum += value * value;
                    count += 1.0;
                    variance = secondSum - firstSum * firstSum / count;
                    int previous = index - 1;
                    if (previous != 0)
                    {
                        for (int j = 2; j <= k; j++)
                        {
                            double candidate = variance + cost[previous][j - 1];
                            if (cost[length][j] >= candidate)
                            {
                                lower[length][j] = index;
                                cost[length][j] = candidate;
                            }
                        }
                    }
                }
                lower[length][1] = 1;
                cost[length][1] = variance;
            }

            double[] bounds = new double[k];
            bounds[k - 1] = sample[sample.Count - 1];
            int current = n;
            for (int j = k; j >= 2; j--)
            {
                int cut = lower[current][j] - 2;
                bounds[j - 2] = sample[cut];
                current = lower[current][j] - 1;
            }
            return bounds;
        }

        private static AutoBreakResult JenksResult(List<double> values, double lower, double upper, int classes, double skewness)
        {
            if (classes <= 1) return SingleResult(lower, upper, "jenks", skewness);
            double span = upper - lower;
            int decimals = SpanDecimals(span);
            double step = Math.Pow(10.0, -decimals);
            double start = Clean(Math.Floor(lower / step) * step);
            double[] raw = JenksUpper(values, classes);
            for (int i = 0; i < raw.Length; i++)
                raw[i] = Clean(Math.Round(raw[i], decimals, MidpointRounding.ToEven));
            var bounds = new List<double>();
            for (int index = 0; index < raw.Length; index++)
            {
                double value = raw[index];
                double floor = bounds.Count == 0 ? start : bounds[bounds.Count - 1];
                if (value <= floor)
                {
                    if (index == 0 && raw.Length > 1)
                        value = Clean(Math.Round(start + (raw[1] - start) / 2.0, decimals, MidpointRounding.ToEven));
                    if (value <= floor) value = Clean(floor + step);
                }
                bounds.Add(value);
            }
            if (bounds[bounds.Count - 1] < upper)
            {
                double target = Clean(Math.Ceiling(upper / step - 1e-9) * step);
                if (bounds.Count > 1 && target <= bounds[bounds.Count - 2]) target = Clean(bounds[bounds.Count - 2] + step);
                bounds[bounds.Count - 1] = target;
            }
            var all = new List<double> { start };
            all.AddRange(bounds);
            return Result(all.ToArray(), "jenks", skewness, false, decimals);
        }

        private static AutoBreakResult NiceResult(double lower, double upper, int classes, double skewness)
        {
            if (classes <= 1) return SingleResult(lower, upper, "nice", skewness);
            double span = upper - lower;
            double step = NiceStep(span / classes);
            if (step <= 0) step = span / classes;
            double start = Clean(Math.Floor(lower / step) * step);
            var bounds = new List<double>();
            for (int index = 1; index <= classes; index++)
            {
                double value = Clean(start + index * step);
                if (bounds.Count > 0 && value <= bounds[bounds.Count - 1]) value = Clean(bounds[bounds.Count - 1] + step);
                bounds.Add(value);
            }
            if (bounds[bounds.Count - 1] < upper)
            {
                double target = Clean(Math.Ceiling(upper / step - 1e-9) * step);
                if (bounds.Count > 1 && target <= bounds[bounds.Count - 2]) target = Clean(bounds[bounds.Count - 2] + step);
                bounds[bounds.Count - 1] = target;
            }
            int decimals = DecimalPlaces(new[] { start, step });
            var all = new List<double> { start };
            all.AddRange(bounds);
            return Result(all.ToArray(), "nice", skewness, false, decimals);
        }

        private static double LogAnchor(List<double> values, double lower, double upper)
        {
            double anchor = 0.0;
            foreach (double q in new[] { 0.05, 0.10, 0.25, 0.50, 0.75, 0.90, 0.99 })
            {
                double value = Quantile(values, q);
                if (value > lower)
                {
                    anchor = NiceFloor(value);
                    break;
                }
            }
            if (anchor <= lower)
            {
                double positive = upper;
                foreach (double value in values)
                {
                    if (value > lower) { positive = value; break; }
                }
                anchor = positive;
            }
            if (anchor >= upper * 0.75) anchor = Math.Max(lower, NiceCeil(upper / 100.0));
            if (upper > 0) anchor = Math.Max(anchor, upper * 1e-9);
            return Math.Min(Math.Max(anchor, lower), upper);
        }

        private static double[] LadderCandidates(List<double> values, double lower, double upper, double anchor)
        {
            if (upper <= anchor) return new double[0];
            int lowExponent = anchor > 0 ? (int)Math.Floor(Math.Log10(anchor)) : (int)Math.Floor(Math.Log10(upper));
            int highExponent = (int)Math.Floor(Math.Log10(upper));
            var candidates = new SortedSet<double>();
            for (int exponent = highExponent; exponent >= lowExponent; exponent--)
            {
                double baseValue = Math.Pow(10.0, exponent);
                foreach (double multiple in new[] { 1.0, 2.0, 2.5, 5.0 })
                {
                    double value = Clean(multiple * baseValue);
                    if (lower < value && value >= anchor && value < upper) candidates.Add(value);
                }
            }
            return candidates.ToArray();
        }

        private static double[] LadderThresholds(List<double> values, double lower, double upper, int count)
        {
            if (count <= 0 || upper <= lower) return new double[0];
            double anchor = LogAnchor(values, lower, upper);
            double[] candidates = LadderCandidates(values, lower, upper, anchor);
            if (candidates.Length == 0) return new double[0];
            var chosen = new List<double>();
            if (candidates.Length > count)
            {
                if (count == 1)
                {
                    chosen.Add(candidates[candidates.Length / 2]);
                }
                else
                {
                    var indices = new SortedSet<int>();
                    for (int i = 0; i < count; i++)
                        indices.Add((int)Math.Round(i * (candidates.Length - 1) / (double)(count - 1), MidpointRounding.ToEven));
                    foreach (int index in indices) chosen.Add(candidates[index]);
                }
            }
            else
            {
                chosen.AddRange(candidates);
            }
            var result = new List<double>();
            for (int i = 0; i < chosen.Count && i < count; i++) result.Add(Clean(chosen[i]));
            return result.ToArray();
        }

        private static (double cap, bool capped) ChooseCap(List<double> values, double lower, double upper, int classes)
        {
            if (classes < 2 || upper <= 0 || lower >= upper) return (upper, false);
            double minimum = NiceFloor(lower + (upper - lower) / 1000.0);
            foreach (double q in new[] { 0.995, 0.99, 0.975, 0.95, 0.90, 0.75 })
            {
                double value = Quantile(values, q);
                if (value <= lower) continue;
                double cap = Math.Max(NiceCeil(value), minimum);
                if (lower < cap && cap <= upper * 0.75) return (cap, true);
            }
            double fallback = Math.Max(NiceCeil(upper / 10.0), minimum);
            if (lower < fallback && fallback <= upper * 0.75) return (fallback, true);
            return (upper, false);
        }

        private static AutoBreakResult LogResult(List<double> values, double lower, double upper, int classes, double skewness)
        {
            if (lower < 0) throw new ClassificationValueException("method=\"log\" requires non-negative values");
            if (classes <= 1) return SingleResult(lower, upper, "log_ladder", skewness);
            (double cap, bool capped) = ChooseCap(values, lower, upper, classes);
            int internalCount = capped ? classes - 2 : classes - 1;
            double[] internals = LadderThresholds(values, lower, capped ? cap : upper, internalCount);
            var uppers = new List<double>(internals);
            if (capped) { uppers.Add(cap); uppers.Add(upper); }
            else uppers.Add(upper);
            var filtered = new SortedSet<double>();
            foreach (double value in uppers)
            {
                double cleaned = Clean(value);
                if (lower < cleaned && cleaned <= upper) filtered.Add(cleaned);
            }
            string method = capped ? "log_ladder_capped" : "log_ladder";
            var all = new List<double> { lower };
            all.AddRange(filtered);
            return Result(all.ToArray(), method, skewness, capped, null, true);
        }

        private static bool CrossesZero(double lower, double upper) => lower < 0 && 0 < upper;

        private static AutoBreakResult ZeroCenteredResult(List<double> values, double lower, double upper, int classes, double skewness)
        {
            if (classes <= 1) return SingleResult(lower, upper, "zero_centered", skewness);
            double amplitude = Math.Max(Math.Abs(lower), Math.Abs(upper));
            double raw = 2.0 * amplitude / classes;
            double step = NiceStep(raw);
            if (step <= 0) step = raw > 0 ? raw : Math.Max(amplitude, 1.0);
            int negativeIndex = (int)Math.Floor(lower / step);
            int positiveIndex = (int)Math.Ceiling(upper / step);
            while (positiveIndex - negativeIndex > classes * 2)
            {
                double bigger = NiceStep(step * 1.01);
                if (bigger <= step) step *= 2.0; else step = bigger;
                negativeIndex = (int)Math.Floor(lower / step);
                positiveIndex = (int)Math.Ceiling(upper / step);
            }
            var breaks = new List<double>();
            for (int index = negativeIndex; index <= positiveIndex; index++)
                breaks.Add(Clean(index * step));
            var filtered = new List<double>();
            for (int i = 0; i < breaks.Count; i++)
            {
                if (i == 0 || breaks[i] > breaks[i - 1]) filtered.Add(breaks[i]);
            }
            if (filtered[0] > lower) filtered.Insert(0, Clean(filtered[0] - step));
            if (filtered[filtered.Count - 1] < upper) filtered.Add(Clean(filtered[filtered.Count - 1] + step));
            if (!filtered.Contains(0.0))
            {
                filtered.Add(0.0);
                filtered = filtered.Distinct().OrderBy(v => v).ToList();
            }
            return Result(filtered.ToArray(), "zero_centered", skewness, false);
        }

        private static bool IsExtremeRight(List<double> values, double lower, double upper, double skewness)
        {
            if (lower < 0 || upper <= 0) return false;
            double p99 = Quantile(values, 0.99);
            double ratio = upper != 0 ? p99 / upper : 1.0;
            double mean = 0.0;
            foreach (double v in values) mean += v;
            mean /= values.Count;
            double median = Quantile(values, 0.5);
            double medianRatio = mean > 0 ? median / mean : 1.0;
            return (ratio <= 0.35 && (skewness >= 2.5 || medianRatio <= 0.5)) || ratio <= 0.05 ||
                   (medianRatio <= 0.1 && skewness >= 1.0);
        }

        // ============================================================== texts and QA ========

        private static Texts BuildTexts(Spec spec, JsonObject classification, DataResult data)
        {
            string source = spec.NoteSourceNote;
            if (source == null)
            {
                string classSource = StringAt(classification, "source_note");
                source = !string.IsNullOrEmpty(classSource) ? classSource : GenericSource(spec, data);
            }
            string crs = spec.NoteCrsNote ?? DefaultCrsNote(spec, data);
            string legend = spec.NoteLegendTitle ?? StringAt(classification, "legend_title") ?? "";
            return new Texts { LegendTitle = legend, SourceNote = source, CrsNote = crs };
        }

        private static string GenericSource(Spec spec, DataResult data)
        {
            if (data.Source == "cloud")
            {
                JsonObject meta = data.CloudMeta as JsonObject;
                string what = meta != null ? StringAt(meta, "collection") : null;
                if (string.IsNullOrEmpty(what)) what = spec.CloudRequest != null ? spec.CloudRequest.DatasetKind : "";
                return spec.English
                    ? "Data source: " + what + " (STAC/COG cloud access)"
                    : "数据来源：" + what + "（云端 STAC/COG 按需裁剪）";
            }
            string name = FileName(spec.DataPath);
            return spec.English ? "Data source: " + name : "数据来源：" + name;
        }

        private static string DefaultCrsNote(Spec spec, DataResult data)
        {
            CloudRequestSpec target = data.Source == "cloud" ? spec.CloudRequest : null;
            if (target == null || !target.HasTarget)
                return spec.English ? CRS_NOTE_EN : CRS_NOTE_ZH;
            string text = target.TargetIsInt ? "WKID " + target.TargetInt.ToString(CultureInfo.InvariantCulture) : target.TargetText;
            return spec.English ? "Coordinate system: " + text : "坐标系：" + text;
        }

        private static JsonObject BuildQaSpec(Spec spec, JsonObject classification, Texts texts)
        {
            return new JsonObject
            {
                ["export_dpi"] = CreateDpiNode(spec),
                ["title"] = spec.Title,
                ["english"] = spec.English,
                ["font"] = spec.Font,
                ["latin_font"] = spec.English ? spec.Font : LATIN_FONT,
                ["journal"] = true,
                ["legend_title"] = texts.LegendTitle,
                ["source_note"] = texts.SourceNote,
                ["crs_note"] = texts.CrsNote,
                ["breaks"] = CloneNode(classification["breaks"]),
                ["class_labels"] = CloneNode(classification["class_labels"]),
                ["colors"] = CloneNode(classification["colors"]),
                ["unique_values"] = CloneNode(classification["unique_values"]),
            };
        }

        // =============================================================== live steps ========

        private static JsonArray BuildLiveSteps(Spec spec, JsonObject classification, JsonObject layout, Texts texts, JsonNode waterContext)
        {
            string outputPath = spec.OutputPath;
            string fallbackLayer = spec.LayerName;
            if (string.IsNullOrEmpty(fallbackLayer) && !string.IsNullOrEmpty(spec.DataPath))
                fallbackLayer = FileStem(spec.DataPath);
            string blendMode = EffectiveStyleBlendMode(spec, waterContext);
            JsonObject styleArgs = StyleArguments(classification, spec.MapName, fallbackLayer, blendMode);
            JsonObject assembleArgs = AssembleArguments(spec, layout, texts, spec.MapName, spec.LayoutName);
            assembleArgs["template_style"] = CloneNode(spec.TemplateStyle);

            JsonArray steps = new JsonArray();
            steps.Add(Step(1, "ensure_project", "/project/ensure",
                new JsonObject { ["aprx_path"] = null, ["create_if_missing"] = false }, true,
                "Make sure ArcGIS Pro has an open project (409 NO_OPEN_PROJECT otherwise)."));
            steps.Add(Step(2, "create_map", "/map/create",
                new JsonObject { ["name"] = spec.MapName, ["clear_default_basemaps"] = true }, true,
                "Create the map without the default basemap layers."));
            steps.Add(Step(3, "add_layer", "/map/add_layer",
                new JsonObject
                {
                    ["map_name"] = spec.MapName,
                    ["data_path"] = spec.DataPath,
                    ["layer_name"] = spec.LayerName,
                    ["visible"] = true,
                }, true,
                "Add the data as the first, visible layer of the map."));
            steps.Add(Step(4, "style_layer", "/layer/style", styleArgs, true,
                "Apply raster classification or unique-value symbology to the live layer."));
            steps.Add(Step(5, "create_layout", "/layout/create",
                new JsonObject
                {
                    ["name"] = spec.LayoutName,
                    ["width_mm"] = spec.PageMm[0],
                    ["height_mm"] = spec.PageMm[1],
                    ["open_view"] = spec.OpenView,
                    ["template_pagx"] = spec.TemplatePagx,
                }, true,
                "Create the layout and open it in the Pro UI when open_view is set."));
            steps.Add(Step(6, "assemble_academic_layout", "/layout/assemble_academic", assembleArgs, true,
                "Assemble the native double-neatline academic layout in the live Pro UI."));
            steps.Add(Step(7, "export_layout", "/layout/export",
                new JsonObject
                {
                    ["layout_name"] = spec.LayoutName,
                    ["output_path"] = outputPath,
                    ["dpi"] = CreateDpiNode(spec),
                }, outputPath != null,
                "Export the layout as a PNG at export_dpi (only with output_path)."));
            steps.Add(Step(8, "save_project", "/project/save", new JsonObject(), spec.SaveProject,
                "Save the project (only when save_project is True)."));
            return steps;
        }

        private static JsonObject Step(int number, string name, string endpoint, JsonObject arguments, bool enabled, string description)
        {
            return new JsonObject
            {
                ["step"] = number,
                ["name"] = name,
                ["endpoint"] = endpoint,
                ["method"] = "POST",
                ["arguments"] = arguments,
                ["enabled"] = enabled,
                ["description"] = description,
            };
        }

        private static JsonObject StyleArguments(JsonObject classification, string mapName, string layerName, string blendMode)
        {
            JsonObject args;
            string kind = classification != null ? StringAt(classification, "kind") : null;
            if (kind == "unique_values")
            {
                JsonNode unique = classification != null ? classification["unique_values"] : null;
                args = new JsonObject
                {
                    ["map_name"] = mapName,
                    ["layer_name"] = layerName,
                    ["style_kind"] = "raster_unique",
                    ["unique_values"] = IsNil(unique) ? new JsonArray() : CloneArrayOrEmpty(unique),
                    ["resampling"] = "nearest",
                };
            }
            else
            {
                JsonNode breaks = classification != null ? classification["breaks"] : null;
                JsonNode labels = classification != null ? classification["class_labels"] : null;
                JsonNode colors = classification != null ? classification["colors"] : null;
                args = new JsonObject
                {
                    ["map_name"] = mapName,
                    ["layer_name"] = layerName,
                    ["style_kind"] = "raster_classify",
                    ["breaks"] = IsNil(breaks) ? new JsonArray() : CloneArrayOrEmpty(breaks),
                    ["labels"] = IsNil(labels) ? new JsonArray() : CloneArrayOrEmpty(labels),
                    ["colors"] = IsNil(colors) ? new JsonArray() : CloneArrayOrEmpty(colors),
                    ["resampling"] = "bilinear",
                };
            }
            if (blendMode != null) args["blend_mode"] = blendMode;
            return args;
        }

        private static JsonObject AssembleArguments(Spec spec, JsonObject layout, Texts texts, string mapName, string layoutName)
        {
            JsonNode dataExtent = LiveDataExtent(layout);
            JsonObject args = new JsonObject
            {
                ["layout_name"] = layoutName,
                ["map_name"] = mapName,
                ["title"] = spec.Title,
                ["english"] = spec.English,
                ["font"] = spec.Font,
                ["latin_font"] = LATIN_FONT,
                ["legend_title"] = texts.LegendTitle,
                ["source_note"] = texts.SourceNote,
                ["crs_note"] = texts.CrsNote,
                ["frame_rect"] = NumArray(spec.FrameRect),
                ["data_extent"] = dataExtent == null ? null : NumArray(ReadNumberArray(dataExtent)),
                ["placements"] = CloneNode(layout["placements"]),
                ["double_neatline"] = true,
                ["graticule"] = true,
                ["open_view"] = spec.OpenView,
            };
            return args;
        }

        private static JsonNode LiveDataExtent(JsonObject layout)
        {
            if (layout == null) return null;
            string basis = StringAt(layout, "extent_basis");
            if (basis == "default_rectangle" || basis == "sample_kind" || basis == "bbox_wgs84") return null;
            JsonObject extent = layout["extent"] as JsonObject;
            if (basis == "raster_footprint" && extent != null && !IsNil(extent["wgs84"]))
                return extent["wgs84"];
            JsonNode raw = layout["data_extent"];
            return IsNil(raw) ? null : raw;
        }

        private static JsonNode CloneArrayOrEmpty(JsonNode node)
        {
            JsonNode clone = CloneNode(node);
            return clone is JsonArray arr ? arr : new JsonArray();
        }

        private static string EffectiveStyleBlendMode(Spec spec, JsonNode waterContext)
        {
            if (spec.BlendMode != null) return spec.BlendMode;
            if (spec.AutoBasemap && RecommendedHasHillshade(waterContext)) return "multiply";
            return null;
        }

        private static bool RecommendedHasHillshade(JsonNode waterContext)
        {
            if (waterContext is not JsonObject wc) return false;
            JsonNode basemapsNode = wc["recommended_basemaps"];
            if (basemapsNode is not JsonArray basemaps) return false;
            foreach (JsonNode item in basemaps)
            {
                if (item is not JsonObject basemap) continue;
                string name = StringAt(basemap, "name") ?? "";
                string url = StringAt(basemap, "url") ?? "";
                if ((name + " " + url).ToLowerInvariant().Contains("hillshade")) return true;
            }
            return false;
        }

        // =================================================================== layout ========

        private static JsonObject BuildLayout(Spec spec)
        {
            try
            {
                List<List<Pt>> rings;
                string basis;
                double[] frame = null;
                string wkt = null;
                if (spec.Polygons != null)
                {
                    rings = ParsePolygons(spec.Polygons);
                    basis = "polygons";
                }
                else if (spec.SampleKind != null)
                {
                    rings = SampleRegionPolygons(spec.SampleKind);
                    basis = "sample_kind";
                }
                else if (spec.BboxWgs84 != null)
                {
                    frame = BboxFrame(spec.BboxWgs84);
                    rings = new List<List<Pt>> { BboxRing(spec.BboxWgs84, frame) };
                    basis = "bbox_wgs84";
                }
                else
                {
                    // No study-area geometry and no GDAL: the Python code also falls back to the
                    // placeholder rectangle when GDAL is unavailable or the raster is unreadable.
                    rings = new List<List<Pt>>
                    {
                        new List<Pt> { new Pt(0.0, 0.0), new Pt(40000.0, 0.0), new Pt(40000.0, 30000.0), new Pt(0.0, 30000.0), new Pt(0.0, 0.0) },
                    };
                    basis = "default_rectangle";
                }
                LayoutResult result = OptimizeJournalLayout(rings, spec.FrameRect, spec.Options, 80);
                return LayoutToJson(result, basis, frame, wkt);
            }
            catch (LayoutInputException ex)
            {
                throw new RenderConfigException("layout failed: " + ex.Message);
            }
            catch (RenderConfigException) { throw; }
            catch (Exception ex)
            {
                throw new RenderException("layout failed: " + ex.Message);
            }
        }

        private static JsonObject LayoutToJson(LayoutResult result, string basis, double[] frame, string wkt)
        {
            string spatialReference;
            switch (basis)
            {
                case "bbox_wgs84":
                    spatialReference = "WGS 1984 geographic (EPSG:4326), derived from bbox_wgs84";
                    break;
                case "raster_footprint":
                    spatialReference = "the raster footprint";
                    break;
                case "polygons":
                    spatialReference = "the map units of the input polygons";
                    break;
                case "sample_kind":
                    spatialReference = "synthetic sample coordinates of layout_optimizer";
                    break;
                default:
                    spatialReference = "placeholder (no study-area geometry was given)";
                    break;
            }

            double[] ext = result.DataExtent;
            var extent = new JsonObject
            {
                ["x_min"] = ext[0],
                ["y_min"] = ext[1],
                ["x_max"] = ext[2],
                ["y_max"] = ext[3],
                ["spatial_reference"] = spatialReference,
            };
            if (frame != null)
            {
                double[] p1 = ToLonLat(ext[0], ext[1], frame);
                double[] p2 = ToLonLat(ext[2], ext[3], frame);
                extent["wgs84"] = new JsonArray { p1[0], p1[1], p2[0], p2[1] };
            }
            if (!string.IsNullOrEmpty(wkt)) extent["wkt"] = wkt;

            JsonObject placements = PlacementsJson(result.Placements);
            JsonObject baselinePlacements = PlacementsJson(result.BaselinePlacements);
            var elements = new JsonObject();
            foreach (string name in ELEMENTS)
                elements[name] = NumArray(result.Placements[name].Rect);

            var metrics = new JsonObject
            {
                ["overlap_ratio"] = result.OverlapRatio,
                ["baseline_overlap_ratio"] = result.BaselineOverlapRatio,
                ["overlap_reduction"] = result.OverlapReduction,
                ["relative_reduction_pct"] = result.RelativeReductionPct,
                ["fill_ratio"] = result.FillRatio,
                ["candidates_evaluated"] = result.CandidatesEvaluated,
            };
            var qaMeta = new JsonObject
            {
                ["fill_ratio"] = result.FillRatio,
                ["page_mm"] = NumArray(result.PageMm),
                ["elements"] = elements,
                ["overlap_ratio"] = result.OverlapRatio,
            };

            return new JsonObject
            {
                ["geometry_type"] = result.GeometryType,
                ["aspect_ratio"] = result.AspectRatio,
                ["shift_ratio"] = NumArray(result.ShiftRatio),
                ["data_extent"] = NumArray(result.DataExtent),
                ["extent_basis"] = basis,
                ["extent"] = extent,
                ["placements"] = placements,
                ["metrics"] = metrics,
                ["qa_layout_meta"] = qaMeta,
                ["baseline_is_legal"] = result.BaselineIsLegal,
                ["shift_limits"] = NumArray(result.ShiftLimits),
                ["analysis"] = AnalysisJson(result.Analysis),
            };
        }

        private static JsonObject PlacementsJson(Dictionary<string, Placement> placements)
        {
            var obj = new JsonObject();
            foreach (string name in ELEMENTS)
            {
                Placement p = placements[name];
                obj[name] = new JsonObject
                {
                    ["corner"] = p.Corner,
                    ["rect"] = NumArray(p.Rect),
                    ["anchor"] = p.Anchor,
                };
            }
            return obj;
        }

        private static JsonObject AnalysisJson(AnalysisData a)
        {
            return new JsonObject
            {
                ["mbr"] = NumArray(a.Mbr),
                ["aspect_ratio"] = a.AspectRatio,
                ["part_count"] = a.PartCount,
                ["centroid_norm"] = NumArray(a.CentroidNorm),
                ["diagonal_corr"] = a.DiagonalCorr,
                ["geometry_type"] = a.GeometryType,
                ["corner_empty_scores"] = new JsonObject
                {
                    ["TL"] = a.CornerTL,
                    ["TR"] = a.CornerTR,
                    ["BL"] = a.CornerBL,
                    ["BR"] = a.CornerBR,
                },
                ["width"] = a.Width,
                ["height"] = a.Height,
                ["area"] = a.Area,
                ["frame_rect"] = NumArray(a.FrameRect),
                ["grid_size"] = a.GridSize,
            };
        }

        private static double[] BboxFrame(double[] bbox)
        {
            double minLon = bbox[0], minLat = bbox[1], maxLon = bbox[2], maxLat = bbox[3];
            double lat0 = Math.Min(89.9, Math.Max(-89.9, (minLat + maxLat) / 2.0));
            return new[]
            {
                (minLon + maxLon) / 2.0, lat0,
                Math.Cos(lat0 * Math.PI / 180.0) * METRES_PER_DEGREE_LON, METRES_PER_DEGREE_LAT,
            };
        }

        private static List<Pt> BboxRing(double[] bbox, double[] frame)
        {
            double lon0 = frame[0], lat0 = frame[1], kx = frame[2], ky = frame[3];
            double[][] points =
            {
                new[] { bbox[0], bbox[1] }, new[] { bbox[2], bbox[1] }, new[] { bbox[2], bbox[3] },
                new[] { bbox[0], bbox[3] }, new[] { bbox[0], bbox[1] },
            };
            var ring = new List<Pt>();
            foreach (double[] p in points) ring.Add(new Pt((p[0] - lon0) * kx, (p[1] - lat0) * ky));
            return ring;
        }

        private static double[] ToLonLat(double x, double y, double[] frame)
        {
            return new[] { frame[0] + x / frame[2], frame[1] + y / frame[3] };
        }

        // ------------------------------------------------------------ polygon parsing ------
        private readonly struct Pt
        {
            public readonly double X;
            public readonly double Y;
            public Pt(double x, double y) { X = x; Y = y; }
        }

        private static bool IsPointNode(JsonNode node)
        {
            if (node == null || node.GetValueKind() != JsonValueKind.Array) return false;
            JsonArray arr = node.AsArray();
            return arr.Count == 2 && IsNumberNode(arr[0]) && IsNumberNode(arr[1]);
        }

        private static List<List<Pt>> ParsePolygons(JsonNode node)
        {
            if (node == null || node.GetValueKind() == JsonValueKind.Null)
                throw new LayoutInputException("polygons is None");
            if (node.GetValueKind() != JsonValueKind.Array)
                throw new LayoutInputException("polygons must be a sequence of rings, of points or a 4-number bbox, got " +
                                                node.GetValueKind());
            JsonArray items = node.AsArray();
            if (items.Count == 0) throw new LayoutInputException("polygons is empty");
            List<JsonNode> ringNodes;
            bool allNumbers = true;
            foreach (JsonNode item in items)
            {
                if (!IsNumberNode(item)) { allNumbers = false; break; }
            }
            if (allNumbers)
            {
                if (items.Count != 4)
                    throw new LayoutInputException("a bbox must have exactly 4 numbers (min_x, min_y, max_x, max_y), got " + items.Count);
                double[] values = new double[4];
                for (int i = 0; i < 4; i++) TryNumber(items[i], out values[i]);
                if (values[2] <= values[0] || values[3] <= values[1])
                    throw new LayoutInputException("bbox must satisfy min_x < max_x and min_y < max_y, got " + FormatNumberList(values));
                ringNodes = new List<JsonNode>
                {
                    new JsonArray
                    {
                        new JsonArray { values[0], values[1] },
                        new JsonArray { values[2], values[1] },
                        new JsonArray { values[2], values[3] },
                        new JsonArray { values[0], values[3] },
                    },
                };
            }
            else if (IsPointNode(items[0]))
            {
                ringNodes = new List<JsonNode> { items };
            }
            else
            {
                ringNodes = new List<JsonNode>();
                foreach (JsonNode item in items) ringNodes.Add(item);
            }

            var rings = new List<List<Pt>>();
            for (int index = 0; index < ringNodes.Count; index++)
            {
                JsonNode ringNode = ringNodes[index];
                if (ringNode == null || ringNode.GetValueKind() != JsonValueKind.Array || IsNumberNode(ringNode))
                    throw new LayoutInputException("ring " + index + " is not a sequence of (x, y) points");
                rings.Add(ParseRing(ringNode.AsArray(), index));
            }
            ValidateGeometryExtentAndArea(rings);
            return rings;
        }

        private static List<Pt> ParseRing(JsonArray ringArray, int index)
        {
            var points = new List<Pt>();
            foreach (JsonNode pointNode in ringArray)
            {
                if (pointNode == null || pointNode.GetValueKind() != JsonValueKind.Array)
                    throw new LayoutInputException("ring " + index + " must be a 2-D sequence of (x, y) points, got shape ()");
                JsonArray point = pointNode.AsArray();
                if (point.Count != 2 || !IsNumberNode(point[0]) || !IsNumberNode(point[1]))
                    throw new LayoutInputException("ring " + index + " must be a 2-D sequence of (x, y) points, got shape (" +
                                                    point.Count + ",)");
                TryNumber(point[0], out double x);
                TryNumber(point[1], out double y);
                if (!double.IsFinite(x) || !double.IsFinite(y))
                    throw new LayoutInputException("ring " + index + " contains NaN or infinite coordinates");
                points.Add(new Pt(x, y));
            }
            if (points.Count > 1 && points[0].X == points[points.Count - 1].X && points[0].Y == points[points.Count - 1].Y)
                points.RemoveAt(points.Count - 1);
            if (points.Count < 3)
                throw new LayoutInputException("ring " + index + " has only " + points.Count +
                                                " distinct point(s); at least 3 are needed");
            return points;
        }

        private static void ValidateGeometryExtentAndArea(List<List<Pt>> rings)
        {
            if (rings.Count == 0) throw new LayoutInputException("polygons is empty");
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
            int totalPoints = 0;
            foreach (var ring in rings)
            {
                foreach (Pt p in ring)
                {
                    totalPoints++;
                    if (p.X < minX) minX = p.X;
                    if (p.Y < minY) minY = p.Y;
                    if (p.X > maxX) maxX = p.X;
                    if (p.Y > maxY) maxY = p.Y;
                }
            }
            double extent = Math.Max(maxX - minX, maxY - minY);
            if (!(extent > 0)) throw new LayoutInputException("all points are identical; the geometry has no extent");
            for (int index = 0; index < rings.Count; index++)
            {
                double area2 = RingCrossSum(rings[index]);
                if (Math.Abs(area2) <= 1e-12 * extent * extent)
                    throw new LayoutInputException("ring " + index + " has zero area (collinear or identical points)");
            }
        }

        private static double RingCrossSum(List<Pt> ring)
        {
            double sum = 0.0;
            int n = ring.Count;
            for (int i = 0; i < n; i++)
            {
                Pt a = ring[i];
                Pt b = ring[(i + 1) % n];
                sum += a.X * b.Y - b.X * a.Y;
            }
            return sum;
        }

        private static List<List<Pt>> NormalizeRings(List<List<Pt>> input)
        {
            if (input == null) throw new LayoutInputException("polygons is None");
            if (input.Count == 0) throw new LayoutInputException("polygons is empty");
            var rings = new List<List<Pt>>();
            for (int index = 0; index < input.Count; index++)
            {
                List<Pt> ring = input[index];
                if (ring == null)
                    throw new LayoutInputException("ring " + index + " is not a sequence of (x, y) points");
                var points = new List<Pt>(ring);
                if (points.Count > 1 && points[0].X == points[points.Count - 1].X && points[0].Y == points[points.Count - 1].Y)
                    points.RemoveAt(points.Count - 1);
                if (points.Count < 3)
                    throw new LayoutInputException("ring " + index + " has only " + points.Count +
                                                    " distinct point(s); at least 3 are needed");
                rings.Add(points);
            }
            ValidateGeometryExtentAndArea(rings);
            return rings;
        }

        // -------------------------------------------------------- geometry & raster -------

        private sealed class GeometryData
        {
            public double[] Xi, Yi, Xj, Yj;
            public double[] Mbr;
            public int PartCount;
            public double Area;
            public Pt Centroid;
        }

        private static GeometryData Geometry(List<List<Pt>> rings)
        {
            var xi = new List<double>();
            var yi = new List<double>();
            var xj = new List<double>();
            var yj = new List<double>();
            var areas2 = new List<double>(rings.Count);
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
            foreach (List<Pt> ring in rings)
            {
                int n = ring.Count;
                double area2 = 0.0;
                for (int i = 0; i < n; i++)
                {
                    Pt a = ring[i], b = ring[(i + 1) % n];
                    xi.Add(a.X); yi.Add(a.Y); xj.Add(b.X); yj.Add(b.Y);
                    area2 += a.X * b.Y - b.X * a.Y;
                    if (a.X < minX) minX = a.X;
                    if (a.Y < minY) minY = a.Y;
                    if (a.X > maxX) maxX = a.X;
                    if (a.Y > maxY) maxY = a.Y;
                }
                areas2.Add(area2);
            }
            var centres = new List<Pt>(rings.Count);
            var weights = new double[rings.Count];
            for (int r = 0; r < rings.Count; r++)
            {
                List<Pt> ring = rings[r];
                double area2 = areas2[r];
                weights[r] = Math.Abs(area2);
                if (area2 == 0.0)
                {
                    double sx = 0.0, sy = 0.0;
                    foreach (Pt p in ring) { sx += p.X; sy += p.Y; }
                    centres.Add(new Pt(sx / ring.Count, sy / ring.Count));
                }
                else
                {
                    double cx = 0.0, cy = 0.0;
                    int n = ring.Count;
                    for (int i = 0; i < n; i++)
                    {
                        Pt a = ring[i], b = ring[(i + 1) % n];
                        double cross = (a.X * b.Y - b.X * a.Y) / (3.0 * area2);
                        cx += (a.X + b.X) * cross;
                        cy += (a.Y + b.Y) * cross;
                    }
                    centres.Add(new Pt(cx, cy));
                }
            }
            double total = 0.0;
            foreach (double w in weights) total += w;
            double centreX = 0.0, centreY = 0.0;
            if (total > 0)
            {
                for (int r = 0; r < rings.Count; r++)
                {
                    centreX += centres[r].X * weights[r];
                    centreY += centres[r].Y * weights[r];
                }
                centreX /= total;
                centreY /= total;
            }
            else
            {
                foreach (Pt c in centres) { centreX += c.X; centreY += c.Y; }
                centreX /= rings.Count;
                centreY /= rings.Count;
            }
            return new GeometryData
            {
                Xi = xi.ToArray(),
                Yi = yi.ToArray(),
                Xj = xj.ToArray(),
                Yj = yj.ToArray(),
                Mbr = new[] { minX, minY, maxX, maxY },
                PartCount = rings.Count,
                Area = total / 2.0,
                Centroid = new Pt(centreX, centreY),
            };
        }

        private const int SUB_BINS = 8;
        private const double EPS = 1e-9;

        private static bool[] Rasterize(GeometryData geometry, double[] extent, int gridSize)
        {
            int size = gridSize;
            var grid = new bool[size * size];
            double[] xi = geometry.Xi, yi = geometry.Yi, xj = geometry.Xj, yj = geometry.Yj;
            if (xi.Length == 0) return grid;
            double xmin = extent[0], ymin = extent[1], xmax = extent[2], ymax = extent[3];
            double width = xmax - xmin, height = ymax - ymin;
            int bins = size * SUB_BINS;
            var hist = new int[bins];
            var prefix = new int[bins + 1];
            var crossings = new List<double>();
            var rowY = new double[size];
            for (int r = 0; r < size; r++) rowY[r] = ymin + (r + 0.5) * height / size;
            for (int r = 0; r < size; r++)
            {
                double y = rowY[r];
                crossings.Clear();
                for (int e = 0; e < xi.Length; e++)
                {
                    double y0 = yi[e], y1 = yj[e];
                    if ((y0 <= y && y1 > y) || (y1 <= y && y0 > y))
                    {
                        double x = xi[e] + (y - y0) * (xj[e] - xi[e]) / (y1 - y0);
                        crossings.Add(x);
                    }
                }
                if (crossings.Count < 2) continue;
                Array.Clear(hist, 0, bins);
                foreach (double x in crossings)
                {
                    int sub = (int)Math.Floor((x - xmin) / width * bins);
                    if (sub < 0) sub = 0;
                    if (sub > bins - 1) sub = bins - 1;
                    hist[sub]++;
                }
                prefix[0] = 0;
                for (int b = 0; b < bins; b++) prefix[b + 1] = prefix[b] + hist[b];
                int baseIndex = r * size;
                for (int c = 0; c < size; c++)
                {
                    int centreBin = c * SUB_BINS + SUB_BINS / 2;
                    int left = prefix[centreBin];
                    if ((left & 1) == 1) grid[baseIndex + c] = true;
                }
            }
            return grid;
        }

        private static double[] ComputeDataExtent(double[] mbr, double[] frame, double pad, double dx, double dy)
        {
            double minX = mbr[0], minY = mbr[1], maxX = mbr[2], maxY = mbr[3];
            double fx = frame[0], fy = frame[1], fw = frame[2], fh = frame[3];
            double limitX, limitY;
            ShiftLimits(mbr, frame, pad, 0.02, out limitX, out limitY);
            dx = Math.Min(Math.Max(dx, -limitX), limitX);
            dy = Math.Min(Math.Max(dy, -limitY), limitY);
            double scale = Math.Max((maxX - minX) * pad / fw, (maxY - minY) * pad / fh);
            double extentW = fw * scale, extentH = fh * scale;
            double centreX = (minX + maxX) / 2.0 - dx * extentW;
            double centreY = (minY + maxY) / 2.0 - dy * extentH;
            return new[]
            {
                centreX - extentW / 2.0, centreY - extentH / 2.0,
                centreX + extentW / 2.0, centreY + extentH / 2.0,
            };
        }

        private static void ShiftLimits(double[] mbr, double[] frame, double pad, double edgeFraction, out double limitX, out double limitY)
        {
            double fx = frame[0], fy = frame[1], fw = frame[2], fh = frame[3];
            double minX = mbr[0], minY = mbr[1], maxX = mbr[2], maxY = mbr[3];
            double scale = Math.Max((maxX - minX) * pad / fw, (maxY - minY) * pad / fh);
            limitX = 0.5 - (maxX - minX) / (fw * scale) / 2.0 - edgeFraction;
            limitY = 0.5 - (maxY - minY) / (fh * scale) / 2.0 - edgeFraction;
            if (limitX < 0) limitX = 0.0;
            if (limitY < 0) limitY = 0.0;
        }

        private static void CellCentres(double[] frame, int gridSize, out double[] columns, out double[] rows)
        {
            double fx = frame[0], fy = frame[1], fw = frame[2], fh = frame[3];
            columns = new double[gridSize];
            rows = new double[gridSize];
            for (int i = 0; i < gridSize; i++)
            {
                columns[i] = fx + (i + 0.5) * fw / gridSize;
                rows[i] = fy + (i + 0.5) * fh / gridSize;
            }
        }

        private static List<int> RectMaskCells(double[] rect, double[] frame, int gridSize)
        {
            CellCentres(frame, gridSize, out double[] columns, out double[] rows);
            double x = rect[0], y = rect[1], width = rect[2], height = rect[3];
            var cellList = new List<int>();
            for (int r = 0; r < gridSize; r++)
            {
                if (!(rows[r] >= y - EPS && rows[r] <= y + height + EPS)) continue;
                for (int c = 0; c < gridSize; c++)
                {
                    if (columns[c] >= x - EPS && columns[c] <= x + width + EPS)
                        cellList.Add(r * gridSize + c);
                }
            }
            return cellList;
        }

        private static bool[] RectMask(double[] rect, double[] frame, int gridSize)
        {
            CellCentres(frame, gridSize, out double[] columns, out double[] rows);
            double x = rect[0], y = rect[1], width = rect[2], height = rect[3];
            var mask = new bool[gridSize * gridSize];
            for (int r = 0; r < gridSize; r++)
            {
                if (!(rows[r] >= y - EPS && rows[r] <= y + height + EPS)) continue;
                for (int c = 0; c < gridSize; c++)
                {
                    if (columns[c] >= x - EPS && columns[c] <= x + width + EPS)
                        mask[r * gridSize + c] = true;
                }
            }
            return mask;
        }

        // ------------------------------------------------------- analysis / scoring -------

        private sealed class AnalysisData
        {
            public double[] Mbr;
            public double AspectRatio;
            public int PartCount;
            public double[] CentroidNorm;
            public double DiagonalCorr;
            public string GeometryType;
            public double CornerTL, CornerTR, CornerBL, CornerBR;
            public double Width, Height, Area;
            public double[] FrameRect;
            public int GridSize;
        }

        private static AnalysisData AnalyzeGeometry(List<List<Pt>> rings, double[] frame, int gridSize)
        {
            GeometryData geometry = Geometry(rings);
            double[] mbr = geometry.Mbr;
            double width = mbr[2] - mbr[0], height = mbr[3] - mbr[1];
            double[] extent = ComputeDataExtent(mbr, frame, 1.08, 0.0, 0.0);
            bool[] grid = Rasterize(geometry, extent, gridSize);
            double sumRows = 0.0, sumCols = 0.0;
            int count = 0;
            var rowsList = new List<double>();
            var colsList = new List<double>();
            for (int r = 0; r < gridSize; r++)
            {
                for (int c = 0; c < gridSize; c++)
                {
                    if (!grid[r * gridSize + c]) continue;
                    count++;
                    sumRows += r;
                    sumCols += c;
                    rowsList.Add(r);
                    colsList.Add(c);
                }
            }
            double diagonalCorr = 0.0;
            if (count >= 2)
            {
                double meanR = sumRows / count, meanC = sumCols / count;
                double varR = 0.0, varC = 0.0, cov = 0.0;
                for (int i = 0; i < count; i++)
                {
                    double dr = rowsList[i] - meanR, dc = colsList[i] - meanC;
                    varR += dr * dr; varC += dc * dc; cov += dc * dr;
                }
                if (varR > 0.0 && varC > 0.0)
                    diagonalCorr = Math.Abs(cov / Math.Sqrt(varR * varC));
            }
            double aspect = width / height;
            string kind;
            if (geometry.PartCount >= 2) kind = "multi_part";
            else if (diagonalCorr >= 0.5) kind = "diagonal";
            else if (aspect >= 1.5) kind = "wide";
            else if (aspect <= 1.0 / 1.5) kind = "tall";
            else kind = "compact";

            double[] corners = CornerScores(grid, mbr, extent, frame, gridSize);
            return new AnalysisData
            {
                Mbr = mbr,
                AspectRatio = aspect,
                PartCount = geometry.PartCount,
                CentroidNorm = new[]
                {
                    (geometry.Centroid.X - mbr[0]) / width,
                    (geometry.Centroid.Y - mbr[1]) / height,
                },
                DiagonalCorr = diagonalCorr,
                GeometryType = kind,
                CornerTL = corners[0], CornerTR = corners[1], CornerBL = corners[2], CornerBR = corners[3],
                Width = width,
                Height = height,
                Area = geometry.Area,
                FrameRect = (double[])frame.Clone(),
                GridSize = gridSize,
            };
        }

        private static double[] CornerScores(bool[] grid, double[] mbr, double[] extent, double[] frame, int gridSize)
        {
            CellCentres(frame, gridSize, out double[] columns, out double[] rows);
            double fx = frame[0], fy = frame[1], fw = frame[2], fh = frame[3];
            double xmin = extent[0], ymin = extent[1], xmax = extent[2], ymax = extent[3];
            double toMmX = fw / (xmax - xmin), toMmY = fh / (ymax - ymin);
            double lowX = fx + (mbr[0] - xmin) * toMmX;
            double lowY = fy + (mbr[1] - ymin) * toMmY;
            double highX = fx + (mbr[2] - xmin) * toMmX;
            double highY = fy + (mbr[3] - ymin) * toMmY;
            double centreX = (lowX + highX) / 2.0;
            double centreY = (lowY + highY) / 2.0;
            var inX = new bool[gridSize];
            var inY = new bool[gridSize];
            for (int c = 0; c < gridSize; c++)
                inX[c] = columns[c] >= lowX - EPS && columns[c] <= highX + EPS;
            for (int r = 0; r < gridSize; r++)
                inY[r] = rows[r] >= lowY - EPS && rows[r] <= highY + EPS;

            (string name, bool right, bool top)[] corners =
            {
                ("TL", false, true), ("TR", true, true), ("BL", false, false), ("BR", true, false),
            };
            var scores = new double[4];
            int ci = 0;
            foreach (var (name, right, top) in corners)
            {
                var rowOk = new bool[gridSize];
                var colOk = new bool[gridSize];
                int rowCount = 0, colCount = 0;
                for (int r = 0; r < gridSize; r++)
                {
                    bool upper = top ? rows[r] >= centreY : rows[r] <= centreY;
                    rowOk[r] = inY[r] && upper;
                    if (rowOk[r]) rowCount++;
                }
                for (int c = 0; c < gridSize; c++)
                {
                    bool left = right ? columns[c] >= centreX : columns[c] <= centreX;
                    colOk[c] = inX[c] && left;
                    if (colOk[c]) colCount++;
                }
                long cells = (long)rowCount * colCount;
                if (cells == 0)
                {
                    scores[ci++] = 1.0;
                    continue;
                }
                long inside = 0;
                for (int r = 0; r < gridSize; r++)
                {
                    if (!rowOk[r]) continue;
                    int baseIndex = r * gridSize;
                    for (int c = 0; c < gridSize; c++)
                        if (colOk[c] && grid[baseIndex + c]) inside++;
                }
                scores[ci++] = 1.0 - (double)inside / cells;
            }
            return scores;
        }

        private static double OverlapArea(double[] a, double[] b)
        {
            double width = Math.Min(a[0] + a[2], b[0] + b[2]) - Math.Max(a[0], b[0]);
            double height = Math.Min(a[1] + a[3], b[1] + b[3]) - Math.Max(a[1], b[1]);
            return width > EPS && height > EPS ? width * height : 0.0;
        }

        private static bool InsideFrame(double[] rect, double[] frame, double margin)
        {
            double x = rect[0], y = rect[1], width = rect[2], height = rect[3];
            double fx = frame[0], fy = frame[1], fw = frame[2], fh = frame[3];
            return x >= fx + margin - EPS && y >= fy + margin - EPS &&
                   x + width <= fx + fw - margin + EPS && y + height <= fy + fh - margin + EPS;
        }

        private sealed class OverlapResult
        {
            public double OverlapRatio;
            public Dictionary<string, double> PerElementOverlap;
            public List<JsonObject> ElementCollisions;
            public List<string> OutOfFrame;
            public double FillRatio;
        }

        private static OverlapResult EvaluateOverlap(List<List<Pt>> rings, double[] frame, Dictionary<string, double[]> boxes,
            double[] dataExtent, int gridSize)
        {
            GeometryData geometry = Geometry(rings);
            double[] extent = dataExtent ?? ComputeDataExtent(geometry.Mbr, frame, 1.08, 0.0, 0.0);
            bool[] grid = Rasterize(geometry, extent, gridSize);
            int total = 0;
            for (int i = 0; i < grid.Length; i++) if (grid[i]) total++;
            var union = new bool[grid.Length];
            var perElement = new Dictionary<string, double>();
            foreach (var pair in boxes)
            {
                bool[] mask = RectMask(pair.Value, frame, gridSize);
                int hit = 0;
                for (int i = 0; i < grid.Length; i++)
                {
                    if (mask[i]) union[i] = true;
                    if (grid[i] && mask[i]) hit++;
                }
                perElement[pair.Key] = total > 0 ? (double)hit / total : 0.0;
            }
            int overlap = 0;
            for (int i = 0; i < grid.Length; i++) if (grid[i] && union[i]) overlap++;
            var collisions = new List<JsonObject>();
            var names = boxes.Keys.ToList();
            for (int i = 0; i < names.Count; i++)
            {
                for (int j = i + 1; j < names.Count; j++)
                {
                    double area = OverlapArea(boxes[names[i]], boxes[names[j]]);
                    if (area > 0.0)
                        collisions.Add(new JsonObject { ["a"] = names[i], ["b"] = names[j], ["area"] = area });
                }
            }
            var outOfFrame = new List<string>();
            foreach (var pair in boxes)
                if (!InsideFrame(pair.Value, frame, 0.0)) outOfFrame.Add(pair.Key);
            double fill = Math.Max((geometry.Mbr[2] - geometry.Mbr[0]) / (extent[2] - extent[0]),
                                   (geometry.Mbr[3] - geometry.Mbr[1]) / (extent[3] - extent[1]));
            fill = Math.Min(1.0, Math.Max(0.0, fill));
            return new OverlapResult
            {
                OverlapRatio = total > 0 ? (double)overlap / total : 0.0,
                PerElementOverlap = perElement,
                ElementCollisions = collisions,
                OutOfFrame = outOfFrame,
                FillRatio = fill,
            };
        }

        // -------------------------------------------------------------- placement --------

        private sealed class AnchorPosition
        {
            public string Anchor;
            public string XSide;
            public string YSide;
            public double[] Rect;
        }

        private sealed class Placement
        {
            public string Corner;
            public double[] Rect;
            public string Anchor;
        }

        private sealed class LayoutResult
        {
            public string GeometryType;
            public double AspectRatio;
            public double[] ShiftRatio;
            public double[] DataExtent;
            public Dictionary<string, Placement> Placements;
            public Dictionary<string, Placement> BaselinePlacements;
            public double OverlapRatio;
            public double BaselineOverlapRatio;
            public double OverlapReduction;
            public double RelativeReductionPct;
            public double FillRatio;
            public int CandidatesEvaluated;
            public double[] PageMm;
            public AnalysisData Analysis;
            public bool BaselineIsLegal;
            public double[] ShiftLimits;
        }

        private static readonly (string anchor, string xSide, string ySide)[] ANCHORS =
        {
            ("TL", "L", "T"), ("TR", "R", "T"), ("BL", "L", "B"), ("BR", "R", "B"),
            ("TC", "C", "T"), ("BC", "C", "B"), ("LC", "L", "C"), ("RC", "R", "C"),
            ("LU", "L", "U"), ("LD", "L", "D"), ("RU", "R", "U"), ("RD", "R", "D"),
            ("TLq", "l", "T"), ("TRq", "r", "T"), ("BLq", "l", "B"), ("BRq", "r", "B"),
        };

        private static readonly Dictionary<string, Dictionary<string, double>> VERTICAL_PREFERENCE =
            new Dictionary<string, Dictionary<string, double>>
            {
                ["locator"] = new Dictionary<string, double> { ["T"] = 0.0, ["U"] = 0.6, ["C"] = 1.2, ["D"] = 2.2, ["B"] = 2.8 },
                ["legend"] = new Dictionary<string, double> { ["T"] = 1.4, ["U"] = 1.0, ["C"] = 0.6, ["D"] = 0.1, ["B"] = 0.0 },
                ["scalebar"] = new Dictionary<string, double> { ["T"] = 3.0, ["U"] = 1.4, ["C"] = 0.9, ["D"] = 0.3, ["B"] = 0.0 },
                ["north_arrow"] = new Dictionary<string, double> { ["T"] = 0.0, ["U"] = 0.2, ["C"] = 0.9, ["D"] = 1.8, ["B"] = 2.6 },
            };

        private static readonly Dictionary<string, Dictionary<string, double>> HORIZONTAL_PREFERENCE =
            new Dictionary<string, Dictionary<string, double>>
            {
                ["locator"] = new Dictionary<string, double> { ["L"] = 0.4, ["l"] = 0.2, ["C"] = 0.5, ["r"] = 0.0, ["R"] = 0.0 },
                ["legend"] = new Dictionary<string, double> { ["L"] = 0.4, ["l"] = 0.2, ["C"] = 1.0, ["r"] = 0.0, ["R"] = 0.0 },
                ["scalebar"] = new Dictionary<string, double> { ["L"] = 0.0, ["l"] = 0.0, ["C"] = 0.4, ["r"] = 0.3, ["R"] = 0.5 },
                ["north_arrow"] = new Dictionary<string, double> { ["L"] = 0.0, ["l"] = 0.0, ["C"] = 1.2, ["r"] = 0.2, ["R"] = 0.4 },
            };

        private static double Preference(string element, string xSide, string ySide)
            => VERTICAL_PREFERENCE[element][ySide] + HORIZONTAL_PREFERENCE[element][xSide];

        private static double AdjacencyPenalty(string legendSide, string locatorSide)
        {
            if (legendSide == "C" || locatorSide == "C") return 0.8;
            return legendSide.Length > 0 && locatorSide.Length > 0 && legendSide[0] == locatorSide[0] ? 0.0 : 1.5;
        }

        private static List<AnchorPosition> AnchorPositions(string name, double[] size, double[] frame, double margin)
        {
            double width = size[0], height = size[1];
            double fx = frame[0], fy = frame[1], fw = frame[2], fh = frame[3];
            double left = fx + margin, bottom = fy + margin, right = fx + fw - margin, top = fy + fh - margin;
            double freeW = right - left, freeH = top - bottom;
            if (freeW <= 0 || freeH <= 0)
                throw new LayoutInputException("margin " + margin.ToString("F3", CultureInfo.InvariantCulture) +
                                                " mm leaves no free area inside frame_rect " + FormatNumberTuple(frame));
            if (width > freeW + EPS || height > freeH + EPS)
                throw new LayoutInputException(name + " (" + width.ToString("F1", CultureInfo.InvariantCulture) + " x " +
                                                height.ToString("F1", CultureInfo.InvariantCulture) + " mm) does not fit into frame_rect " +
                                                FormatNumberTuple(frame) + " with margin " + margin.ToString("F1", CultureInfo.InvariantCulture) +
                                                " mm (free area " + freeW.ToString("F1", CultureInfo.InvariantCulture) + " x " +
                                                freeH.ToString("F1", CultureInfo.InvariantCulture) + " mm)");
            double centreX = (left + right) / 2.0, centreY = (bottom + top) / 2.0;
            var xOf = new Dictionary<string, double>
            {
                ["L"] = left, ["R"] = right - width, ["C"] = centreX - width / 2.0,
                ["l"] = left + 0.25 * freeW - width / 2.0, ["r"] = left + 0.75 * freeW - width / 2.0,
            };
            var yOf = new Dictionary<string, double>
            {
                ["T"] = top - height, ["B"] = bottom, ["C"] = centreY - height / 2.0,
                ["U"] = bottom + 0.75 * freeH - height / 2.0, ["D"] = bottom + 0.25 * freeH - height / 2.0,
            };
            var positions = new List<AnchorPosition>();
            var seen = new HashSet<(double, double)>();
            foreach (var anchor in ANCHORS)
            {
                double x = xOf[anchor.xSide], y = yOf[anchor.ySide];
                var key = (Math.Round(x, 6, MidpointRounding.ToEven), Math.Round(y, 6, MidpointRounding.ToEven));
                if (seen.Contains(key)) continue;
                seen.Add(key);
                positions.Add(new AnchorPosition
                {
                    Anchor = anchor.anchor, XSide = anchor.xSide, YSide = anchor.ySide,
                    Rect = new[] { x, y, width, height },
                });
            }
            return positions;
        }

        private static double[] ShiftValues(double limit, double step)
        {
            double reach = Math.Min(limit, 0.18);
            double start = -reach;
            double stop = reach + step / 2.0;
            int count = (int)Math.Ceiling((stop - start) / step - 1e-12);
            if (count < 0) count = 0;
            var rawValues = new List<double>();
            for (int i = 0; i < count; i++) rawValues.Add(start + i * step);
            rawValues.Add(0.0);
            rawValues.Add(reach);
            rawValues.Add(-reach);
            var rounded = rawValues.Select(v => Round6(v)).ToList();
            rounded.Sort();
            var result = new List<double>();
            foreach (double value in rounded)
            {
                if (result.Count == 0 || value != result[result.Count - 1]) result.Add(value);
            }
            return result.ToArray();
        }

        private static double Round6(double value)
        {
            double r = Math.Round(value, 6, MidpointRounding.ToEven);
            return r == 0.0 ? 0.0 : r;
        }

        private static string CornerLabel(double[] rect, double[] frame)
        {
            char horizontal = rect[0] + rect[2] / 2.0 >= frame[0] + frame[2] / 2.0 ? 'R' : 'L';
            char vertical = rect[1] + rect[3] / 2.0 >= frame[1] + frame[3] / 2.0 ? 'T' : 'B';
            return (vertical == 'T' ? "T" : "B") + (horizontal == 'R' ? "R" : "L");
        }

        private static double[] ValidateFrame(double[] frame)
        {
            if (frame == null || frame.Length != 4 || frame.Any(v => !double.IsFinite(v)))
                throw new LayoutInputException("frame_rect must be 4 finite numbers (x, y, width, height)");
            if (frame[2] <= 0 || frame[3] <= 0)
                throw new LayoutInputException("frame_rect width and height must be positive");
            return frame;
        }

        private static double[] ValidateSize(string name, double[] size, double[] fallback)
        {
            if (size == null) size = fallback;
            if (size == null || size.Length != 2 || !double.IsFinite(size[0]) || !double.IsFinite(size[1]) ||
                size[0] <= 0 || size[1] <= 0)
                throw new LayoutInputException(name + "_size must be two positive finite numbers");
            return new[] { size[0], size[1] };
        }

        private static LayoutResult OptimizeJournalLayout(List<List<Pt>> inputRings, double[] frameRect,
            LayoutOptions options, int gridSize)
        {
            double[] frame = ValidateFrame(frameRect);
            double margin = options != null && options.Margin.HasValue ? options.Margin.Value : 6.0;
            if (!double.IsFinite(margin) || margin < 0.0)
                throw new LayoutInputException("margin must be a finite number >= 0");
            double pad = options != null && options.Pad.HasValue ? options.Pad.Value : 1.08;
            if (!double.IsFinite(pad) || pad < 1.0)
                throw new LayoutInputException("pad must be a finite number >= 1.0");
            if (gridSize < 2 || gridSize > 2048)
                throw new LayoutInputException("grid_size must be an integer in 2..2048");

            double[] locatorSize = ValidateSize("locator", options?.LocatorSize, new[] { 68.0, 58.0 });
            double[] legendSize = ValidateSize("legend", options?.LegendSize, new[] { 68.0, 72.0 });
            double[] scalebarSize = ValidateSize("scalebar", options?.ScalebarSize, new[] { 72.0, 16.0 });
            double[] northSize = ValidateSize("north_arrow", options?.NorthArrowSize, new[] { 12.0, 22.0 });
            double[][] sizes = { locatorSize, legendSize, scalebarSize, northSize };

            List<List<Pt>> rings = NormalizeRings(inputRings);
            GeometryData geometry = Geometry(rings);
            double[] mbr = geometry.Mbr;
            double width = mbr[2] - mbr[0], height = mbr[3] - mbr[1];
            double aspect = width / height;

            List<AnchorPosition>[] positions = new List<AnchorPosition>[4];
            for (int e = 0; e < 4; e++)
                positions[e] = AnchorPositions(ELEMENTS[e], sizes[e], frame, margin);
            int[] counts = { positions[0].Count, positions[1].Count, positions[2].Count, positions[3].Count };

            bool PairLegal(AnchorPosition a, AnchorPosition b, double gap)
            {
                bool apartX = a.Rect[0] + a.Rect[2] + gap <= b.Rect[0] + EPS ||
                              b.Rect[0] + b.Rect[2] + gap <= a.Rect[0] + EPS;
                bool apartY = a.Rect[1] + a.Rect[3] + gap <= b.Rect[1] + EPS ||
                              b.Rect[1] + b.Rect[3] + gap <= a.Rect[1] + EPS;
                return apartX || apartY;
            }
            const double GAP = 2.0;
            var p01 = new bool[counts[0], counts[1]];
            var p02 = new bool[counts[0], counts[2]];
            var p03 = new bool[counts[0], counts[3]];
            var p12 = new bool[counts[1], counts[2]];
            var p13 = new bool[counts[1], counts[3]];
            var p23 = new bool[counts[2], counts[3]];
            for (int a = 0; a < counts[0]; a++)
            {
                for (int b = 0; b < counts[1]; b++) p01[a, b] = PairLegal(positions[0][a], positions[1][b], GAP);
                for (int b = 0; b < counts[2]; b++) p02[a, b] = PairLegal(positions[0][a], positions[2][b], GAP);
                for (int b = 0; b < counts[3]; b++) p03[a, b] = PairLegal(positions[0][a], positions[3][b], GAP);
            }
            for (int a = 0; a < counts[1]; a++)
            {
                for (int b = 0; b < counts[2]; b++) p12[a, b] = PairLegal(positions[1][a], positions[2][b], GAP);
                for (int b = 0; b < counts[3]; b++) p13[a, b] = PairLegal(positions[1][a], positions[3][b], GAP);
            }
            for (int a = 0; a < counts[2]; a++)
                for (int b = 0; b < counts[3]; b++) p23[a, b] = PairLegal(positions[2][a], positions[3][b], GAP);

            var pref = new double[4][];
            for (int e = 0; e < 4; e++)
            {
                pref[e] = new double[positions[e].Count];
                for (int a = 0; a < positions[e].Count; a++)
                    pref[e][a] = Preference(ELEMENTS[e], positions[e][a].XSide, positions[e][a].YSide);
            }
            var adjacency = new double[counts[1], counts[0]];
            for (int li = 0; li < counts[1]; li++)
                for (int loc = 0; loc < counts[0]; loc++)
                    adjacency[li, loc] = AdjacencyPenalty(positions[1][li].XSide, positions[0][loc].XSide);

            int[] baseline = new int[4];
            for (int e = 0; e < 4; e++)
            {
                string wanted = BASELINE_LAYOUT[ELEMENTS[e]];
                baseline[e] = -1;
                for (int a = 0; a < positions[e].Count; a++)
                {
                    if (positions[e][a].Anchor == wanted) { baseline[e] = a; break; }
                }
                if (baseline[e] < 0)
                    throw new LayoutInputException("baseline anchor " + wanted + " is not available");
            }

            var combos = new List<int[]>();
            var penalties = new List<double>();
            for (int i0 = 0; i0 < counts[0]; i0++)
            {
                for (int i1 = 0; i1 < counts[1]; i1++)
                {
                    if (!p01[i0, i1]) continue;
                    for (int i2 = 0; i2 < counts[2]; i2++)
                    {
                        if (!p02[i0, i2] || !p12[i1, i2]) continue;
                        for (int i3 = 0; i3 < counts[3]; i3++)
                        {
                            if (!p03[i0, i3] || !p13[i1, i3] || !p23[i2, i3]) continue;
                            double penalty = pref[0][i0] + pref[1][i1] + pref[2][i2] + pref[3][i3] +
                                             adjacency[i1, i0];
                            if (i0 == baseline[0] && i1 == baseline[1] && i2 == baseline[2] && i3 == baseline[3])
                                penalty += -0.6;
                            combos.Add(new[] { i0, i1, i2, i3 });
                            penalties.Add(penalty);
                        }
                    }
                }
            }
            if (combos.Count == 0)
                throw new LayoutInputException("no collision-free arrangement fits into frame_rect " +
                                                FormatNumberTuple(frame) + " with margin " +
                                                margin.ToString("F1", CultureInfo.InvariantCulture) + " mm");

            int[][][] maskCells = new int[4][][];
            for (int e = 0; e < 4; e++)
            {
                maskCells[e] = new int[positions[e].Count][];
                for (int a = 0; a < positions[e].Count; a++)
                    maskCells[e][a] = RectMaskCells(positions[e][a].Rect, frame, gridSize).ToArray();
            }

            ShiftLimits(mbr, frame, pad, 0.02, out double limitX, out double limitY);

            (double[][] totals, double[] occupied) Score(List<(double dx, double dy)> shiftList)
            {
                int shiftCount = shiftList.Count;
                var totals = new double[shiftCount][];
                var occupied = new double[shiftCount];
                for (int si = 0; si < shiftCount; si++)
                {
                    var shift = shiftList[si];
                    double[] extent = ComputeDataExtent(mbr, frame, pad, shift.dx, shift.dy);
                    bool[] grid = Rasterize(geometry, extent, gridSize);
                    int occupiedCells = 0;
                    for (int i = 0; i < grid.Length; i++) if (grid[i]) occupiedCells++;
                    occupied[si] = Math.Max(occupiedCells, 1.0);
                    var anchorCounts = new int[4][];
                    for (int e = 0; e < 4; e++)
                    {
                        anchorCounts[e] = new int[positions[e].Count];
                        for (int a = 0; a < positions[e].Count; a++)
                        {
                            int count = 0;
                            int[] cells = maskCells[e][a];
                            for (int k = 0; k < cells.Length; k++) if (grid[cells[k]]) count++;
                            anchorCounts[e][a] = count;
                        }
                    }
                    var row = new double[combos.Count];
                    for (int ci = 0; ci < combos.Count; ci++)
                    {
                        int[] combo = combos[ci];
                        row[ci] = anchorCounts[0][combo[0]] + anchorCounts[1][combo[1]] +
                                  anchorCounts[2][combo[2]] + anchorCounts[3][combo[3]];
                    }
                    totals[si] = row;
                }
                return (totals, occupied);
            }

            (int shiftIndex, int comboIndex) BestOf(List<(double dx, double dy)> shiftList,
                double[][] totals, double[] occupied, double? baselineRatio)
            {
                double bestBucket = double.PositiveInfinity;
                for (int si = 0; si < shiftList.Count; si++)
                {
                    double occ = occupied[si];
                    double tolerance = Math.Max(0.002, 1.0 / occ);
                    for (int ci = 0; ci < combos.Count; ci++)
                    {
                        double ratio = totals[si][ci] / occ;
                        double bucket = Math.Floor(ratio / tolerance);
                        if (baselineRatio.HasValue && ratio > baselineRatio.Value + 1e-12) bucket = double.PositiveInfinity;
                        if (bucket < bestBucket) bestBucket = bucket;
                    }
                }
                int bestShift = -1, bestCombo = -1;
                double bestKey = double.PositiveInfinity;
                for (int si = 0; si < shiftList.Count; si++)
                {
                    double occ = occupied[si];
                    double tolerance = Math.Max(0.002, 1.0 / occ);
                    for (int ci = 0; ci < combos.Count; ci++)
                    {
                        double ratio = totals[si][ci] / occ;
                        double bucket = Math.Floor(ratio / tolerance);
                        if (baselineRatio.HasValue && ratio > baselineRatio.Value + 1e-12) bucket = double.PositiveInfinity;
                        if (bucket != bestBucket) continue;
                        double key = penalties[ci] + 2.0 * (Math.Abs(shiftList[si].dx) + Math.Abs(shiftList[si].dy));
                        if (bestShift < 0 || key < bestKey)
                        {
                            bestKey = key;
                            bestShift = si;
                            bestCombo = ci;
                        }
                    }
                }
                if (bestShift < 0) throw new LayoutInputException("no legal layout candidate");
                return (bestShift, bestCombo);
            }

            bool templateLegal = false;
            int templateIndex = -1;
            for (int ci = 0; ci < combos.Count; ci++)
            {
                int[] combo = combos[ci];
                if (combo[0] == baseline[0] && combo[1] == baseline[1] && combo[2] == baseline[2] && combo[3] == baseline[3])
                {
                    templateLegal = true;
                    templateIndex = ci;
                    break;
                }
            }
            var baselineRects = new Dictionary<string, double[]>();
            for (int e = 0; e < 4; e++)
                baselineRects[ELEMENTS[e]] = positions[e][baseline[e]].Rect;

            double[] shiftX = ShiftValues(limitX, 2 * 0.045);
            double[] shiftY = ShiftValues(limitY, 2 * 0.045);
            var shifts = new List<(double dx, double dy)>();
            foreach (double dy in shiftY)
                foreach (double dx in shiftX)
                    shifts.Add((dx, dy));

            (double[][] totals, double[] occupied) = Score(shifts);
            int zeroShift = -1;
            for (int i = 0; i < shifts.Count; i++)
            {
                if (shifts[i].dx == 0.0 && shifts[i].dy == 0.0) { zeroShift = i; break; }
            }
            double baselineRatio;
            if (templateLegal)
            {
                baselineRatio = totals[zeroShift][templateIndex] / occupied[zeroShift];
            }
            else
            {
                double[] dummyExtent = null;
                OverlapResult baseOverlap = EvaluateOverlap(rings, frame, baselineRects, dummyExtent, gridSize);
                baselineRatio = baseOverlap.OverlapRatio;
            }
            double? eligibleRatio = templateLegal ? baselineRatio : (double?)null;
            var coarse = BestOf(shifts, totals, occupied, eligibleRatio);
            double centreX = shifts[coarse.shiftIndex].dx;
            double centreY = shifts[coarse.shiftIndex].dy;

            var existing = new HashSet<(double, double)>();
            foreach (var s in shifts) existing.Add((s.dx, s.dy));
            var refinement = new List<(double dx, double dy)>();
            for (int stepX = -1; stepX <= 1; stepX++)
            {
                for (int stepY = -1; stepY <= 1; stepY++)
                {
                    double px = Round6(Math.Min(Math.Max(centreX + stepX * 0.045, -limitX), limitX));
                    double py = Round6(Math.Min(Math.Max(centreY + stepY * 0.045, -limitY), limitY));
                    if (existing.Contains((px, py))) continue;
                    existing.Add((px, py));
                    refinement.Add((px, py));
                }
            }
            refinement.Sort((a, b) =>
            {
                int c = a.dx.CompareTo(b.dx);
                return c != 0 ? c : a.dy.CompareTo(b.dy);
            });
            if (refinement.Count > 0)
            {
                var more = Score(refinement);
                shifts.AddRange(refinement);
                var newTotals = new double[totals.Length + more.totals.Length][];
                Array.Copy(totals, newTotals, totals.Length);
                Array.Copy(more.totals, 0, newTotals, totals.Length, more.totals.Length);
                totals = newTotals;
                var newOccupied = new double[occupied.Length + more.occupied.Length];
                Array.Copy(occupied, newOccupied, occupied.Length);
                Array.Copy(more.occupied, 0, newOccupied, occupied.Length, more.occupied.Length);
                occupied = newOccupied;
            }
            var best = BestOf(shifts, totals, occupied, eligibleRatio);
            double dxFinal = shifts[best.shiftIndex].dx;
            double dyFinal = shifts[best.shiftIndex].dy;
            if (dxFinal == 0.0) dxFinal = 0.0;
            if (dyFinal == 0.0) dyFinal = 0.0;
            int[] chosen = combos[best.comboIndex];
            double totalChosen = totals[best.shiftIndex][best.comboIndex];
            double[] dataExtent = ComputeDataExtent(mbr, frame, pad, dxFinal, dyFinal);

            var placements = new Dictionary<string, Placement>();
            for (int e = 0; e < 4; e++)
            {
                AnchorPosition p = positions[e][chosen[e]];
                placements[ELEMENTS[e]] = new Placement
                {
                    Corner = CornerLabel(p.Rect, frame),
                    Rect = (double[])p.Rect.Clone(),
                    Anchor = p.Anchor,
                };
            }
            var baselinePlacements = new Dictionary<string, Placement>();
            for (int e = 0; e < 4; e++)
            {
                string anchor = BASELINE_LAYOUT[ELEMENTS[e]];
                baselinePlacements[ELEMENTS[e]] = new Placement
                {
                    Corner = anchor,
                    Rect = (double[])baselineRects[ELEMENTS[e]].Clone(),
                    Anchor = anchor,
                };
            }
            double overlapRatio = totalChosen / occupied[best.shiftIndex];
            double baselineOverlap = baselineRatio;
            double reduction = Math.Max(0.0, baselineOverlap - overlapRatio);
            AnalysisData analysis = AnalyzeGeometry(rings, frame, gridSize);
            double fillRatio = Math.Max(width / (dataExtent[2] - dataExtent[0]),
                                        height / (dataExtent[3] - dataExtent[1]));
            fillRatio = Math.Min(1.0, Math.Max(0.0, fillRatio));
            double[] pageMm =
            {
                Math.Max(420.0, frame[0] + frame[2]),
                Math.Max(297.0, frame[1] + frame[3]),
            };
            return new LayoutResult
            {
                GeometryType = analysis.GeometryType,
                AspectRatio = aspect,
                ShiftRatio = new[] { dxFinal, dyFinal },
                DataExtent = dataExtent,
                Placements = placements,
                BaselinePlacements = baselinePlacements,
                OverlapRatio = overlapRatio,
                BaselineOverlapRatio = baselineOverlap,
                OverlapReduction = reduction,
                RelativeReductionPct = baselineOverlap > 0 ? reduction / baselineOverlap * 100.0 : 0.0,
                FillRatio = fillRatio,
                CandidatesEvaluated = totals.Length * combos.Count,
                PageMm = pageMm,
                Analysis = analysis,
                BaselineIsLegal = templateLegal,
                ShiftLimits = new[] { limitX, limitY },
            };
        }

        // ---------------------------------------------------------- sample regions --------

        private const double SAMPLE_ORIGIN_X = 360000.0;
        private const double SAMPLE_ORIGIN_Y = 4250000.0;
        private const double SAMPLE_SIZE = 300000.0;

        private static List<Pt> RingWithOrigin(double[][] points)
        {
            var ring = new List<Pt>(points.Length);
            foreach (double[] p in points) ring.Add(new Pt(p[0] + SAMPLE_ORIGIN_X, p[1] + SAMPLE_ORIGIN_Y));
            return ring;
        }

        private static List<Pt> Blob(double centreX, double centreY, double radiusX, double radiusY,
            double wobble = 0.16, int count = 72, double phase = 0.6)
        {
            var points = new double[count][];
            for (int i = 0; i < count; i++)
            {
                double angle = 2.0 * Math.PI * i / count;
                double radius = 1.0 + wobble * Math.Sin(3.0 * angle + phase) +
                                0.08 * Math.Cos(5.0 * angle + phase + 0.5);
                points[i] = new[]
                {
                    centreX + radiusX * radius * Math.Cos(angle),
                    centreY + radiusY * radius * Math.Sin(angle),
                };
            }
            return RingWithOrigin(points);
        }

        private static double[] Gradient(double[] a)
        {
            int n = a.Length;
            var g = new double[n];
            g[0] = a[1] - a[0];
            for (int i = 1; i < n - 1; i++) g[i] = (a[i + 1] - a[i - 1]) / 2.0;
            g[n - 1] = a[n - 1] - a[n - 2];
            return g;
        }

        private static List<Pt> Band(double[] centreX, double[] centreY, double[] halfWidth)
        {
            int n = centreX.Length;
            double[] gx = Gradient(centreX);
            double[] gy = Gradient(centreY);
            var points = new double[2 * n][];
            for (int i = 0; i < n; i++)
            {
                double norm = Math.Sqrt(gx[i] * gx[i] + gy[i] * gy[i]);
                double tx = gx[i] / norm, ty = gy[i] / norm;
                double nx = -ty, ny = tx;
                double h = halfWidth[i];
                points[i] = new[] { centreX[i] + nx * h, centreY[i] + ny * h };
                points[2 * n - 1 - i] = new[] { centreX[i] - nx * h, centreY[i] - ny * h };
            }
            return RingWithOrigin(points);
        }

        private static List<List<Pt>> SampleRegionPolygons(string kind)
        {
            string lowered = kind.Trim().ToLowerInvariant();
            if (!GEOMETRY_TYPES.Contains(lowered))
                throw new LayoutInputException("kind must be one of " + string.Join(", ", GEOMETRY_TYPES) + ", got '" + kind + "'");
            double size = SAMPLE_SIZE;
            if (lowered == "compact")
            {
                return new List<List<Pt>> { Blob(0.0, 0.0, 1.55 * size, 1.20 * size, wobble: 0.12, count: 72) };
            }
            if (lowered == "wide")
            {
                var t = new double[48];
                for (int i = 0; i < 48; i++) t[i] = i / 47.0;
                var centreX = new double[48];
                var centreY = new double[48];
                var halfWidth = new double[48];
                for (int i = 0; i < 48; i++)
                {
                    centreX[i] = size * (t[i] + 0.5);
                    centreY[i] = size * (0.10 * Math.Sin(Math.PI * t[i]) - 0.05 * t[i]) + 0.5 * size;
                    halfWidth[i] = size * (0.13 + 0.03 * Math.Sin(2.0 * Math.PI * t[i] + 0.4));
                }
                return new List<List<Pt>> { Band(centreX, centreY, halfWidth) };
            }
            if (lowered == "tall")
            {
                var t = new double[52];
                for (int i = 0; i < 52; i++) t[i] = i / 51.0;
                var centreX = new double[52];
                var centreY = new double[52];
                var halfWidth = new double[52];
                for (int i = 0; i < 52; i++)
                {
                    centreX[i] = size * (0.10 * Math.Sin(3.0 * Math.PI * t[i] + 0.3) + 0.05 * (t[i] - 0.5)) + 0.5 * size;
                    centreY[i] = size * t[i];
                    halfWidth[i] = size * (0.14 + 0.05 * t[i] + 0.03 * Math.Cos(3.0 * Math.PI * t[i]));
                }
                return new List<List<Pt>> { Band(centreX, centreY, halfWidth) };
            }
            if (lowered == "diagonal")
            {
                var t = new double[60];
                for (int i = 0; i < 60; i++) t[i] = i / 59.0;
                double bandHeight = size / 1.45;
                var centreX = new double[60];
                var centreY = new double[60];
                var halfWidth = new double[60];
                for (int i = 0; i < 60; i++)
                {
                    centreX[i] = size * (t[i] + 0.06 * Math.Sin(3.0 * Math.PI * t[i])) + 0.5 * size;
                    centreY[i] = bandHeight * (1.0 - t[i] + 0.05 * Math.Sin(2.0 * Math.PI * t[i])) + 0.5 * size;
                    double d1 = (t[i] - 0.85) / 0.12;
                    double d2 = (t[i] - 0.08) / 0.10;
                    double s5 = Math.Sin(5.0 * Math.PI * t[i]);
                    halfWidth[i] = size * (0.035 + 0.05 * Math.Exp(-d1 * d1) + 0.035 * Math.Exp(-d2 * d2) + 0.012 * s5 * s5);
                }
                return new List<List<Pt>> { Band(centreX, centreY, halfWidth) };
            }
            // multi_part: a main island and eight islets
            var rings = new List<List<Pt>>
            {
                Blob(0.38 * size, 0.50 * size, 0.30 * size, 0.25 * size, wobble: 0.10, count: 64, phase: 1.4),
            };
            (double cx, double cy, double radius)[] islets =
            {
                (1.05, 0.74, 0.085), (1.23, 0.62, 0.050), (1.15, 0.40, 0.060),
                (0.95, 0.24, 0.040), (1.31, 0.86, 0.035), (1.39, 0.55, 0.030),
                (1.20, 0.14, 0.045), (0.80, 0.11, 0.030),
            };
            foreach (var islet in islets)
            {
                rings.Add(Blob(islet.cx * size, islet.cy * size, islet.radius * size, 0.8 * islet.radius * size,
                    wobble: 0.18, count: 28, phase: islet.cx * 3.0));
            }
            return rings;
        }

        // ============================================================= water context =======

        private const double OCEAN_THRESHOLD = 0.015;
        private const double INLAND_WATER_THRESHOLD = 0.05;
        private const string WORLD_OCEAN_BASE_URL =
            "https://services.arcgisonline.com/arcgis/rest/services/Ocean/World_Ocean_Base/MapServer";
        private const string WORLD_HILLSHADE_URL =
            "https://services.arcgisonline.com/arcgis/rest/services/Elevation/World_Hillshade/MapServer";
        private const string WORLD_TOPO_URL =
            "https://services.arcgisonline.com/arcgis/rest/services/World_Topo_Map/MapServer";

        private static readonly Lazy<JsonObject> WaterIndexDoc =
            new Lazy<JsonObject>(() => GeoCartoAssets.LoadObject("china-water-context.json"));

        private static JsonNode BuildWaterContext(Spec spec, JsonObject layout)
        {
            double[] bbox = spec.BboxWgs84;
            if (bbox == null && layout != null)
            {
                JsonObject extent = layout["extent"] as JsonObject;
                if (extent != null && !IsNil(extent["wgs84"]))
                    bbox = ReadNumberArray(extent["wgs84"]);
            }
            if (bbox == null && spec.DataPath != null)
            {
                // bbox_wgs84_from_raster needs GDAL; without it the Python module also returns None
                // (whereas with GDAL available it would read the raster footprint).
                bbox = null;
            }
            if (bbox == null) return null;
            return AnalyzeWaterContext(bbox, spec.LandcoverSystem);
        }

        private static double BboxIntersectionArea(double[] a, double[] b)
        {
            double ix0 = Math.Max(a[0], b[0]);
            double iy0 = Math.Max(a[1], b[1]);
            double ix1 = Math.Min(a[2], b[2]);
            double iy1 = Math.Min(a[3], b[3]);
            if (ix1 <= ix0 || iy1 <= iy0) return 0.0;
            return (ix1 - ix0) * (iy1 - iy0);
        }

        private static bool[] WaterRasterizeRings(JsonArray rings, double[] bbox, int gridSize)
        {
            double minLon = bbox[0], minLat = bbox[1], maxLon = bbox[2], maxLat = bbox[3];
            double width = maxLon - minLon, height = maxLat - minLat;
            var xs = new double[gridSize];
            var ys = new double[gridSize];
            for (int i = 0; i < gridSize; i++)
            {
                xs[i] = minLon + (i + 0.5) * width / gridSize;
                ys[i] = minLat + (i + 0.5) * height / gridSize;
            }
            var mask = new bool[gridSize * gridSize];
            if (rings == null) return mask;
            foreach (JsonNode ringNode in rings)
            {
                if (ringNode is not JsonArray ring || ring.Count < 4) continue;
                var rx = new double[ring.Count];
                var ry = new double[ring.Count];
                bool valid = true;
                for (int i = 0; i < ring.Count; i++)
                {
                    if (ring[i] is not JsonArray point || point.Count < 2 ||
                        !TryNumber(point[0], out rx[i]) || !TryNumber(point[1], out ry[i]))
                    {
                        valid = false;
                        break;
                    }
                }
                if (!valid) continue;
                double rxMin = rx.Min(), rxMax = rx.Max(), ryMin = ry.Min(), ryMax = ry.Max();
                if (rxMax < minLon || rxMin > maxLon || ryMax < minLat || ryMin > maxLat) continue;
                int edgeCount = rx.Length - 1;
                for (int row = 0; row < gridSize; row++)
                {
                    double y = ys[row];
                    var crossings = new List<double>();
                    for (int e = 0; e < edgeCount; e++)
                    {
                        double x0 = rx[e], y0 = ry[e], x1 = rx[e + 1], y1 = ry[e + 1];
                        bool straddle = (y0 <= y && y1 > y) || (y1 <= y && y0 > y);
                        if (!straddle) continue;
                        crossings.Add(x0 + (y - y0) * (x1 - x0) / (y1 - y0));
                    }
                    if (crossings.Count < 2) continue;
                    crossings.Sort();
                    int pointer = 0;
                    for (int col = 0; col < gridSize; col++)
                    {
                        while (pointer < crossings.Count && crossings[pointer] <= xs[col]) pointer++;
                        if ((pointer & 1) == 1) mask[row * gridSize + col] = true;
                    }
                }
            }
            return mask;
        }

        private static JsonNode AnalyzeWaterContext(double[] bbox, string landcoverSystem)
        {
            if (bbox == null || bbox.Length != 4 || bbox.Any(v => !double.IsFinite(v)) ||
                !(-180.0 <= bbox[0] && bbox[0] < bbox[2] && bbox[2] <= 180.0 &&
                  -90.0 <= bbox[1] && bbox[1] < bbox[3] && bbox[3] <= 90.0))
                throw new RenderConfigException("bbox_wgs84 must be four finite numbers [min_lon, min_lat, max_lon, max_lat]");

            JsonObject doc = WaterIndexDoc.Value;
            double[] coverage = doc["coverage_bbox"] != null
                ? ReadNumberArray(doc["coverage_bbox"]) : new[] { 70.0, 14.0, 140.0, 56.0 };
            if (coverage.Length != 4) coverage = new[] { 70.0, 14.0, 140.0, 56.0 };
            double bboxArea = (bbox[2] - bbox[0]) * (bbox[3] - bbox[1]);
            bool inCoverage = BboxIntersectionArea(bbox, coverage) > 0.0;
            double landRatio, oceanRatio;
            if (inCoverage)
            {
                bool[] landMask = WaterRasterizeRings(doc["land_rings"] as JsonArray, bbox, 96);
                int landCount = 0;
                for (int i = 0; i < landMask.Length; i++) if (landMask[i]) landCount++;
                landRatio = (double)landCount / landMask.Length;
                oceanRatio = Math.Max(0.0, Math.Min(1.0, 1.0 - landRatio));
            }
            else
            {
                landRatio = 1.0;
                oceanRatio = 0.0;
            }

            var seaHits = new List<(double area, string zh, string en)>();
            if (oceanRatio >= OCEAN_THRESHOLD)
            {
                if (doc["seas"] is JsonArray seas)
                {
                    foreach (JsonNode seaNode in seas)
                    {
                        if (seaNode is not JsonObject sea) continue;
                        if (sea["bbox"] is JsonArray sb && sb.Count == 4 && sb.All(IsNumberNode))
                        {
                            double[] sbValues = { NumAt(sb, 0), NumAt(sb, 1), NumAt(sb, 2), NumAt(sb, 3) };
                            double area = BboxIntersectionArea(bbox, sbValues);
                            if (area > 0.0)
                                seaHits.Add((area, StringAt(sea, "name_zh") ?? "", StringAt(sea, "name_en") ?? ""));
                        }
                    }
                }
                seaHits = seaHits.OrderByDescending(item => item.area).ToList();
            }
            var seaNames = seaHits.Where(h => !string.IsNullOrEmpty(h.zh)).Select(h => h.zh).ToList();
            var seaNamesEn = seaHits.Where(h => !string.IsNullOrEmpty(h.en)).Select(h => h.en).ToList();

            double lakeArea = 0.0;
            var lakeNames = new List<string>();
            if (doc["major_lakes"] is JsonArray lakes)
            {
                foreach (JsonNode lakeNode in lakes)
                {
                    if (lakeNode is not JsonObject lake) continue;
                    if (lake["bbox"] is JsonArray lb && lb.Count == 4 && lb.All(IsNumberNode))
                    {
                        double[] lbValues = { NumAt(lb, 0), NumAt(lb, 1), NumAt(lb, 2), NumAt(lb, 3) };
                        double area = BboxIntersectionArea(bbox, lbValues);
                        if (area > 0.0)
                        {
                            lakeArea += area;
                            lakeNames.Add(StringAt(lake, "name_zh") ?? "");
                        }
                    }
                }
            }
            double lakeRatio = bboxArea > 0 ? Math.Min(1.0, lakeArea / bboxArea) : 0.0;
            double rasterRatio = 0.0; // raster water share needs GDAL; unavailable in pure C#
            double inlandWaterRatio = Math.Round(Math.Max(lakeRatio, rasterRatio), 4, MidpointRounding.ToEven);

            string sceneType;
            bool isCoastal;
            string summary;
            if (oceanRatio >= OCEAN_THRESHOLD)
            {
                sceneType = "coastal_ocean";
                isCoastal = true;
                string seaText = seaNames.Count > 0 ? "（邻近" + string.Join("、", seaNames.Take(2)) + "）" : "";
                summary = string.Format(CultureInfo.InvariantCulture,
                    "检测到沿海/海域占视口 {0:F1}%{1}，自动切换海陆双层浮雕底图（World Ocean Base + Hillshade）。",
                    oceanRatio * 100.0, seaText);
            }
            else if (inlandWaterRatio >= INLAND_WATER_THRESHOLD)
            {
                sceneType = "inland_water_rich";
                isCoastal = false;
                string lakeText = lakeNames.Count > 0 ? "（含" + string.Join("、", lakeNames.Take(2)) + "）" : "";
                summary = string.Format(CultureInfo.InvariantCulture,
                    "检测到大型内陆水体占 {0:F1}%{1}，自动启用水系凸显 + 山体阴影底图栈。",
                    inlandWaterRatio * 100.0, lakeText);
            }
            else
            {
                sceneType = "inland_terrestrial";
                isCoastal = false;
                summary = string.Format(CultureInfo.InvariantCulture,
                    "判定为内陆陆地场景（海域占比 {0:F1}%），自动使用清爽浅灰山体阴影底图。",
                    oceanRatio * 100.0);
            }

            JsonArray basemaps = RecommendBasemaps(sceneType);
            var exclude = new JsonArray();
            foreach (JsonNode bm in basemaps)
                exclude.Add(StringAt(bm as JsonObject, "name"));

            return new JsonObject
            {
                ["bbox_wgs84"] = NumArray(bbox),
                ["in_coverage"] = inCoverage,
                ["scene_type"] = sceneType,
                ["is_coastal"] = isCoastal,
                ["ocean_ratio"] = Math.Round(oceanRatio, 4, MidpointRounding.ToEven),
                ["land_ratio"] = Math.Round(landRatio, 4, MidpointRounding.ToEven),
                ["inland_water_ratio"] = inlandWaterRatio,
                ["sea_names"] = StringArray(seaNames.ToArray()),
                ["sea_names_en"] = StringArray(seaNamesEn.ToArray()),
                ["lake_names"] = StringArray(lakeNames.ToArray()),
                ["recommended_basemaps"] = basemaps,
                ["legend_exclude_layers"] = exclude,
                ["summary"] = summary,
            };
        }

        private static JsonArray RecommendBasemaps(string sceneType)
        {
            var basemaps = new JsonArray();
            if (sceneType == "coastal_ocean")
            {
                basemaps.Add(Basemap("World Ocean Base", "ocean_bathymetry", WORLD_OCEAN_BASE_URL, 0.0, "normal"));
                basemaps.Add(Basemap("World Hillshade", "land_relief", WORLD_HILLSHADE_URL, 48.0, "multiply"));
            }
            else if (sceneType == "inland_water_rich")
            {
                basemaps.Add(Basemap("World Topographic Map", "inland_hydro", WORLD_TOPO_URL, 28.0, "normal"));
                basemaps.Add(Basemap("World Hillshade", "land_relief", WORLD_HILLSHADE_URL, 35.0, "multiply"));
            }
            else
            {
                basemaps.Add(Basemap("World Hillshade", "land_relief", WORLD_HILLSHADE_URL, 15.0, "normal"));
            }
            return basemaps;
        }

        private static JsonObject Basemap(string name, string role, string url, double transparency, string blendMode)
        {
            return new JsonObject
            {
                ["name"] = name,
                ["role"] = role,
                ["url"] = url,
                ["transparency"] = transparency,
                ["blend_mode"] = blendMode,
            };
        }

        // =================================================================== JSON utils =====

        private static bool IsNil(JsonNode node) => node == null || node.GetValueKind() == JsonValueKind.Null;

        private static JsonNode GetNode(JsonObject obj, string key)
        {
            if (obj == null) return null;
            return obj.TryGetPropertyValue(key, out JsonNode node) ? node : null;
        }

        private static bool IsNumberNode(JsonNode node) => TryNumber(node, out _);

        private static bool TryNumber(JsonNode node, out double value)
        {
            value = 0.0;
            if (node == null || node.GetValueKind() != JsonValueKind.Number) return false;
            string text = node.ToJsonString();
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return false;
            return double.IsFinite(value);
        }

        private static bool TryStrictInt(JsonNode node, out long value)
        {
            value = 0;
            if (node == null || node.GetValueKind() != JsonValueKind.Number) return false;
            string text = node.ToJsonString();
            if (text.IndexOf('.') >= 0 || text.IndexOf('e') >= 0 || text.IndexOf('E') >= 0) return false;
            return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
        }

        private static string TextOf(JsonNode node)
        {
            if (node == null || node.GetValueKind() != JsonValueKind.String) return null;
            if (node is JsonValue value && value.TryGetValue<string>(out string text)) return text;
            return null;
        }

        private static bool IsNonEmptyText(JsonNode node)
        {
            string text = TextOf(node);
            return text != null && text.Trim().Length > 0;
        }

        private static string RequiredText(JsonObject obj, string key)
        {
            JsonNode node = GetNode(obj, key);
            if (!IsNonEmptyText(node))
                throw new RenderConfigException(key + " must be a non-empty string");
            return TextOf(node).Trim();
        }

        private static bool Switch(JsonNode node, string name)
        {
            if (node == null || (node.GetValueKind() != JsonValueKind.True && node.GetValueKind() != JsonValueKind.False))
                throw new RenderConfigException(name + " must be a boolean, got " + DescribeNode(node));
            return node.GetValueKind() == JsonValueKind.True;
        }

        private static double NumAt(JsonArray arr, int index)
        {
            TryNumber(arr[index], out double value);
            return value;
        }

        private static bool BoolAt(JsonObject obj, string key)
        {
            JsonNode node = obj[key];
            return node != null && node.GetValueKind() == JsonValueKind.True;
        }

        private static string StringAt(JsonObject obj, string key)
        {
            if (obj == null) return null;
            return TextOf(obj[key]);
        }

        private static JsonNode CloneNode(JsonNode node)
        {
            return node == null ? null : JsonNode.Parse(node.ToJsonString());
        }

        private static JsonArray NumArray(double[] values)
        {
            var arr = new JsonArray();
            foreach (double value in values) arr.Add(JsonValue.Create(value));
            return arr;
        }

        private static JsonArray IntArray(int[] values)
        {
            var arr = new JsonArray();
            foreach (int value in values) arr.Add(JsonValue.Create(value));
            return arr;
        }

        private static JsonArray ColorArray(int[][] colors)
        {
            var arr = new JsonArray();
            foreach (int[] color in colors) arr.Add(IntArray(color));
            return arr;
        }

        private static JsonArray StringArray(string[] values)
        {
            var arr = new JsonArray();
            foreach (string value in values) arr.Add(value == null ? null : JsonValue.Create(value));
            return arr;
        }

        private static JsonArray DoubleArrayNode(double[] values) => NumArray(values);

        private static double[] ReadNumberArray(JsonNode node)
        {
            if (node is not JsonArray arr) return new double[0];
            var values = new double[arr.Count];
            for (int i = 0; i < arr.Count; i++)
            {
                if (!TryNumber(arr[i], out values[i]))
                    throw new InvalidOperationException("expected an array of numbers");
            }
            return values;
        }

        private static string DescribeNode(JsonNode node)
        {
            if (node == null) return "None";
            switch (node.GetValueKind())
            {
                case JsonValueKind.True: return "True";
                case JsonValueKind.False: return "False";
                case JsonValueKind.Null: return "None";
                case JsonValueKind.String: return "'" + TextOf(node) + "'";
                default: return node.ToJsonString();
            }
        }

        private static string FormatNumberList(double[] values)
        {
            return "[" + string.Join(", ", values.Select(v => v.ToString("G", CultureInfo.InvariantCulture))) + "]";
        }

        private static string FormatNumberTuple(double[] values)
        {
            return "(" + string.Join(", ", values.Select(v => v.ToString("G", CultureInfo.InvariantCulture))) + ")";
        }

        private static double Round2(double value) => Math.Round(value, 2, MidpointRounding.ToEven);

        private static double Round4(double value) => Math.Round(value, 4, MidpointRounding.ToEven);

        private static string NumberText(double value)
        {
            if (value == 0) return "0";
            double abs = Math.Abs(value);
            int exponent = (int)Math.Floor(Math.Log10(abs));
            if (exponent >= -4 && exponent < 6)
            {
                int decimals = Math.Max(0, 5 - exponent);
                string text = Math.Round(value, decimals, MidpointRounding.ToEven).ToString("F" + decimals, CultureInfo.InvariantCulture);
                if (text.Contains(".")) text = text.TrimEnd('0').TrimEnd('.');
                return text;
            }
            double mantissa = value / Math.Pow(10.0, exponent);
            string m = Math.Round(mantissa, 5, MidpointRounding.ToEven).ToString("F5", CultureInfo.InvariantCulture);
            if (m.Contains(".")) m = m.TrimEnd('0').TrimEnd('.');
            string sign = exponent >= 0 ? "+" : "-";
            string exp = Math.Abs(exponent).ToString("00", CultureInfo.InvariantCulture);
            return m + "e" + sign + exp;
        }

        private static string FileName(string path)
        {
            if (path == null) return "";
            int slash = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
            string name = slash >= 0 ? path.Substring(slash + 1) : path;
            while (name.Length == 0 && slash > 0)
            {
                path = path.Substring(0, slash);
                slash = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
                name = slash >= 0 ? path.Substring(slash + 1) : path;
            }
            return name;
        }

        private static string FileStem(string path)
        {
            string name = FileName(path);
            int dot = name.LastIndexOf('.');
            if (dot > 0) return name.Substring(0, dot);
            if (dot == 0) return name;
            return name;
        }
    }
}

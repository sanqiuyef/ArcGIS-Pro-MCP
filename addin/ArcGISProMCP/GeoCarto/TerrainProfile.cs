using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ArcGISProMCP.GeoCarto
{
    /// <summary>
    /// Raised on invalid profile input, an unsupported DEM format, or an unwritable output.
    /// Mirrors the Python <c>geocarto_pro.terrain_profile.TerrainProfileError</c>.
    /// </summary>
    internal sealed class TerrainProfileException : Exception
    {
        public TerrainProfileException(string message) : base(message) { }
    }

    /// <summary>
    /// Pure-C# port of <c>geocarto_pro.terrain_profile</c> (T23): A-A' elevation profile
    /// sampling, statistics and publication-grade SVG layout rendering.
    /// No Python runtime, GDAL, Pillow or NuGet dependency is used. DEM input supports
    /// ESRI ASCII grids (.asc) and classic single-band GeoTIFFs (strip or tile layout,
    /// none/LZW/Deflate/PackBits compression, predictor 1 or 2); unsupported DEM variants
    /// raise a clear error.
    /// PNG rendering is intentionally not implemented (no image encoder in pure BCL):
    /// requesting <c>output_png</c> adds an explicit warning and writes no PNG file.
    /// </summary>
    internal static class TerrainProfile
    {
        private const int DefaultSamples = 200;
        private const int DefaultWidthPx = 1400;
        private const int DefaultHeightPx = 460;
        private const int DefaultDpi = 300;
        private const int MaxSamples = 100000;
        private const int MinWidthPx = 320;
        private const int MinHeightPx = 120;
        private const double BaseTickFont = 34.0;
        private const double BaseUnitFont = 28.0;
        private const double BaseMarkerFont = 34.0;
        private const double BaseEndpointFont = 42.0;
        private const double BaseTitleFont = 42.0;

        private static readonly string[] PaletteNames =
        {
            "academic_teal", "caramel", "hypsometric", "mono", "nature_hypsometric", "sage",
        };

        // ------------------------------------------------------------------
        // Public entry point
        // ------------------------------------------------------------------

        /// <summary>
        /// Sample, summarise and render one terrain profile from the same JSON arguments the
        /// Python MCP tool <c>generate_terrain_profile</c> accepts. Returns a fresh
        /// <see cref="JsonObject"/> with the same structure and keys as the Python result.
        /// </summary>
        public static JsonObject GenerateTerrainProfile(JsonObject arguments)
        {
            if (arguments == null)
                arguments = new JsonObject();

            bool hasDem = HasNonNull(arguments, "dem_path") || HasNonNull(arguments, "line_coords");
            bool hasArrays = HasNonNull(arguments, "distances_km") || HasNonNull(arguments, "elevations_m");
            if (hasDem && hasArrays)
                throw new TerrainProfileException(
                    "provide either dem_path/line_coords or distances_km/elevations_m, not both");
            if (!hasDem && !hasArrays)
                throw new TerrainProfileException(
                    "provide dem_path + line_coords, or distances_km + elevations_m");

            int widthPx = IntegerArgument(arguments, "width_px", DefaultWidthPx,
                MinWidthPx, 12000);
            int heightPx = IntegerArgument(arguments, "height_px", DefaultHeightPx,
                MinHeightPx, 8000);
            int dpi = IntegerArgument(arguments, "dpi", DefaultDpi, 72, 2400);
            int nSamples = IntegerArgument(arguments, "n_samples", DefaultSamples, null, null);
            bool coordsWgs84 = BoolArgument(arguments, "coords_wgs84", false, false);
            bool compact = BoolArgument(arguments, "compact", true, false);
            double fontScale = FontScaleArgument(arguments);

            arguments.TryGetPropertyValue("title", out var titleNode);
            string title = null;
            if (!IsNull(titleNode))
            {
                if (!TryGetString(titleNode, out var rawTitle))
                    throw new TerrainProfileException("title must be a string");
                rawTitle = rawTitle.Trim();
                if (rawTitle.Length > 0)
                    title = rawTitle;
            }

            string startLabel = LabelArgument(arguments, "start_label", "A");
            string endLabel = LabelArgument(arguments, "end_label", "A'");

            arguments.TryGetPropertyValue("palette", out var paletteNode);
            arguments.TryGetPropertyValue("fill_rgb", out var fillNode);
            arguments.TryGetPropertyValue("line_rgb", out var lineNode);
            ColourStyle style = BuildStyle(paletteNode, fillNode, lineNode);

            string svgPath = OutputPathArgument(arguments, "output_svg", ".svg");
            string pngPath = OutputPathArgument(arguments, "output_png", ".png");

            arguments.TryGetPropertyValue("markers", out var markersNode);
            arguments.TryGetPropertyValue("nodata_value", out var nodataNode);

            var warnings = new List<string>();

            DemProfile profile;
            double[] distances;
            double[] elevations;
            if (hasDem)
            {
                if (IsNull(GetArgument(arguments, "dem_path")) ||
                    IsNull(GetArgument(arguments, "line_coords")))
                    throw new TerrainProfileException("DEM mode needs both dem_path and line_coords");
                profile = LoadDemProfile(GetArgument(arguments, "dem_path"),
                    GetArgument(arguments, "line_coords"), nSamples, coordsWgs84, nodataNode);

                distances = profile.DistancesKm;
                elevations = profile.ElevationsM;
                warnings.AddRange(profile.Warnings);
            }
            else
            {
                if (coordsWgs84)
                    throw new TerrainProfileException(
                        "coords_wgs84 only applies to DEM mode; array mode distances are already in km");
                if (IsNull(GetArgument(arguments, "distances_km")) ||
                    IsNull(GetArgument(arguments, "elevations_m")))
                    throw new TerrainProfileException(
                        "array mode needs both distances_km and elevations_m");

                distances = ParseDistanceArray(GetArgument(arguments, "distances_km"), "distances_km");
                if (distances.Length < 2)
                    throw new TerrainProfileException(
                        "distances_km must contain at least two samples");
                for (int index = 1; index < distances.Length; index++)
                {
                    if (distances[index] - distances[index - 1] < -1e-9)
                        throw new TerrainProfileException("distances_km must be non-decreasing");
                }
                elevations = ParseElevationArray(GetArgument(arguments, "elevations_m"), "elevations_m");
                if (elevations.Length != distances.Length)
                    throw new TerrainProfileException(
                        "distances_km and elevations_m must have the same length");
                double first = distances[0];
                for (int index = 0; index < distances.Length; index++)
                    distances[index] -= first;
                if (distances[distances.Length - 1] <= 0)
                    throw new TerrainProfileException("distances_km must span a positive length");

                profile = new DemProfile
                {
                    X = null,
                    Y = null,
                    DistancesKm = distances,
                    ElevationsM = elevations,
                    TotalLengthKm = distances[distances.Length - 1],
                    Mode = "arrays",
                    Source = null,
                    Crs = null,
                    DistanceBasis = "input",
                    Warnings = new List<string>(),
                };
            }

            Statistics statistics = TerrainStatistics(distances, elevations);
            List<Marker> normalisedMarkers = NormaliseMarkers(
                markersNode, statistics.TotalLengthKm);

            var samples = new JsonArray();
            for (int index = 0; index < distances.Length; index++)
            {
                var item = new JsonObject();
                item["distance_km"] = JsonValue.Create(distances[index]);
                item["elevation_m"] = double.IsFinite(elevations[index])
                    ? (JsonNode)JsonValue.Create(elevations[index])
                    : null;
                if (profile.X != null)
                {
                    item["x"] = JsonValue.Create(profile.X[index]);
                    item["y"] = JsonValue.Create(profile.Y[index]);
                }
                samples.Add(item);
            }

            ChartLayout layout = BuildLayout(distances, elevations, statistics.TotalLengthKm,
                widthPx, heightPx, title, compact, fontScale);
            Endpoints endpoints = EndpointLabelBoxes(
                layout, ValidRuns(distances, elevations), startLabel, endLabel);

            var chart = new JsonObject();
            chart["width_px"] = JsonValue.Create(widthPx);
            chart["height_px"] = JsonValue.Create(heightPx);
            chart["compact"] = JsonValue.Create(compact);
            chart["font_scale"] = JsonValue.Create(fontScale);
            chart["title_inside_plot"] = JsonValue.Create(layout.TitleInside);
            chart["plot_area_ratio"] = JsonValue.Create(layout.PlotAreaRatio);
            chart["margins_px"] = new JsonObject
            {
                ["left"] = JsonValue.Create(layout.Left),
                ["right"] = JsonValue.Create(layout.Right),
                ["top"] = JsonValue.Create(layout.Top),
                ["bottom"] = JsonValue.Create(layout.Bottom),
            };
            chart["plot_px"] = new JsonObject
            {
                ["width"] = JsonValue.Create(layout.PlotWidth),
                ["height"] = JsonValue.Create(layout.PlotHeight),
            };
            chart["fonts_px"] = new JsonObject
            {
                ["tick"] = JsonValue.Create(layout.Fonts.Tick),
                ["unit"] = JsonValue.Create(layout.Fonts.Unit),
                ["marker"] = JsonValue.Create(layout.Fonts.Marker),
                ["endpoint"] = JsonValue.Create(layout.Fonts.Endpoint),
                ["title"] = JsonValue.Create(layout.Fonts.Title),
            };
            chart["endpoint_labels"] = new JsonObject
            {
                ["start"] = EndpointToJson(endpoints.Start),
                ["end"] = EndpointToJson(endpoints.End),
            };
            chart["endpoint_label_safe"] = JsonValue.Create(endpoints.Safe);

            string svgText = null;
            if (svgPath != null)
            {
                svgText = RenderProfileSvg(distances, elevations, statistics.TotalLengthKm,
                    normalisedMarkers, widthPx, heightPx, title, startLabel, endLabel,
                    style, compact, fontScale);
            }

            string writtenSvg = svgPath != null ? AtomicWriteText(svgPath, svgText) : null;
            string writtenPng = null;
            if (pngPath != null)
            {
                warnings.Add(
                    "output_png was requested but the pure-C# TerrainProfile has no PNG raster "
                    + "backend; no PNG file was written. Use output_svg for the publication-grade "
                    + "vector profile.");
            }

            string paletteParameter;
            if (IsNull(paletteNode))
                paletteParameter = "academic_teal";
            else if (TryGetString(paletteNode, out var rawPalette))
                paletteParameter = rawPalette;
            else
                paletteParameter = "custom";

            var result = new JsonObject();
            result["engine"] = JsonValue.Create("terrain_profile");
            result["version"] = JsonValue.Create(1);
            result["mode"] = JsonValue.Create(profile.Mode);
            result["source"] = profile.Source == null
                ? null
                : (JsonNode)JsonValue.Create(profile.Source);
            result["crs"] = profile.Crs == null
                ? null
                : (JsonNode)JsonValue.Create(profile.Crs);
            result["distance_basis"] = JsonValue.Create(profile.DistanceBasis);
            result["parameters"] = new JsonObject
            {
                ["n_samples"] = JsonValue.Create(distances.Length),
                ["width_px"] = JsonValue.Create(widthPx),
                ["height_px"] = JsonValue.Create(heightPx),
                ["dpi"] = JsonValue.Create(dpi),
                ["compact"] = JsonValue.Create(compact),
                ["font_scale"] = JsonValue.Create(fontScale),
                ["start_label"] = JsonValue.Create(startLabel),
                ["end_label"] = JsonValue.Create(endLabel),
                ["palette"] = JsonValue.Create(paletteParameter),
                ["output_svg"] = svgPath == null
                    ? null
                    : (JsonNode)JsonValue.Create(svgPath),
                ["output_png"] = pngPath == null
                    ? null
                    : (JsonNode)JsonValue.Create(pngPath),
            };
            result["outputs"] = new JsonObject
            {
                ["svg"] = writtenSvg == null
                    ? null
                    : (JsonNode)JsonValue.Create(writtenSvg),
                ["png"] = writtenPng == null
                    ? null
                    : (JsonNode)JsonValue.Create(writtenPng),
            };
            result["chart"] = chart;

            var warningArray = new JsonArray();
            foreach (var warning in Deduplicate(warnings))
                warningArray.Add(JsonValue.Create(warning));
            result["warnings"] = warningArray;

            var markerArray = new JsonArray();
            foreach (var marker in normalisedMarkers)
            {
                markerArray.Add(new JsonObject
                {
                    ["distance_km"] = JsonValue.Create(marker.DistanceKm),
                    ["label"] = JsonValue.Create(marker.Label),
                });
            }
            result["markers"] = markerArray;
            result["samples"] = samples;

            result["total_length_km"] = JsonValue.Create(statistics.TotalLengthKm);
            result["min_elevation_m"] = JsonValue.Create(statistics.MinElevationM);
            result["max_elevation_m"] = JsonValue.Create(statistics.MaxElevationM);
            result["mean_elevation_m"] = JsonValue.Create(statistics.MeanElevationM);
            result["relief_m"] = JsonValue.Create(statistics.ReliefM);
            result["cumulative_ascent_m"] = JsonValue.Create(statistics.CumulativeAscentM);
            result["cumulative_descent_m"] = JsonValue.Create(statistics.CumulativeDescentM);
            result["valid_sample_count"] = JsonValue.Create(statistics.ValidSampleCount);
            result["sample_count"] = JsonValue.Create(statistics.SampleCount);

            return result;
        }

        // ------------------------------------------------------------------
        // Argument parsing helpers
        // ------------------------------------------------------------------

        private static JsonNode GetArgument(JsonObject arguments, string key)
        {
            return arguments.TryGetPropertyValue(key, out var node) ? node : null;
        }

        private static bool HasNonNull(JsonObject arguments, string key)
        {
            return arguments.TryGetPropertyValue(key, out var node) && !IsNull(node);
        }

        private static bool IsNull(JsonNode node)
        {
            if (node == null)
                return true;
            if (node is JsonValue value)
                return value.GetValueKind() == JsonValueKind.Null;
            return false;
        }

        private static string Describe(JsonNode node)
        {
            if (IsNull(node))
                return "None";
            try
            {
                return node.ToJsonString();
            }
            catch
            {
                return node.ToString();
            }
        }

        private static bool TryGetString(JsonNode node, out string text)
        {
            text = null;
            if (node is JsonValue value && value.GetValueKind() == JsonValueKind.String)
            {
                try
                {
                    if (value.TryGetValue<string>(out text))
                        return true;
                }
                catch
                {
                    // fall through
                }
            }
            return false;
        }

        private static bool TryGetNumber(JsonNode node, out double number)
        {
            number = 0.0;
            if (node is JsonValue value && value.GetValueKind() == JsonValueKind.Number)
            {
                try
                {
                    if (value.TryGetValue<double>(out number))
                        return true;
                }
                catch
                {
                    // fall through to JSON text parsing
                }
                try
                {
                    string raw = value.ToJsonString();
                    if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture,
                            out number))
                        return true;
                }
                catch
                {
                    // not a number
                }
            }
            return false;
        }

        private static double FiniteNumber(JsonNode node, string name)
        {
            if (!TryGetNumber(node, out double number) || !double.IsFinite(number))
                throw new TerrainProfileException(string.Format(CultureInfo.InvariantCulture,
                    "{0} must be a finite number, got {1}", name, Describe(node)));
            return number;
        }

        private static double ElevationValue(JsonNode node, string name)
        {
            if (IsNull(node))
                return double.NaN;
            if (TryGetNumber(node, out double number))
            {
                if (double.IsInfinity(number))
                    throw new TerrainProfileException(string.Format(CultureInfo.InvariantCulture,
                        "{0} must be finite or NaN, got {1}", name, Describe(node)));
                return number;
            }
            throw new TerrainProfileException(string.Format(CultureInfo.InvariantCulture,
                "{0} must be a number or null, got {1}", name, Describe(node)));
        }

        private static int IntegerValue(JsonNode node, string name, int? minimum = null,
            int? maximum = null)
        {
            if (!TryGetNumber(node, out double number) || !double.IsFinite(number)
                || Math.Truncate(number) != number || number < int.MinValue
                || number > int.MaxValue)
                throw new TerrainProfileException(string.Format(CultureInfo.InvariantCulture,
                    "{0} must be an integer, got {1}", name, Describe(node)));
            int value = (int)number;
            if (minimum.HasValue && value < minimum.Value)
                throw new TerrainProfileException(string.Format(CultureInfo.InvariantCulture,
                    "{0} must be >= {1}", name, minimum.Value));
            if (maximum.HasValue && value > maximum.Value)
                throw new TerrainProfileException(string.Format(CultureInfo.InvariantCulture,
                    "{0} must be <= {1}", name, maximum.Value));
            return value;
        }

        private static int IntegerArgument(JsonObject arguments, string key, int defaultValue,
            int? minimum, int? maximum)
        {
            if (!arguments.TryGetPropertyValue(key, out var node))
                return defaultValue;
            return IntegerValue(node, key, minimum, maximum);
        }

        private static bool BoolArgument(JsonObject arguments, string key, bool defaultValue,
            bool nullValue)
        {
            if (!arguments.TryGetPropertyValue(key, out var node))
                return defaultValue;
            if (IsNull(node))
                return nullValue;
            if (node is JsonValue value)
            {
                var kind = value.GetValueKind();
                if (kind == JsonValueKind.True)
                    return true;
                if (kind == JsonValueKind.False)
                    return false;
            }
            throw new TerrainProfileException(key + " must be a boolean");
        }

        private static double FontScaleArgument(JsonObject arguments)
        {
            if (!arguments.TryGetPropertyValue("font_scale", out var node))
                return 1.0;
            double value = FiniteNumber(node, "font_scale");
            if (value < 0.5 || value > 3.0)
                throw new TerrainProfileException("font_scale must be within 0.5..3.0");
            return value;
        }

        private static string LabelArgument(JsonObject arguments, string key, string defaultValue)
        {
            if (!arguments.TryGetPropertyValue(key, out var node) || IsNull(node))
                return defaultValue;
            return NonEmptyText(node, key);
        }

        private static string NonEmptyText(JsonNode node, string name)
        {
            if (!TryGetString(node, out var text))
                throw new TerrainProfileException(name + " must be a non-empty string");
            text = text.Trim();
            if (text.Length == 0)
                throw new TerrainProfileException(name + " must be a non-empty string");
            return text;
        }

        private static string OutputPathArgument(JsonObject arguments, string key, string suffix)
        {
            if (!arguments.TryGetPropertyValue(key, out var node) || IsNull(node))
                return null;
            string text = NonEmptyText(node, key);
            string path = NormalisePathText(ExpandUser(text));
            if (!string.Equals(Path.GetExtension(path).ToLowerInvariant(), suffix,
                    StringComparison.Ordinal))
                throw new TerrainProfileException(key + " must end with " + suffix);
            return path;
        }

        private static string ExpandUser(string path)
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home) || string.IsNullOrEmpty(path))
                return path;
            if (path == "~")
                return home;
            if (path.StartsWith("~/", StringComparison.Ordinal)
                || path.StartsWith("~\\", StringComparison.Ordinal))
                return Path.Combine(home, path.Substring(2));
            return path;
        }

        private static string NormalisePathText(string path)
        {
            if (path == null || Path.DirectorySeparatorChar != '\\')
                return path;
            string replaced = path.Replace('/', '\\');
            bool unc = replaced.StartsWith("\\\\", StringComparison.Ordinal);
            bool rooted = replaced.StartsWith("\\", StringComparison.Ordinal);
            string body = unc ? replaced.Substring(2)
                : (rooted ? replaced.Substring(1) : replaced);
            string[] parts = body
                .Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(part => part != ".")
                .ToArray();
            string joined = string.Join("\\", parts);
            if (unc)
                return "\\\\" + joined;
            if (rooted)
                return "\\" + joined;
            return joined;
        }

        private static double[] ParseDistanceArray(JsonNode node, string name)
        {
            if (!(node is JsonArray array))
                throw new TerrainProfileException(name + " must be an array of numbers");
            var values = new double[array.Count];
            for (int index = 0; index < array.Count; index++)
                values[index] = FiniteNumber(array[index], name + "[" + index + "]");
            return values;
        }

        private static double[] ParseElevationArray(JsonNode node, string name)
        {
            if (!(node is JsonArray array))
                throw new TerrainProfileException(name + " must be an array of numbers or null");
            var values = new double[array.Count];
            for (int index = 0; index < array.Count; index++)
                values[index] = ElevationValue(array[index], name + "[" + index + "]");
            return values;
        }

        private static List<string> Deduplicate(List<string> values)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var unique = new List<string>();
            foreach (var value in values)
            {
                if (seen.Add(value))
                    unique.Add(value);
            }
            return unique;
        }

        // ------------------------------------------------------------------
        // Colours / style
        // ------------------------------------------------------------------

        private sealed class ColourStyle
        {
            public int[] FillLight;
            public int[] FillDark;
            public int[] Line;
            public int[] Marker;
            public int[] Text;
            public int[] Muted;
            public int[] Grid;
            public int[] Axis;
            public int[] Background;
            public List<GradientStop> GradientStops;
        }

        private sealed class GradientStop
        {
            public double Position;
            public int[] Color;
        }

        private static int[] Rgb(int r, int g, int b)
        {
            return new[] { r, g, b };
        }

        private static bool IsPaletteName(string name)
        {
            return Array.IndexOf(PaletteNames, name) >= 0;
        }

        private static ColourStyle NewPreset(string name)
        {
            switch (name)
            {
                case "academic_teal":
                    return new ColourStyle
                    {
                        FillLight = Rgb(216, 233, 227),
                        FillDark = Rgb(148, 189, 180),
                        Line = Rgb(42, 62, 58),
                        Marker = Rgb(176, 122, 74),
                        Text = Rgb(45, 52, 50),
                        Muted = Rgb(110, 118, 114),
                        Grid = Rgb(224, 227, 223),
                        Axis = Rgb(88, 96, 92),
                        Background = Rgb(255, 255, 255),
                        GradientStops = null,
                    };
                case "caramel":
                    return new ColourStyle
                    {
                        FillLight = Rgb(242, 229, 214),
                        FillDark = Rgb(204, 168, 131),
                        Line = Rgb(92, 62, 40),
                        Marker = Rgb(139, 88, 43),
                        Text = Rgb(58, 46, 36),
                        Muted = Rgb(126, 110, 94),
                        Grid = Rgb(236, 228, 218),
                        Axis = Rgb(116, 92, 70),
                        Background = Rgb(255, 255, 255),
                        GradientStops = null,
                    };
                case "sage":
                    return new ColourStyle
                    {
                        FillLight = Rgb(228, 236, 220),
                        FillDark = Rgb(166, 192, 160),
                        Line = Rgb(56, 74, 52),
                        Marker = Rgb(154, 112, 66),
                        Text = Rgb(48, 56, 44),
                        Muted = Rgb(112, 120, 104),
                        Grid = Rgb(226, 231, 220),
                        Axis = Rgb(96, 108, 88),
                        Background = Rgb(255, 255, 255),
                        GradientStops = null,
                    };
                case "mono":
                    return new ColourStyle
                    {
                        FillLight = Rgb(240, 240, 240),
                        FillDark = Rgb(198, 198, 198),
                        Line = Rgb(42, 42, 42),
                        Marker = Rgb(122, 122, 122),
                        Text = Rgb(38, 38, 38),
                        Muted = Rgb(110, 110, 110),
                        Grid = Rgb(226, 226, 226),
                        Axis = Rgb(88, 88, 88),
                        Background = Rgb(255, 255, 255),
                        GradientStops = null,
                    };
                case "hypsometric":
                case "nature_hypsometric":
                    return new ColourStyle
                    {
                        FillLight = Rgb(203, 170, 124),
                        FillDark = Rgb(190, 220, 208),
                        Line = Rgb(66, 64, 50),
                        Marker = Rgb(146, 94, 52),
                        Text = Rgb(48, 44, 38),
                        Muted = Rgb(108, 104, 92),
                        Grid = Rgb(230, 226, 216),
                        Axis = Rgb(104, 96, 82),
                        Background = Rgb(255, 255, 255),
                        GradientStops = new List<GradientStop>
                        {
                            new GradientStop { Position = 0.0, Color = Rgb(196, 156, 108) },
                            new GradientStop { Position = 0.45, Color = Rgb(228, 211, 181) },
                            new GradientStop { Position = 1.0, Color = Rgb(190, 220, 208) },
                        },
                    };
                default:
                    throw new TerrainProfileException("unknown palette '" + name + "'");
            }
        }

        private static ColourStyle BuildStyle(JsonNode paletteNode, JsonNode fillNode,
            JsonNode lineNode)
        {
            string name;
            JsonObject paletteObject = null;
            string rawPalette = null;
            if (IsNull(paletteNode))
            {
                name = "academic_teal";
            }
            else if (TryGetString(paletteNode, out rawPalette))
            {
                name = rawPalette.Trim().ToLowerInvariant().Replace('-', '_');
            }
            else if (paletteNode is JsonObject obj)
            {
                name = "academic_teal";
                paletteObject = obj;
            }
            else
            {
                throw new TerrainProfileException(
                    "palette must be a preset name or a colour mapping");
            }

            if (!IsPaletteName(name))
                throw new TerrainProfileException(string.Format(CultureInfo.InvariantCulture,
                    "unknown palette '{0}' (choose from {1})", rawPalette ?? name,
                    string.Join(", ", PaletteNames)));

            ColourStyle style = NewPreset(name);
            bool hasGradient = style.GradientStops != null && style.GradientStops.Count > 0;
            if (paletteObject != null)
            {
                foreach (var pair in paletteObject)
                {
                    string key = pair.Key;
                    JsonNode value = pair.Value;
                    if (key == "gradient_stops")
                    {
                        style.GradientStops = ParseGradientStops(value,
                            "palette.gradient_stops");
                        hasGradient = true;
                        continue;
                    }
                    switch (key)
                    {
                        case "fill_light":
                            style.FillLight = ParseRgb(value, "palette." + key);
                            break;
                        case "fill_dark":
                            style.FillDark = ParseRgb(value, "palette." + key);
                            break;
                        case "line":
                            style.Line = ParseRgb(value, "palette." + key);
                            break;
                        case "marker":
                            style.Marker = ParseRgb(value, "palette." + key);
                            break;
                        case "text":
                            style.Text = ParseRgb(value, "palette." + key);
                            break;
                        case "muted":
                            style.Muted = ParseRgb(value, "palette." + key);
                            break;
                        case "grid":
                            style.Grid = ParseRgb(value, "palette." + key);
                            break;
                        case "axis":
                            style.Axis = ParseRgb(value, "palette." + key);
                            break;
                        case "background":
                            style.Background = ParseRgb(value, "palette." + key);
                            break;
                        default:
                            throw new TerrainProfileException(
                                "unknown palette colour key '" + key + "'");
                    }
                }
            }

            if (!IsNull(fillNode))
            {
                int[] fill = ParseRgb(fillNode, "fill_rgb");
                style.FillDark = fill;
                style.FillLight = Mix(style.FillDark, Rgb(255, 255, 255), 0.45);
                style.GradientStops = new List<GradientStop>
                {
                    new GradientStop { Position = 0.0, Color = style.FillLight },
                    new GradientStop { Position = 1.0, Color = style.FillDark },
                };
                hasGradient = true;
            }

            if (!hasGradient)
            {
                style.GradientStops = new List<GradientStop>
                {
                    new GradientStop { Position = 0.0, Color = style.FillLight },
                    new GradientStop { Position = 1.0, Color = style.FillDark },
                };
            }

            if (!IsNull(lineNode))
                style.Line = ParseRgb(lineNode, "line_rgb");

            return style;
        }

        private static int[] ParseRgb(JsonNode value, string name)
        {
            if (!(value is JsonArray array) || array.Count != 3)
                throw new TerrainProfileException(name + " must be an [r, g, b] array");
            var channels = new int[3];
            for (int index = 0; index < 3; index++)
            {
                double channel = FiniteNumber(array[index], name);
                if (channel < 0 || channel > 255)
                    throw new TerrainProfileException(name + " channels must be within 0..255");
                channels[index] = (int)Math.Round(channel);
            }
            return channels;
        }

        private static List<GradientStop> ParseGradientStops(JsonNode value, string name)
        {
            if (!(value is JsonArray array) || array.Count < 2)
                throw new TerrainProfileException(string.Format(CultureInfo.InvariantCulture,
                    "{0} must contain at least two [position, rgb] stops", name));
            var stops = new List<GradientStop>();
            for (int index = 0; index < array.Count; index++)
            {
                if (!(array[index] is JsonArray item) || item.Count != 2)
                    throw new TerrainProfileException(string.Format(CultureInfo.InvariantCulture,
                        "{0}[{1}] must be [position, rgb]", name, index));
                double position = FiniteNumber(item[0],
                    string.Format(CultureInfo.InvariantCulture, "{0}[{1}].position", name, index));
                if (position < 0.0 || position > 1.0)
                    throw new TerrainProfileException(string.Format(CultureInfo.InvariantCulture,
                        "{0}[{1}].position must be within 0..1", name, index));
                int[] color = ParseRgb(item[1],
                    string.Format(CultureInfo.InvariantCulture, "{0}[{1}].rgb", name, index));
                stops.Add(new GradientStop { Position = position, Color = color });
            }
            stops = stops.OrderBy(stop => stop.Position).ToList();
            if (stops[0].Position > 0.0)
                stops.Insert(0, new GradientStop
                {
                    Position = 0.0,
                    Color = (int[])stops[0].Color.Clone(),
                });
            if (stops[stops.Count - 1].Position < 1.0)
                stops.Add(new GradientStop
                {
                    Position = 1.0,
                    Color = (int[])stops[stops.Count - 1].Color.Clone(),
                });
            return stops;
        }

        private static int[] Mix(int[] left, int[] right, double fraction)
        {
            var mixed = new int[3];
            for (int index = 0; index < 3; index++)
            {
                mixed[index] = (int)Math.Round(
                    left[index] * (1.0 - fraction) + right[index] * fraction);
            }
            return mixed;
        }

        private static string RgbHex(int[] color)
        {
            return "#" + color[0].ToString("X2", CultureInfo.InvariantCulture)
                + color[1].ToString("X2", CultureInfo.InvariantCulture)
                + color[2].ToString("X2", CultureInfo.InvariantCulture);
        }

        private static int[] GradientColor(List<GradientStop> stops, double fraction)
        {
            fraction = Math.Min(Math.Max(fraction, 0.0), 1.0);
            if (fraction <= stops[0].Position)
                return stops[0].Color;
            for (int index = 0; index + 1 < stops.Count; index++)
            {
                var start = stops[index];
                var end = stops[index + 1];
                if (fraction <= end.Position)
                {
                    if (end.Position <= start.Position)
                        return end.Color;
                    double mix = (fraction - start.Position) / (end.Position - start.Position);
                    return Mix(start.Color, end.Color, mix);
                }
            }
            return stops[stops.Count - 1].Color;
        }

        private static bool IsFiniteRgb(int[] color)
        {
            return color != null && color.Length == 3;
        }

        // ------------------------------------------------------------------
        // Statistics
        // ------------------------------------------------------------------

        private sealed class Statistics
        {
            public double TotalLengthKm;
            public double MinElevationM;
            public double MaxElevationM;
            public double MeanElevationM;
            public double ReliefM;
            public double CumulativeAscentM;
            public double CumulativeDescentM;
            public int ValidSampleCount;
            public int SampleCount;
        }

        private static Statistics TerrainStatistics(double[] distances, double[] elevations)
        {
            if (distances == null || elevations == null)
                throw new TerrainProfileException(
                    "distances_km and elevations_m must have the same length of at least two");
            if (distances.Length < 2 || distances.Length != elevations.Length)
                throw new TerrainProfileException(
                    "distances_km and elevations_m must have the same length of at least two");
            for (int index = 0; index < distances.Length; index++)
            {
                if (!double.IsFinite(distances[index]))
                    throw new TerrainProfileException("distances_km must be finite");
            }
            for (int index = 1; index < distances.Length; index++)
            {
                if (distances[index] - distances[index - 1] < -1e-9)
                    throw new TerrainProfileException("distances_km must be non-decreasing");
            }
            double totalLength = distances[distances.Length - 1] - distances[0];
            if (totalLength <= 0)
                throw new TerrainProfileException("total profile length must be positive");

            var validElevations = new List<double>();
            foreach (double elevation in elevations)
            {
                if (double.IsFinite(elevation))
                    validElevations.Add(elevation);
            }
            int validCount = validElevations.Count;
            if (validCount < 2)
                throw new TerrainProfileException(
                    "fewer than two valid elevation samples; cannot compute profile statistics");

            double min = double.PositiveInfinity;
            double max = double.NegativeInfinity;
            double sum = 0.0;
            foreach (double elevation in validElevations)
            {
                if (elevation < min)
                    min = elevation;
                if (elevation > max)
                    max = elevation;
                sum += elevation;
            }
            double ascent = 0.0;
            double descent = 0.0;
            for (int index = 1; index < validCount; index++)
            {
                double diff = validElevations[index] - validElevations[index - 1];
                if (diff > 0)
                    ascent += diff;
                else if (diff < 0)
                    descent += -diff;
            }

            return new Statistics
            {
                TotalLengthKm = totalLength,
                MinElevationM = min,
                MaxElevationM = max,
                MeanElevationM = sum / validCount,
                ReliefM = max - min,
                CumulativeAscentM = ascent,
                CumulativeDescentM = descent,
                ValidSampleCount = validCount,
                SampleCount = elevations.Length,
            };
        }

        // ------------------------------------------------------------------
        // Clean vertices, polyline sampling, layout geometry
        // ------------------------------------------------------------------

        private sealed class Marker
        {
            public double DistanceKm;
            public string Label;
        }

        private static List<Marker> NormaliseMarkers(JsonNode node, double totalLengthKm)
        {
            var markers = new List<Marker>();
            if (IsNull(node))
                return markers;
            if (!(node is JsonArray array))
                throw new TerrainProfileException("markers must be an array");
            for (int index = 0; index < array.Count; index++)
            {
                if (!(array[index] is JsonObject marker))
                    throw new TerrainProfileException(
                        string.Format(CultureInfo.InvariantCulture,
                            "markers[{0}] must be an object", index));
                if (!marker.ContainsKey("distance_km") || !marker.ContainsKey("label"))
                    throw new TerrainProfileException(
                        string.Format(CultureInfo.InvariantCulture,
                            "markers[{0}] must provide distance_km and label", index));
                double distance = FiniteNumber(marker["distance_km"],
                    string.Format(CultureInfo.InvariantCulture,
                        "markers[{0}].distance_km", index));
                string label = NonEmptyText(marker["label"],
                    string.Format(CultureInfo.InvariantCulture, "markers[{0}].label", index));
                if (distance < -1e-9 || distance > totalLengthKm + 1e-9)
                    throw new TerrainProfileException(string.Format(CultureInfo.InvariantCulture,
                        "markers[{0}].distance_km {1} is outside the profile [0, {2}]",
                        index, distance.ToString("G6", CultureInfo.InvariantCulture),
                        totalLengthKm.ToString("G6", CultureInfo.InvariantCulture)));
                markers.Add(new Marker
                {
                    DistanceKm = Math.Min(Math.Max(distance, 0.0), totalLengthKm),
                    Label = label,
                });
            }
            return markers;
        }

        private static List<(double X, double Y)> CleanVertices(JsonNode node,
            string name = "line_coords")
        {
            if (!(node is JsonArray array) || array.Count < 2)
                throw new TerrainProfileException(string.Format(CultureInfo.InvariantCulture,
                    "{0} must contain at least two [x, y] vertices", name));
            var cleaned = new List<(double X, double Y)>();
            for (int index = 0; index < array.Count; index++)
            {
                if (!(array[index] is JsonArray vertex) || vertex.Count != 2)
                    throw new TerrainProfileException(string.Format(CultureInfo.InvariantCulture,
                        "{0}[{1}] must be [x, y]", name, index));
                double x = FiniteNumber(vertex[0],
                    string.Format(CultureInfo.InvariantCulture, "{0}[{1}].x", name, index));
                double y = FiniteNumber(vertex[1],
                    string.Format(CultureInfo.InvariantCulture, "{0}[{1}].y", name, index));
                if (cleaned.Count == 0 || cleaned[cleaned.Count - 1].X != x
                    || cleaned[cleaned.Count - 1].Y != y)
                    cleaned.Add((x, y));
            }
            if (cleaned.Count < 2)
                throw new TerrainProfileException(name + " collapses to a single point");
            return cleaned;
        }

        private static double SegmentLengthM(double x1, double y1, double x2, double y2,
            bool geographic)
        {
            double dx = x2 - x1;
            double dy = y2 - y1;
            if (geographic)
            {
                double meanLatitude = (y1 + y2) * 0.5 * Math.PI / 180.0;
                dx = dx * 111320.0 * Math.Cos(meanLatitude);
                dy = dy * 110540.0;
            }
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private sealed class SampledPolyline
        {
            public double[] X;
            public double[] Y;
            public double[] DistancesKm;
            public double TotalLengthKm;
            public bool Geographic;
        }

        private static int UpperBound(double[] values, double target)
        {
            int low = 0;
            int high = values.Length;
            while (low < high)
            {
                int mid = low + ((high - low) >> 1);
                if (values[mid] <= target)
                    low = mid + 1;
                else
                    high = mid;
            }
            return low;
        }

        private static SampledPolyline SamplePolyline(List<(double X, double Y)> vertices,
            int nSamples, bool geographic)
        {
            if (nSamples < 2)
                throw new TerrainProfileException("n_samples must be >= 2");
            if (nSamples > MaxSamples)
                throw new TerrainProfileException("n_samples must be <= " + MaxSamples);

            int segmentCount = vertices.Count - 1;
            var lengths = new double[segmentCount];
            for (int index = 0; index < segmentCount; index++)
            {
                var start = vertices[index];
                var end = vertices[index + 1];
                lengths[index] = SegmentLengthM(start.X, start.Y, end.X, end.Y, geographic);
            }
            var cumulative = new double[segmentCount + 1];
            cumulative[0] = 0.0;
            for (int index = 0; index < segmentCount; index++)
                cumulative[index + 1] = cumulative[index] + lengths[index];
            double totalLength = cumulative[segmentCount];
            if (!double.IsFinite(totalLength) || totalLength <= 0)
                throw new TerrainProfileException("the profile polyline has zero length");

            var targets = new double[nSamples];
            double step = totalLength / (nSamples - 1);
            for (int index = 0; index < nSamples; index++)
                targets[index] = index == nSamples - 1 ? totalLength : index * step;

            var indices = new int[nSamples];
            var fractions = new double[nSamples];
            for (int position = 0; position < nSamples; position++)
            {
                double target = targets[position];
                int index = UpperBound(cumulative, target) - 1;
                if (index < 0)
                    index = 0;
                if (index > segmentCount - 1)
                    index = segmentCount - 1;
                indices[position] = index;
                double segment = lengths[index];
                double fraction = segment > 0
                    ? (target - cumulative[index]) / segment
                    : 0.0;
                fractions[position] = Math.Min(Math.Max(fraction, 0.0), 1.0);
            }

            var xs = new double[nSamples];
            var ys = new double[nSamples];
            for (int position = 0; position < nSamples; position++)
            {
                int index = indices[position];
                var start = vertices[index];
                var end = vertices[index + 1];
                double fraction = fractions[position];
                xs[position] = start.X + fraction * (end.X - start.X);
                ys[position] = start.Y + fraction * (end.Y - start.Y);
            }
            var distancesKm = new double[nSamples];
            for (int position = 0; position < nSamples; position++)
                distancesKm[position] = targets[position] / 1000.0;

            return new SampledPolyline
            {
                X = xs,
                Y = ys,
                DistancesKm = distancesKm,
                TotalLengthKm = totalLength / 1000.0,
                Geographic = geographic,
            };
        }

        // ------------------------------------------------------------------
        // Layout / chart geometry
        // ------------------------------------------------------------------

        private sealed class FontSizes
        {
            public double Tick;
            public double Unit;
            public double Marker;
            public double Endpoint;
            public double Title;
        }

        private sealed class ChartLayout
        {
            public double Left;
            public double Right;
            public double Top;
            public double Bottom;
            public double PlotWidth;
            public double PlotHeight;
            public double BaselineY;
            public List<double> XTicks;
            public double XStep;
            public List<double> YTicks;
            public double YStep;
            public double XMax;
            public double YMin;
            public double YMax;
            public bool Compact;
            public double FontScale;
            public FontSizes Fonts;
            public double TickMark;
            public double LabelGap;
            public bool TitleInside;
            public double PlotAreaRatio;
        }

        private sealed class EndpointLabel
        {
            public string Text;
            public double[] Box;
            public double[] Point;
        }

        private sealed class Endpoints
        {
            public EndpointLabel Start;
            public EndpointLabel End;
            public bool Safe;
        }

        private static double NiceStep(double raw)
        {
            if (!double.IsFinite(raw) || raw <= 0)
                return 1.0;
            double exponent = Math.Floor(Math.Log10(raw));
            double fraction = raw / Math.Pow(10.0, exponent);
            double nice;
            if (fraction <= 1.0)
                nice = 1.0;
            else if (fraction <= 2.0)
                nice = 2.0;
            else if (fraction <= 5.0)
                nice = 5.0;
            else
                nice = 10.0;
            return nice * Math.Pow(10.0, exponent);
        }

        private static (List<double> Values, double Step) TickValues(double low, double high,
            int target, int maxTicks)
        {
            if (!double.IsFinite(low) || !double.IsFinite(high))
                throw new TerrainProfileException("cannot derive ticks from non-finite bounds");
            if (high - low < 1e-12)
            {
                double padding = Math.Max(1.0, Math.Abs(low) * 0.1);
                low -= padding;
                high += padding;
            }
            double step = NiceStep((high - low) / Math.Max(1, target));
            double start = 0.0;
            double end = 0.0;
            int count = 0;
            for (int attempt = 0; attempt < 30; attempt++)
            {
                start = Math.Floor(low / step + 1e-9) * step;
                end = Math.Ceiling(high / step - 1e-9) * step;
                count = (int)Math.Round((end - start) / step) + 1;
                if (count <= maxTicks)
                    break;
                step = NiceStep(step * 1.5);
            }
            var values = new List<double>();
            int valueCount = Math.Max(count, 1);
            for (int index = 0; index < valueCount; index++)
                values.Add(Math.Round(start + index * step, 10));
            return (values, step);
        }

        private static string FormatTick(double value, double step)
        {
            if (Math.Abs(value) < 1e-12)
                return "0";
            if (step >= 1)
            {
                double rounded = Math.Round(value);
                if (rounded >= -9e18 && rounded <= 9e18)
                    return ((long)rounded).ToString(CultureInfo.InvariantCulture);
                return rounded.ToString("0", CultureInfo.InvariantCulture);
            }
            int decimals = Math.Min(3, Math.Max(0, (int)Math.Ceiling(-Math.Log10(step))));
            string text = value.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture),
                CultureInfo.InvariantCulture);
            text = text.TrimEnd('0').TrimEnd('.');
            if (text.Length == 0 || text == "-0")
                return "0";
            return text;
        }

        private static double TextWidthPx(string text, double fontPx)
        {
            double width = 0.0;
            foreach (var rune in text.EnumerateRunes())
                width += fontPx * (rune.Value > 127 ? 1.0 : 0.56);
            return Math.Max(fontPx * 0.6, width);
        }

        private static List<List<(double Distance, double Elevation)>> ValidRuns(
            double[] distances, double[] elevations)
        {
            var runs = new List<List<(double Distance, double Elevation)>>();
            var current = new List<(double Distance, double Elevation)>();
            for (int index = 0; index < distances.Length; index++)
            {
                if (double.IsFinite(elevations[index]))
                {
                    current.Add((distances[index], elevations[index]));
                }
                else if (current.Count > 0)
                {
                    runs.Add(current);
                    current = new List<(double Distance, double Elevation)>();
                }
            }
            if (current.Count > 0)
                runs.Add(current);
            return runs;
        }

        private static double? ElevationAt(double[] distances, double[] elevations,
            double target)
        {
            var validDistances = new List<double>();
            var validElevations = new List<double>();
            for (int index = 0; index < distances.Length; index++)
            {
                if (double.IsFinite(elevations[index]))
                {
                    validDistances.Add(distances[index]);
                    validElevations.Add(elevations[index]);
                }
            }
            if (validDistances.Count == 0)
                return null;
            if (target < validDistances[0] - 1e-9
                || target > validDistances[validDistances.Count - 1] + 1e-9)
                return null;
            if (validDistances.Count == 1)
                return validElevations[0];

            var vd = validDistances.ToArray();
            var ve = validElevations.ToArray();
            if (target <= vd[0])
                return ve[0];
            if (target >= vd[vd.Length - 1])
                return ve[ve.Length - 1];

            int low = 0;
            int high = vd.Length;
            while (low < high)
            {
                int mid = low + ((high - low) >> 1);
                if (vd[mid] < target)
                    low = mid + 1;
                else
                    high = mid;
            }
            int j = low;
            if (j == 0)
                return ve[0];
            if (j >= vd.Length)
                return ve[ve.Length - 1];
            double denominator = vd[j] - vd[j - 1];
            if (denominator == 0.0)
                return ve[j];
            double fraction = (target - vd[j - 1]) / denominator;
            return ve[j - 1] + fraction * (ve[j] - ve[j - 1]);
        }

        private static ChartLayout BuildLayout(double[] distances, double[] elevations,
            double totalLengthKm, int widthPx, int heightPx, string title, bool compact,
            double fontScale)
        {
            if (!double.IsFinite(fontScale) || fontScale < 0.5 || fontScale > 3.0)
                throw new TerrainProfileException("font_scale must be within 0.5..3.0");

            var fonts = new FontSizes
            {
                Tick = BaseTickFont * fontScale,
                Unit = BaseUnitFont * fontScale,
                Marker = BaseMarkerFont * fontScale,
                Endpoint = BaseEndpointFont * fontScale,
                Title = BaseTitleFont * fontScale,
            };

            var xTickResult = TickValues(0.0, totalLengthKm, 6, 12);
            var xTicks = xTickResult.Values
                .Where(value => -1e-9 <= value && value <= totalLengthKm + 1e-9)
                .ToList();
            double xStep = xTickResult.Step;
            if (xTicks.Count == 0 || xTicks[0] != 0.0)
                xTicks.Insert(0, 0.0);

            double low = double.PositiveInfinity;
            double high = double.NegativeInfinity;
            int finiteCount = 0;
            foreach (double elevation in elevations)
            {
                if (!double.IsFinite(elevation))
                    continue;
                finiteCount++;
                if (elevation < low)
                    low = elevation;
                if (elevation > high)
                    high = elevation;
            }
            if (finiteCount < 2)
                throw new TerrainProfileException(
                    "at least two finite elevation samples are required");

            var yTickResult = TickValues(low, high, 5, 8);
            var yTicks = yTickResult.Values;
            double yStep = yTickResult.Step;
            double yMin = yTicks[0];
            double yMax = yTicks[yTicks.Count - 1];
            if (yMax <= yMin)
                yMax = yMin + 1.0;

            double labelWidth = 0.0;
            foreach (double tick in yTicks)
            {
                double width = TextWidthPx(FormatTick(tick, yStep), fonts.Tick);
                if (width > labelWidth)
                    labelWidth = width;
            }
            double tickMark = Math.Max(4.0, fonts.Tick * 0.16);
            double labelGap = Math.Max(5.0, fonts.Tick * 0.18);

            double left;
            double right;
            double top;
            double bottom;
            if (compact)
            {
                left = Math.Max(58.0,
                    labelWidth + tickMark + labelGap + fonts.Unit * 0.95);
                right = Math.Max(8.0, fonts.Tick * 0.24);
                top = Math.Max(18.0, fonts.Tick * 0.54);
                bottom = Math.Max(43.0, fonts.Tick * 1.16 + 4.0);
            }
            else
            {
                left = Math.Max(96.0,
                    labelWidth + tickMark + labelGap + fonts.Unit * 1.7);
                right = Math.Max(24.0, fonts.Tick * 0.7);
                top = !string.IsNullOrEmpty(title)
                    ? fonts.Title * 1.8 + 12.0
                    : Math.Max(48.0, fonts.Tick * 1.4);
                bottom = Math.Max(64.0, fonts.Tick * 1.8 + 12.0);
            }
            double plotWidth = Math.Max(10.0, widthPx - left - right);
            double plotHeight = Math.Max(10.0, heightPx - top - bottom);
            double baselineY = top + plotHeight;

            return new ChartLayout
            {
                Left = left,
                Right = right,
                Top = top,
                Bottom = bottom,
                PlotWidth = plotWidth,
                PlotHeight = plotHeight,
                BaselineY = baselineY,
                XTicks = xTicks,
                XStep = xStep,
                YTicks = yTicks,
                YStep = yStep,
                XMax = totalLengthKm,
                YMin = yMin,
                YMax = yMax,
                Compact = compact,
                FontScale = fontScale,
                Fonts = fonts,
                TickMark = tickMark,
                LabelGap = labelGap,
                TitleInside = compact && !string.IsNullOrEmpty(title),
                PlotAreaRatio = (plotWidth * plotHeight) / (double)(widthPx * heightPx),
            };
        }

        private static bool BoxesIntersect(double[] left, double[] right)
        {
            return !(left[2] <= right[0] || right[2] <= left[0]
                || left[3] <= right[1] || right[3] <= left[1]);
        }

        private static double MapX(double distance, ChartLayout layout)
        {
            if (layout.XMax <= 0)
                return layout.Left;
            return layout.Left + (distance / layout.XMax) * layout.PlotWidth;
        }

        private static double MapY(double elevation, ChartLayout layout)
        {
            double span = layout.YMax - layout.YMin;
            if (span <= 0)
                return layout.BaselineY;
            return layout.Top + (layout.YMax - elevation) / span * layout.PlotHeight;
        }

        private static double[] CompactTitleBox(ChartLayout layout, string title,
            Endpoints endpoints)
        {
            if (string.IsNullOrEmpty(title) || !layout.TitleInside)
                return null;
            double titleFont = layout.Fonts.Title;
            double titleWidth = TextWidthPx(title, titleFont) + titleFont * 0.7;
            double boxHeight = titleFont * 1.18 + titleFont * 0.36;
            double plotLeft = layout.Left;
            double plotRight = layout.Left + layout.PlotWidth;
            double boxY = layout.Top + 6.0;
            double boxX = plotLeft + 6.0;
            double[] candidate = { boxX, boxY, boxX + titleWidth, boxY + boxHeight };
            double[] startBox = endpoints.Start.Box;
            if (BoxesIntersect(candidate, startBox))
            {
                double shiftedX = startBox[2] + 8.0;
                if (shiftedX + titleWidth <= plotRight - 6.0)
                    boxX = shiftedX;
            }
            double[] endBox = endpoints.End.Box;
            candidate = new[] { boxX, boxY, boxX + titleWidth, boxY + boxHeight };
            if (BoxesIntersect(candidate, endBox))
            {
                double altX = Math.Max(plotLeft + 6.0, endBox[0] - titleWidth - 8.0);
                if (!BoxesIntersect(
                        new[] { altX, boxY, altX + titleWidth, boxY + boxHeight },
                        startBox))
                    boxX = altX;
            }
            boxX = Math.Min(Math.Max(boxX, plotLeft + 6.0),
                Math.Max(plotLeft + 6.0, plotRight - titleWidth - 6.0));
            return new[] { boxX, boxY, boxX + titleWidth, boxY + boxHeight };
        }

        private static List<(double Cx, double LabelY)> CompactMarkerLayout(
            ChartLayout layout, List<Marker> markers, double[] titleBox, Endpoints endpoints)
        {
            var placements = new List<(double Cx, double LabelY)>();
            if (markers == null || markers.Count == 0)
                return placements;
            double fontPx = layout.Fonts.Marker;
            double rowHeight = fontPx * 1.28 + 4.0;
            double plotLeft = layout.Left;
            double plotRight = layout.Left + layout.PlotWidth;
            double baseline = layout.BaselineY;
            var occupied = new List<double[]>();
            if (titleBox != null)
            {
                occupied.Add(new[]
                {
                    titleBox[0] - 4.0, titleBox[1] - 2.0,
                    titleBox[2] + 4.0, titleBox[3] + 6.0,
                });
            }
            foreach (var endpoint in new[] { endpoints.Start, endpoints.End })
            {
                double[] box = endpoint.Box;
                occupied.Add(new[]
                {
                    box[0] - 4.0, box[1] - 4.0, box[2] + 4.0, box[3] + 4.0,
                });
            }
            foreach (var marker in markers)
            {
                double x = MapX(marker.DistanceKm, layout);
                double textWidth = TextWidthPx(marker.Label, fontPx);
                double halfWidth = textWidth * 0.5;
                double minCx = plotLeft + halfWidth + 6.0;
                double maxCx = Math.Max(minCx, plotRight - halfWidth - 6.0);
                double cx = Math.Min(Math.Max(x, minCx), maxCx);
                double chosenY = layout.Top + 8.0;
                for (int row = 0; row < 6; row++)
                {
                    double candidateY = layout.Top + 8.0 + row * rowHeight;
                    if (candidateY + fontPx > baseline - 14.0)
                        break;
                    double[] candidateBox =
                    {
                        cx - halfWidth - 4.0, candidateY - 2.0,
                        cx + halfWidth + 4.0, candidateY + fontPx + 2.0,
                    };
                    bool intersects = false;
                    foreach (var other in occupied)
                    {
                        if (BoxesIntersect(candidateBox, other))
                        {
                            intersects = true;
                            break;
                        }
                    }
                    if (!intersects)
                    {
                        chosenY = candidateY;
                        occupied.Add(candidateBox);
                        break;
                    }
                }
                placements.Add((cx, chosenY));
            }
            return placements;
        }

        private static Endpoints EndpointLabelBoxes(ChartLayout layout,
            List<List<(double Distance, double Elevation)>> runs, string startLabel,
            string endLabel)
        {
            double font = layout.Fonts.Endpoint;
            double padX = font * 0.42;
            double padY = font * 0.22;
            double boxHeight = font * 1.18 + 2.0 * padY;
            double plotLeft = layout.Left + 2.0;
            double plotRight = layout.Left + layout.PlotWidth - 2.0;
            double plotTop = layout.Top + 2.0;
            double plotBottom = layout.BaselineY - 2.0;
            double gap = Math.Max(5.0, font * 0.14);

            double[] Clamp(double[] box)
            {
                double width = box[2] - box[0];
                double height = box[3] - box[1];
                double x = Math.Min(Math.Max(box[0], plotLeft), plotRight - width);
                double y = Math.Min(Math.Max(box[1], plotTop), plotBottom - height);
                return new[] { x, y, x + width, y + height };
            }

            double startX = MapX(runs[0][0].Distance, layout);
            double startY = MapY(runs[0][0].Elevation, layout);
            double endX = MapX(runs[runs.Count - 1][runs[runs.Count - 1].Count - 1].Distance,
                layout);
            double endY = MapY(runs[runs.Count - 1][runs[runs.Count - 1].Count - 1].Elevation,
                layout);
            double startWidth = TextWidthPx(startLabel, font) + 2.0 * padX;
            double endWidth = TextWidthPx(endLabel, font) + 2.0 * padX;

            double[] startBox = Clamp(new[]
            {
                startX - startWidth - gap, startY - gap - boxHeight,
                startX - gap, startY - gap,
            });
            double[] endBox = Clamp(new[]
            {
                endX + gap, endY - gap - boxHeight,
                endX + gap + endWidth, endY - gap,
            });
            if (BoxesIntersect(startBox, endBox))
            {
                startBox = Clamp(new[]
                {
                    startBox[0], startBox[1] - boxHeight - gap,
                    startBox[2], startBox[3] - boxHeight - gap,
                });
                if (BoxesIntersect(startBox, endBox))
                {
                    endBox = Clamp(new[]
                    {
                        endBox[0], endBox[1] + boxHeight + gap,
                        endBox[2], endBox[3] + boxHeight + gap,
                    });
                }
            }

            bool safe = startBox[0] >= layout.Left
                && startBox[2] <= layout.Left + layout.PlotWidth
                && endBox[0] >= layout.Left
                && endBox[2] <= layout.Left + layout.PlotWidth
                && startBox[1] >= layout.Top
                && startBox[3] <= layout.BaselineY
                && endBox[1] >= layout.Top
                && endBox[3] <= layout.BaselineY
                && !BoxesIntersect(startBox, endBox);

            return new Endpoints
            {
                Start = new EndpointLabel
                {
                    Text = startLabel,
                    Box = startBox,
                    Point = new[] { startX, startY },
                },
                End = new EndpointLabel
                {
                    Text = endLabel,
                    Box = endBox,
                    Point = new[] { endX, endY },
                },
                Safe = safe,
            };
        }

        // ------------------------------------------------------------------
        // SVG renderer
        // ------------------------------------------------------------------

        private static string F2(double value)
        {
            return value.ToString("F2", CultureInfo.InvariantCulture);
        }

        private static string XmlEscape(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;
            return text.Replace("&", "&amp;").Replace(">", "&gt;").Replace("<", "&lt;");
        }

        private static JsonObject EndpointToJson(EndpointLabel endpoint)
        {
            return new JsonObject
            {
                ["text"] = JsonValue.Create(endpoint.Text),
                ["box"] = DoubleArrayNode(endpoint.Box),
                ["capsule"] = JsonValue.Create(true),
                ["point"] = DoubleArrayNode(endpoint.Point),
            };
        }

        private static JsonArray DoubleArrayNode(double[] values)
        {
            var array = new JsonArray();
            foreach (double value in values)
                array.Add(JsonValue.Create(value));
            return array;
        }

        private static string RenderProfileSvg(double[] distances, double[] elevations,
            double totalLengthKm, List<Marker> markers, int widthPx, int heightPx,
            string title, string startLabel, string endLabel, ColourStyle style, bool compact,
            double fontScale)
        {
            if (!double.IsFinite(totalLengthKm) || totalLengthKm <= 0)
                throw new TerrainProfileException(
                    "total_length_km must be a finite number greater than zero");
            if (distances == null || elevations == null || distances.Length < 2
                || distances.Length != elevations.Length)
                throw new TerrainProfileException(
                    "samples must be an array with at least two points");
            if (Math.Abs(distances[distances.Length - 1] - totalLengthKm) > 1e-6)
                throw new TerrainProfileException(string.Format(CultureInfo.InvariantCulture,
                    "samples end at {0} km but total_length_km is {1}",
                    distances[distances.Length - 1].ToString("G6", CultureInfo.InvariantCulture),
                    totalLengthKm.ToString("G6", CultureInfo.InvariantCulture)));
            int finiteCount = 0;
            foreach (double elevation in elevations)
            {
                if (double.IsFinite(elevation))
                    finiteCount++;
            }
            if (finiteCount < 2)
                throw new TerrainProfileException(
                    "at least two finite elevation samples are required");

            if (title != null && title.Trim().Length == 0)
                title = null;
            if (!string.IsNullOrEmpty(title))
                title = title.Trim();

            ChartLayout layout = BuildLayout(distances, elevations, totalLengthKm,
                widthPx, heightPx, title, compact, fontScale);
            var runs = ValidRuns(distances, elevations);
            Endpoints endpoints = EndpointLabelBoxes(layout, runs, startLabel, endLabel);
            FontSizes fonts = layout.Fonts;
            double baseline = layout.BaselineY;
            double plotLeft = layout.Left;
            double plotRight = layout.Left + layout.PlotWidth;
            var parts = new List<string>();

            parts.Add(string.Format(CultureInfo.InvariantCulture,
                "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{0}\" height=\"{1}\" "
                + "viewBox=\"0 0 {0} {1}\" role=\"img\">", widthPx, heightPx));
            parts.Add("<!-- Generated by GeoCarto-Pro terrain_profile (publication card) -->");
            if (!string.IsNullOrEmpty(title))
                parts.Add("<title>" + XmlEscape(title) + "</title>");
            parts.Add(string.Format(CultureInfo.InvariantCulture,
                "<rect width=\"100%\" height=\"100%\" fill=\"{0}\"/>",
                RgbHex(style.Background)));

            var stops = new StringBuilder();
            foreach (var stop in style.GradientStops)
            {
                stops.Append(string.Format(CultureInfo.InvariantCulture,
                    "<stop offset=\"{0}%\" stop-color=\"{1}\"/>",
                    F2(stop.Position * 100.0), RgbHex(stop.Color)));
            }
            parts.Add("<defs><linearGradient id=\"terrain-fill\" x1=\"0\" y1=\"0\" "
                + "x2=\"0\" y2=\"1\">" + stops + "</linearGradient></defs>");

            if (!string.IsNullOrEmpty(title) && !layout.TitleInside)
            {
                parts.Add(string.Format(CultureInfo.InvariantCulture,
                    "<text x=\"{0}\" y=\"{1}\" font-family=\"Arial, Helvetica, sans-serif\" "
                    + "font-size=\"{2}\" font-weight=\"600\" fill=\"{3}\">{4}</text>",
                    F2(plotLeft), F2(fonts.Title * 1.05), F2(fonts.Title),
                    RgbHex(style.Text), XmlEscape(title)));
            }

            foreach (double tick in layout.YTicks)
            {
                double y = MapY(tick, layout);
                parts.Add(string.Format(CultureInfo.InvariantCulture,
                    "<line x1=\"{0}\" y1=\"{1}\" x2=\"{2}\" y2=\"{1}\" stroke=\"{3}\" "
                    + "stroke-width=\"1\"/>",
                    F2(plotLeft), F2(y), F2(plotRight), RgbHex(style.Grid)));
            }

            foreach (var run in runs)
            {
                if (run.Count < 2)
                    continue;
                var polygon = new List<string>();
                polygon.Add(F2(MapX(run[0].Distance, layout)) + "," + F2(baseline));
                foreach (var point in run)
                {
                    polygon.Add(F2(MapX(point.Distance, layout)) + ","
                        + F2(MapY(point.Elevation, layout)));
                }
                polygon.Add(F2(MapX(run[run.Count - 1].Distance, layout)) + ","
                    + F2(baseline));
                parts.Add(string.Format(CultureInfo.InvariantCulture,
                    "<polygon points=\"{0}\" fill=\"url(#terrain-fill)\" stroke=\"none\"/>",
                    string.Join(" ", polygon)));
            }

            foreach (var run in runs)
            {
                if (run.Count < 2)
                    continue;
                var points = new List<string>();
                foreach (var point in run)
                {
                    points.Add(F2(MapX(point.Distance, layout)) + " "
                        + F2(MapY(point.Elevation, layout)));
                }
                string path = "M " + string.Join(" L ", points);
                parts.Add(string.Format(CultureInfo.InvariantCulture,
                    "<path d=\"{0}\" fill=\"none\" stroke=\"{1}\" stroke-width=\"1.9\" "
                    + "stroke-linejoin=\"round\" stroke-linecap=\"round\"/>",
                    path, RgbHex(style.Line)));
            }

            foreach (var run in runs)
            {
                if (run.Count != 1)
                    continue;
                parts.Add(string.Format(CultureInfo.InvariantCulture,
                    "<circle cx=\"{0}\" cy=\"{1}\" r=\"2.6\" fill=\"{2}\"/>",
                    F2(MapX(run[0].Distance, layout)),
                    F2(MapY(run[0].Elevation, layout)), RgbHex(style.Line)));
            }

            string axisColor = RgbHex(style.Axis);
            parts.Add(string.Format(CultureInfo.InvariantCulture,
                "<line x1=\"{0}\" y1=\"{1}\" x2=\"{0}\" y2=\"{2}\" stroke=\"{3}\" "
                + "stroke-width=\"1.2\"/>",
                F2(plotLeft), F2(layout.Top), F2(baseline), axisColor));
            parts.Add(string.Format(CultureInfo.InvariantCulture,
                "<line x1=\"{0}\" y1=\"{1}\" x2=\"{2}\" y2=\"{1}\" stroke=\"{3}\" "
                + "stroke-width=\"1.2\"/>",
                F2(plotLeft), F2(baseline), F2(plotRight), axisColor));

            double tickMark = layout.TickMark;
            foreach (double tick in layout.YTicks)
            {
                double y = MapY(tick, layout);
                parts.Add(string.Format(CultureInfo.InvariantCulture,
                    "<line x1=\"{0}\" y1=\"{1}\" x2=\"{2}\" y2=\"{1}\" stroke=\"{3}\" "
                    + "stroke-width=\"1.2\"/>",
                    F2(plotLeft - tickMark), F2(y), F2(plotLeft), axisColor));
                parts.Add(string.Format(CultureInfo.InvariantCulture,
                    "<text x=\"{0}\" y=\"{1}\" text-anchor=\"end\" "
                    + "font-family=\"Arial, Helvetica, sans-serif\" font-size=\"{2}\" "
                    + "fill=\"{3}\">{4}</text>",
                    F2(plotLeft - layout.LabelGap), F2(y + fonts.Tick * 0.35),
                    F2(fonts.Tick), RgbHex(style.Muted),
                    FormatTick(tick, layout.YStep)));
            }

            foreach (double tick in layout.XTicks)
            {
                double x = MapX(tick, layout);
                parts.Add(string.Format(CultureInfo.InvariantCulture,
                    "<line x1=\"{0}\" y1=\"{1}\" x2=\"{0}\" y2=\"{2}\" stroke=\"{3}\" "
                    + "stroke-width=\"1.2\"/>",
                    F2(x), F2(baseline), F2(baseline + tickMark), axisColor));
                parts.Add(string.Format(CultureInfo.InvariantCulture,
                    "<text x=\"{0}\" y=\"{1}\" text-anchor=\"middle\" "
                    + "font-family=\"Arial, Helvetica, sans-serif\" font-size=\"{2}\" "
                    + "fill=\"{3}\">{4}</text>",
                    F2(x), F2(baseline + tickMark + fonts.Tick * 0.85),
                    F2(fonts.Tick), RgbHex(style.Muted),
                    FormatTick(tick, layout.XStep)));
            }

            string halo = " stroke=\"#FFFFFF\" stroke-width=\""
                + F2(Math.Max(2.0, fonts.Unit * 0.18))
                + "\" paint-order=\"stroke\" stroke-linejoin=\"round\"";
            double unitX;
            if (compact)
            {
                parts.Add(string.Format(CultureInfo.InvariantCulture,
                    "<text x=\"{0}\" y=\"{1}\" text-anchor=\"end\" "
                    + "font-family=\"Arial, Helvetica, sans-serif\" font-size=\"{2}\" "
                    + "fill=\"{3}\"{4}>Distance (km)</text>",
                    F2(plotRight - 4.0), F2(baseline - 6.0), F2(fonts.Unit),
                    RgbHex(style.Muted), halo));
                unitX = fonts.Unit * 0.75;
            }
            else
            {
                parts.Add(string.Format(CultureInfo.InvariantCulture,
                    "<text x=\"{0}\" y=\"{1}\" text-anchor=\"end\" "
                    + "font-family=\"Arial, Helvetica, sans-serif\" font-size=\"{2}\" "
                    + "fill=\"{3}\">Distance (km)</text>",
                    F2(plotRight), F2(heightPx - 9.0), F2(fonts.Unit),
                    RgbHex(style.Muted)));
                unitX = 16.0;
            }
            double unitY = layout.Top + layout.PlotHeight * 0.5;
            parts.Add(string.Format(CultureInfo.InvariantCulture,
                "<text x=\"{0}\" y=\"{1}\" text-anchor=\"middle\" "
                + "transform=\"rotate(-90 {0} {1})\" "
                + "font-family=\"Arial, Helvetica, sans-serif\" font-size=\"{2}\" "
                + "fill=\"{3}\">Elevation (m)</text>",
                F2(unitX), F2(unitY), F2(fonts.Unit), RgbHex(style.Muted)));

            double[] titleBox = CompactTitleBox(layout, title, endpoints);
            var compactMarkers = compact
                ? CompactMarkerLayout(layout, markers, titleBox, endpoints)
                : new List<(double Cx, double LabelY)>();

            for (int index = 0; index < markers.Count; index++)
            {
                Marker marker = markers[index];
                double x = MapX(marker.DistanceKm, layout);
                double? elevation = ElevationAt(distances, elevations, marker.DistanceKm);
                parts.Add(string.Format(CultureInfo.InvariantCulture,
                    "<line x1=\"{0}\" y1=\"{1}\" x2=\"{0}\" y2=\"{2}\" stroke=\"{3}\" "
                    + "stroke-width=\"1\" stroke-dasharray=\"5 4\" opacity=\"0.75\"/>",
                    F2(x), F2(layout.Top), F2(baseline), RgbHex(style.Marker)));
                if (elevation.HasValue)
                {
                    parts.Add(string.Format(CultureInfo.InvariantCulture,
                        "<circle cx=\"{0}\" cy=\"{1}\" r=\"3.2\" fill=\"{2}\" stroke=\"{3}\" "
                        + "stroke-width=\"1.2\"/>",
                        F2(x), F2(MapY(elevation.Value, layout)), RgbHex(style.Marker),
                        RgbHex(style.Background)));
                }
                string markerHalo = " stroke=\"#FFFFFF\" stroke-width=\""
                    + F2(Math.Max(2.0, fonts.Marker * 0.22))
                    + "\" paint-order=\"stroke\" stroke-linejoin=\"round\"";
                if (compact)
                {
                    var placement = compactMarkers[index];
                    parts.Add(string.Format(CultureInfo.InvariantCulture,
                        "<text x=\"{0}\" y=\"{1}\" text-anchor=\"middle\" "
                        + "font-family=\"Arial, Helvetica, sans-serif\" "
                        + "font-size=\"{2}\" font-weight=\"600\" fill=\"{3}\"{4}>{5}</text>",
                        F2(placement.Cx), F2(placement.LabelY + fonts.Marker * 0.85),
                        F2(fonts.Marker), RgbHex(style.Marker), markerHalo,
                        XmlEscape(marker.Label)));
                }
                else
                {
                    string anchor = "middle";
                    if (x < plotLeft + 40.0)
                        anchor = "start";
                    else if (x > plotRight - 40.0)
                        anchor = "end";
                    parts.Add(string.Format(CultureInfo.InvariantCulture,
                        "<text x=\"{0}\" y=\"{1}\" text-anchor=\"{2}\" "
                        + "font-family=\"Arial, Helvetica, sans-serif\" font-size=\"{3}\" "
                        + "font-weight=\"600\" fill=\"{4}\"{5}>{6}</text>",
                        F2(x), F2(layout.Top - 8.0), anchor, F2(fonts.Marker),
                        RgbHex(style.Marker), markerHalo, XmlEscape(marker.Label)));
                }
            }

            foreach (var endpoint in new[] { endpoints.Start, endpoints.End })
            {
                double[] box = endpoint.Box;
                double width = box[2] - box[0];
                double height = box[3] - box[1];
                double radius = Math.Min(height * 0.48, width * 0.35);
                parts.Add(string.Format(CultureInfo.InvariantCulture,
                    "<rect x=\"{0}\" y=\"{1}\" width=\"{2}\" height=\"{3}\" rx=\"{4}\" "
                    + "fill=\"#FFFFFF\" fill-opacity=\"0.97\" stroke=\"{5}\" "
                    + "stroke-width=\"0.9\"/>",
                    F2(box[0]), F2(box[1]), F2(width), F2(height), F2(radius),
                    RgbHex(style.Line)));
                parts.Add(string.Format(CultureInfo.InvariantCulture,
                    "<text x=\"{0}\" y=\"{1}\" text-anchor=\"middle\" "
                    + "font-family=\"Arial, Helvetica, sans-serif\" font-size=\"{2}\" "
                    + "font-weight=\"700\" fill=\"{3}\">{4}</text>",
                    F2((box[0] + box[2]) * 0.5),
                    F2((box[1] + box[3]) * 0.5 + fonts.Endpoint * 0.35),
                    F2(fonts.Endpoint), RgbHex(style.Line), XmlEscape(endpoint.Text)));
            }

            foreach (var endpoint in new[] { endpoints.Start, endpoints.End })
            {
                parts.Add(string.Format(CultureInfo.InvariantCulture,
                    "<circle cx=\"{0}\" cy=\"{1}\" r=\"3.4\" fill=\"{2}\"/>",
                    F2(endpoint.Point[0]), F2(endpoint.Point[1]), RgbHex(style.Line)));
            }

            if (titleBox != null)
            {
                double titleFont = fonts.Title;
                double boxX = titleBox[0];
                double boxY = titleBox[1];
                double titleWidth = titleBox[2] - titleBox[0];
                double boxHeight = titleBox[3] - titleBox[1];
                parts.Add(string.Format(CultureInfo.InvariantCulture,
                    "<rect x=\"{0}\" y=\"{1}\" width=\"{2}\" height=\"{3}\" rx=\"{4}\" "
                    + "fill=\"#FFFFFF\" fill-opacity=\"0.95\" stroke=\"{5}\" "
                    + "stroke-width=\"0.7\"/>",
                    F2(boxX), F2(boxY), F2(titleWidth), F2(boxHeight),
                    F2(boxHeight * 0.24), RgbHex(style.Grid)));
                parts.Add(string.Format(CultureInfo.InvariantCulture,
                    "<text x=\"{0}\" y=\"{1}\" "
                    + "font-family=\"Arial, Helvetica, sans-serif\" "
                    + "font-size=\"{2}\" font-weight=\"600\" fill=\"{3}\">{4}</text>",
                    F2(boxX + titleFont * 0.35),
                    F2(boxY + boxHeight * 0.5 + titleFont * 0.34),
                    F2(titleFont), RgbHex(style.Text), XmlEscape(title)));
            }

            parts.Add("</svg>");
            return string.Join("\n", parts) + "\n";
        }

        // ------------------------------------------------------------------
        // Atomic text output
        // ------------------------------------------------------------------

        private static string AtomicWriteText(string path, string text)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            string name = Path.GetFileName(path);
            string temporary = Path.Combine(directory ?? string.Empty,
                "." + name + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture)
                + ".tmp");
            try
            {
                File.WriteAllText(temporary, text, new UTF8Encoding(false));
                File.Move(temporary, path, true);
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    try
                    {
                        File.Delete(temporary);
                    }
                    catch
                    {
                        // best-effort cleanup
                    }
                }
            }
            return path;
        }

        // ------------------------------------------------------------------
        // DEM raster readers (pure C#: ESRI ASCII + classic single-band GeoTIFF)
        // ------------------------------------------------------------------

        private sealed class SampledRaster
        {
            public int Rows;
            public int Cols;
            public double[] Values;

            public double At(int row, int col)
            {
                return Values[row * Cols + col];
            }
        }

        private abstract class DemRaster : IDisposable
        {
            public int Rows;
            public int Cols;
            public double[] GeoTransform;
            public double? NoData;
            public string CrsLabel;
            public int? Epsg;
            public bool? Geographic;
            public string FormatName;

            public abstract SampledRaster ReadWindow(int xOff, int yOff, int xSize, int ySize);

            public virtual void Dispose()
            {
            }
        }

        private sealed class DemProfile
        {
            public double[] X;
            public double[] Y;
            public double[] DistancesKm;
            public double[] ElevationsM;
            public double TotalLengthKm;
            public string Mode;
            public string Source;
            public string Crs;
            public string DistanceBasis;
            public List<string> Warnings;
        }

        private static bool TryParseDoubleToken(string token, out double value)
        {
            if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture,
                    out value))
                return true;
            if (string.Equals(token, "nan", StringComparison.OrdinalIgnoreCase))
            {
                value = double.NaN;
                return true;
            }
            if (string.Equals(token, "inf", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "+inf", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "infinity", StringComparison.OrdinalIgnoreCase))
            {
                value = double.PositiveInfinity;
                return true;
            }
            if (string.Equals(token, "-inf", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "-infinity", StringComparison.OrdinalIgnoreCase))
            {
                value = double.NegativeInfinity;
                return true;
            }
            value = 0.0;
            return false;
        }

        private sealed class TokenReader
        {
            private readonly TextReader _reader;
            private string _peeked;
            private bool _hasPeeked;
            private readonly StringBuilder _buffer = new StringBuilder();

            public TokenReader(TextReader reader)
            {
                _reader = reader;
            }

            public string Peek()
            {
                if (!_hasPeeked)
                {
                    _peeked = ReadToken();
                    _hasPeeked = true;
                }
                return _peeked;
            }

            public string Next()
            {
                if (_hasPeeked)
                {
                    _hasPeeked = false;
                    string token = _peeked;
                    _peeked = null;
                    return token;
                }
                return ReadToken();
            }

            private string ReadToken()
            {
                int character;
                while ((character = _reader.Read()) >= 0
                       && char.IsWhiteSpace((char)character))
                {
                }
                if (character < 0)
                    return null;
                _buffer.Clear();
                while (character >= 0 && !char.IsWhiteSpace((char)character))
                {
                    _buffer.Append((char)character);
                    character = _reader.Read();
                }
                return _buffer.ToString();
            }
        }

        private sealed class AscHeader
        {
            public int Rows;
            public int Cols;
            public double[] GeoTransform;
            public double? NoData;
        }

        private static bool IsAscHeaderKeyword(string token)
        {
            switch (token.ToLowerInvariant())
            {
                case "ncols":
                case "nrows":
                case "xllcorner":
                case "yllcorner":
                case "xllcenter":
                case "yllcenter":
                case "cellsize":
                case "nodata_value":
                    return true;
                default:
                    return false;
            }
        }

        private static AscHeader ParseAscHeader(TokenReader tokens, string path)
        {
            int cols = 0;
            int rows = 0;
            double cellsize = 0.0;
            bool hasCellsize = false;
            bool hasXCorner = false;
            bool hasYCorner = false;
            bool hasXCenter = false;
            bool hasYCenter = false;
            double xCorner = 0.0;
            double yCorner = 0.0;
            double xCenter = 0.0;
            double yCenter = 0.0;
            bool hasNoData = false;
            double noData = 0.0;
            bool sawHeader = false;

            while (true)
            {
                string token = tokens.Peek();
                if (token == null)
                {
                    if (!sawHeader)
                        throw new TerrainProfileException("DEM " + path
                            + ": unsupported raster format; the pure-C# TerrainProfile reads "
                            + "single-band GeoTIFF (none/LZW/Deflate/PackBits; strip or tile) "
                            + "and ESRI ASCII grids (.asc)");
                    throw new TerrainProfileException("DEM " + path
                        + ": ESRI ASCII grid header is not followed by grid values");
                }
                if (!IsAscHeaderKeyword(token))
                {
                    if (!sawHeader)
                        throw new TerrainProfileException("DEM " + path
                            + ": unsupported raster format; the pure-C# TerrainProfile reads "
                            + "single-band GeoTIFF (none/LZW/Deflate/PackBits; strip or tile) "
                            + "and ESRI ASCII grids (.asc)");
                    break;
                }
                sawHeader = true;
                tokens.Next();
                string valueToken = tokens.Next();
                if (valueToken == null)
                    throw new TerrainProfileException("DEM " + path
                        + ": ESRI ASCII grid header keyword '" + token + "' has no value");
                string key = token.ToLowerInvariant();
                if (key == "ncols" || key == "nrows")
                {
                    if (!TryParseDoubleToken(valueToken, out double parsed)
                        || !double.IsFinite(parsed) || Math.Truncate(parsed) != parsed
                        || parsed < 1 || parsed > int.MaxValue)
                        throw new TerrainProfileException("DEM " + path
                            + ": invalid ESRI ASCII grid " + key + " value '" + valueToken
                            + "'");
                    if (key == "ncols")
                        cols = (int)parsed;
                    else
                        rows = (int)parsed;
                }
                else if (key == "cellsize")
                {
                    if (!TryParseDoubleToken(valueToken, out double parsed)
                        || !double.IsFinite(parsed) || parsed <= 0)
                        throw new TerrainProfileException("DEM " + path
                            + ": invalid ESRI ASCII grid cellsize '" + valueToken + "'");
                    cellsize = parsed;
                    hasCellsize = true;
                }
                else if (key == "nodata_value")
                {
                    if (!TryParseDoubleToken(valueToken, out double parsed))
                        throw new TerrainProfileException("DEM " + path
                            + ": invalid ESRI ASCII grid nodata_value '" + valueToken + "'");
                    noData = parsed;
                    hasNoData = true;
                }
                else
                {
                    if (!TryParseDoubleToken(valueToken, out double parsed)
                        || !double.IsFinite(parsed))
                        throw new TerrainProfileException("DEM " + path
                            + ": invalid ESRI ASCII grid " + key + " value '" + valueToken
                            + "'");
                    if (key == "xllcorner")
                    {
                        xCorner = parsed;
                        hasXCorner = true;
                    }
                    else if (key == "yllcorner")
                    {
                        yCorner = parsed;
                        hasYCorner = true;
                    }
                    else if (key == "xllcenter")
                    {
                        xCenter = parsed;
                        hasXCenter = true;
                    }
                    else if (key == "yllcenter")
                    {
                        yCenter = parsed;
                        hasYCenter = true;
                    }
                }
            }

            if (cols <= 0 || rows <= 0 || !hasCellsize
                || !(hasXCorner || hasXCenter) || !(hasYCorner || hasYCenter))
                throw new TerrainProfileException("DEM " + path
                    + ": ESRI ASCII grid header is missing required fields");
            double xll = hasXCorner ? xCorner : xCenter - cellsize * 0.5;
            double yll = hasYCorner ? yCorner : yCenter - cellsize * 0.5;
            double top = yll + (double)rows * cellsize;
            double[] geotransform = { xll, cellsize, 0.0, top, 0.0, -cellsize };
            foreach (double value in geotransform)
            {
                if (!double.IsFinite(value))
                    throw new TerrainProfileException("DEM " + path
                        + ": ESRI ASCII grid has a non-finite geotransform");
            }
            return new AscHeader
            {
                Rows = rows,
                Cols = cols,
                GeoTransform = geotransform,
                NoData = hasNoData ? (double?)noData : null,
            };
        }

        private static void ParseWktCrs(string wkt, out string label, out int? epsg,
            out bool? geographic)
        {
            label = null;
            epsg = null;
            geographic = null;
            if (string.IsNullOrWhiteSpace(wkt))
                return;
            bool projected = Regex.IsMatch(wkt, @"\b(PROJCS|PROJCRS)\b",
                RegexOptions.IgnoreCase);
            bool geog = Regex.IsMatch(wkt, @"\b(GEOGCS|GEOGCRS)\b",
                RegexOptions.IgnoreCase);
            if (projected)
                geographic = false;
            else if (geog)
                geographic = true;

            MatchCollection matches = Regex.Matches(wkt,
                @"AUTHORITY\s*\[\s*""EPSG""\s*,\s*""(\d+)""\s*\]",
                RegexOptions.IgnoreCase);
            if (matches.Count == 0)
                matches = Regex.Matches(wkt, @"ID\s*\[\s*""EPSG""\s*,\s*(\d+)\s*\]",
                    RegexOptions.IgnoreCase);
            if (matches.Count > 0)
            {
                Match last = matches[matches.Count - 1];
                if (int.TryParse(last.Groups[1].Value, NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out int code))
                {
                    epsg = code;
                    label = "EPSG:" + code.ToString(CultureInfo.InvariantCulture);
                }
            }
            if (label == null)
            {
                Match nameMatch = Regex.Match(wkt,
                    @"^\s*(?:PROJCS|GEOGCS|PROJCRS|GEOGCRS)\s*\[\s*""([^""]+)""",
                    RegexOptions.IgnoreCase);
                if (nameMatch.Success)
                    label = nameMatch.Groups[1].Value;
            }
        }

        private sealed class AsciiGridRaster : DemRaster
        {
            private string _path;

            public static AsciiGridRaster Open(string path)
            {
                AscHeader header;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                           FileShare.Read))
                using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                {
                    var tokens = new TokenReader(reader);
                    header = ParseAscHeader(tokens, path);
                }
                var raster = new AsciiGridRaster
                {
                    _path = path,
                    Rows = header.Rows,
                    Cols = header.Cols,
                    GeoTransform = header.GeoTransform,
                    NoData = header.NoData,
                    FormatName = "ESRI ASCII grid",
                };
                string prjPath = Path.ChangeExtension(path, ".prj");
                if (File.Exists(prjPath))
                {
                    try
                    {
                        string wkt = File.ReadAllText(prjPath);
                        ParseWktCrs(wkt, out string label, out int? epsg,
                            out bool? geographic);
                        raster.CrsLabel = label;
                        raster.Epsg = epsg;
                        raster.Geographic = geographic;
                    }
                    catch
                    {
                        // unreadable sidecar is treated as absent
                    }
                }
                return raster;
            }

            public override SampledRaster ReadWindow(int xOff, int yOff, int xSize, int ySize)
            {
                using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Read,
                           FileShare.Read))
                using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                {
                    var tokens = new TokenReader(reader);
                    AscHeader header = ParseAscHeader(tokens, _path);
                    var raster = new SampledRaster
                    {
                        Rows = ySize,
                        Cols = xSize,
                        Values = new double[xSize * ySize],
                    };
                    int lastNeeded = (yOff + ySize - 1) * header.Cols + (xOff + xSize - 1);
                    for (int index = 0; index <= lastNeeded; index++)
                    {
                        string token = tokens.Next();
                        if (token == null)
                            throw new TerrainProfileException("DEM " + _path
                                + ": ended before all ESRI ASCII grid cells were read");
                        if (!TryParseDoubleToken(token, out double value))
                            throw new TerrainProfileException("DEM " + _path
                                + ": non-numeric ESRI ASCII grid value '" + token + "'");
                        int row = index / header.Cols;
                        int col = index % header.Cols;
                        if (row >= yOff && row < yOff + ySize
                            && col >= xOff && col < xOff + xSize)
                            raster.Values[(row - yOff) * xSize + (col - xOff)] = value;
                    }
                    return raster;
                }
            }
        }

        private sealed class TiffEntry
        {
            public ushort Tag;
            public ushort Type;
            public uint Count;
            public byte[] Field;
        }

        private sealed class TiffRaster : DemRaster
        {
            private string _path;
            private long[] _stripOffsets;
            private long[] _stripByteCounts;
            private int _rowsPerStrip;
            private bool _tiled;
            private int _tileWidth;
            private int _tileLength;
            private long[] _tileOffsets;
            private long[] _tileByteCounts;
            private int _compression;
            private int _predictor;
            private int _bits;
            private int _sampleFormat;
            private int _bytesPerSample;
            private bool _littleEndian;

            private static ushort ReadU16(byte[] data, int offset, bool littleEndian)
            {
                return littleEndian
                    ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2))
                    : BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset, 2));
            }

            private static uint ReadU32(byte[] data, int offset, bool littleEndian)
            {
                return littleEndian
                    ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4))
                    : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
            }

            private static byte[] ReadExactly(Stream stream, int count)
            {
                byte[] buffer = new byte[count];
                int total = 0;
                while (total < count)
                {
                    int read = stream.Read(buffer, total, count - total);
                    if (read <= 0)
                        throw new EndOfStreamException("unexpected end of DEM file");
                    total += read;
                }
                return buffer;
            }

            private static int TiffTypeSize(ushort type)
            {
                switch (type)
                {
                    case 1: return 1;
                    case 2: return 1;
                    case 3: return 2;
                    case 4: return 4;
                    case 5: return 8;
                    case 6: return 1;
                    case 7: return 1;
                    case 8: return 2;
                    case 9: return 4;
                    case 10: return 8;
                    case 11: return 4;
                    case 12: return 8;
                    case 13: return 4;
                    default: return 0;
                }
            }

            private static byte[] GetEntryBytes(TiffEntry entry, FileStream stream,
                bool littleEndian, string path)
            {
                int typeSize = TiffTypeSize(entry.Type);
                if (typeSize <= 0)
                    throw new TerrainProfileException("DEM " + path
                        + ": unsupported TIFF field type " + entry.Type + " for tag "
                        + entry.Tag);
                long total = (long)typeSize * entry.Count;
                if (total < 0 || total > int.MaxValue)
                    throw new TerrainProfileException("DEM " + path
                        + ": malformed TIFF tag " + entry.Tag + " (value too large)");
                if (total <= 4)
                {
                    byte[] inline = new byte[total];
                    Array.Copy(entry.Field, 0, inline, 0, (int)total);
                    return inline;
                }
                uint offset = ReadU32(entry.Field, 0, littleEndian);
                if ((long)offset + total > stream.Length)
                    throw new TerrainProfileException("DEM " + path
                        + ": malformed TIFF tag " + entry.Tag
                        + " (value lies outside the file)");
                stream.Seek(offset, SeekOrigin.Begin);
                return ReadExactly(stream, (int)total);
            }

            private static long[] DecodeTiffUInts(TiffEntry entry, byte[] data,
                bool littleEndian, string path)
            {
                if (entry.Count > int.MaxValue)
                    throw new TerrainProfileException("DEM " + path
                        + ": malformed TIFF tag " + entry.Tag);
                int count = (int)entry.Count;
                var result = new long[count];
                int position = 0;
                switch (entry.Type)
                {
                    case 1:
                        for (int index = 0; index < count; index++)
                            result[index] = data[position++];
                        break;
                    case 3:
                        for (int index = 0; index < count; index++)
                        {
                            result[index] = ReadU16(data, position, littleEndian);
                            position += 2;
                        }
                        break;
                    case 4:
                    case 13:
                        for (int index = 0; index < count; index++)
                        {
                            result[index] = ReadU32(data, position, littleEndian);
                            position += 4;
                        }
                        break;
                    default:
                        throw new TerrainProfileException("DEM " + path
                            + ": unsupported TIFF integer type " + entry.Type + " for tag "
                            + entry.Tag);
                }
                return result;
            }

            private static double[] DecodeTiffDoubles(TiffEntry entry, byte[] data,
                bool littleEndian, string path)
            {
                if (entry.Count > int.MaxValue)
                    throw new TerrainProfileException("DEM " + path
                        + ": malformed TIFF tag " + entry.Tag);
                int count = (int)entry.Count;
                var result = new double[count];
                int position = 0;
                switch (entry.Type)
                {
                    case 12:
                        for (int index = 0; index < count; index++)
                        {
                            result[index] = littleEndian
                                ? BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(position, 8))
                                : BinaryPrimitives.ReadDoubleBigEndian(data.AsSpan(position, 8));
                            position += 8;
                        }
                        break;
                    case 11:
                        for (int index = 0; index < count; index++)
                        {
                            result[index] = littleEndian
                                ? BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(position, 4))
                                : BinaryPrimitives.ReadSingleBigEndian(data.AsSpan(position, 4));
                            position += 4;
                        }
                        break;
                    case 5:
                        for (int index = 0; index < count; index++)
                        {
                            uint numerator = ReadU32(data, position, littleEndian);
                            uint denominator = ReadU32(data, position + 4, littleEndian);
                            result[index] = denominator == 0
                                ? double.NaN
                                : (double)numerator / denominator;
                            position += 8;
                        }
                        break;
                    case 10:
                        for (int index = 0; index < count; index++)
                        {
                            int numerator = (int)ReadU32(data, position, littleEndian);
                            int denominator = (int)ReadU32(data, position + 4, littleEndian);
                            result[index] = denominator == 0
                                ? double.NaN
                                : (double)numerator / denominator;
                            position += 8;
                        }
                        break;
                    default:
                        throw new TerrainProfileException("DEM " + path
                            + ": unsupported TIFF floating type " + entry.Type + " for tag "
                            + entry.Tag);
                }
                return result;
            }

            private static string DecodeTiffAscii(byte[] data, uint count)
            {
                int length = data.Length;
                if (count < length)
                    length = (int)count;
                int nul = Array.IndexOf(data, (byte)0, 0, length);
                if (nul >= 0)
                    length = nul;
                return Encoding.ASCII.GetString(data, 0, length);
            }

            public static TiffRaster Open(string path)
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                           FileShare.Read))
                {
                    byte[] header = ReadExactly(stream, 8);
                    bool littleEndian;
                    if (header[0] == (byte)'I' && header[1] == (byte)'I')
                        littleEndian = true;
                    else if (header[0] == (byte)'M' && header[1] == (byte)'M')
                        littleEndian = false;
                    else
                        throw new TerrainProfileException("DEM " + path
                            + ": unsupported raster format; the pure-C# TerrainProfile reads "
                            + "single-band GeoTIFF (none/LZW/Deflate/PackBits; strip or tile) "
                            + "and ESRI ASCII grids (.asc)");
                    ushort magic = ReadU16(header, 2, littleEndian);
                    if (magic == 43)
                        throw new TerrainProfileException("DEM " + path
                            + ": BigTIFF is not supported by the pure-C# reader; use a classic "
                            + "single-band GeoTIFF or an ESRI ASCII grid (.asc)");
                    if (magic != 42)
                        throw new TerrainProfileException("DEM " + path
                            + ": invalid TIFF header (magic " + magic + ")");
                    uint ifdOffset = ReadU32(header, 4, littleEndian);
                    if (ifdOffset < 8 || (long)ifdOffset + 2 > stream.Length)
                        throw new TerrainProfileException("DEM " + path
                            + ": invalid TIFF IFD offset");

                    stream.Seek(ifdOffset, SeekOrigin.Begin);
                    byte[] countBytes = ReadExactly(stream, 2);
                    ushort entryCount = ReadU16(countBytes, 0, littleEndian);
                    stream.Seek((long)ifdOffset + 2, SeekOrigin.Begin);
                    var entries = new Dictionary<ushort, TiffEntry>();
                    for (int index = 0; index < entryCount; index++)
                    {
                        byte[] raw = ReadExactly(stream, 12);
                        var entry = new TiffEntry
                        {
                            Tag = ReadU16(raw, 0, littleEndian),
                            Type = ReadU16(raw, 2, littleEndian),
                            Count = ReadU32(raw, 4, littleEndian),
                            Field = new byte[4],
                        };
                        Array.Copy(raw, 8, entry.Field, 0, 4);
                        entries[entry.Tag] = entry;
                    }

                    long[] ReadTagUInts(ushort tag)
                    {
                        if (!entries.TryGetValue(tag, out TiffEntry entry))
                            return null;
                        byte[] bytes = GetEntryBytes(entry, stream, littleEndian, path);
                        return DecodeTiffUInts(entry, bytes, littleEndian, path);
                    }

                    double[] ReadTagDoubles(ushort tag)
                    {
                        if (!entries.TryGetValue(tag, out TiffEntry entry))
                            return null;
                        byte[] bytes = GetEntryBytes(entry, stream, littleEndian, path);
                        return DecodeTiffDoubles(entry, bytes, littleEndian, path);
                    }

                    if (!entries.ContainsKey(256) || !entries.ContainsKey(257))
                        throw new TerrainProfileException("DEM " + path
                            + ": TIFF raster is missing ImageWidth/ImageLength tags");
                    long[] widthValues = ReadTagUInts(256);
                    long[] heightValues = ReadTagUInts(257);
                    if (widthValues.Length < 1 || heightValues.Length < 1
                        || widthValues[0] <= 0 || heightValues[0] <= 0
                        || widthValues[0] > int.MaxValue || heightValues[0] > int.MaxValue)
                        throw new TerrainProfileException("DEM " + path
                            + ": invalid TIFF raster dimensions");
                    int cols = (int)widthValues[0];
                    int rows = (int)heightValues[0];

                    int samplesPerPixel = 1;
                    if (entries.ContainsKey(277))
                    {
                        long[] samples = ReadTagUInts(277);
                        if (samples.Length < 1)
                            throw new TerrainProfileException("DEM " + path
                                + ": malformed TIFF SamplesPerPixel tag");
                        samplesPerPixel = (int)samples[0];
                    }
                    if (samplesPerPixel != 1)
                        throw new TerrainProfileException("DEM " + path
                            + ": multi-band TIFF rasters are not supported by the pure-C# "
                            + "TerrainProfile; provide a single-band elevation GeoTIFF");

                    int compression = 1;
                    if (entries.ContainsKey(259))
                    {
                        long[] values = ReadTagUInts(259);
                        if (values.Length >= 1)
                            compression = (int)values[0];
                    }
                    if (compression != 1 && compression != 5 && compression != 8
                        && compression != 32946 && compression != 32773)
                        throw new TerrainProfileException("DEM " + path
                            + ": compressed GeoTIFF (compression=" + compression
                            + ") is not supported by the pure-C# reader; supported compression "
                            + "values are none (1), LZW (5), Deflate (8/32946) and "
                            + "PackBits (32773)");

                    if (!entries.ContainsKey(258))
                        throw new TerrainProfileException("DEM " + path
                            + ": TIFF raster is missing BitsPerSample");
                    long[] bitValues = ReadTagUInts(258);
                    if (bitValues.Length < 1 || bitValues[0] <= 0)
                        throw new TerrainProfileException("DEM " + path
                            + ": invalid TIFF BitsPerSample");
                    int bits = (int)bitValues[0];

                    int sampleFormat = 1;
                    if (entries.ContainsKey(339))
                    {
                        long[] values = ReadTagUInts(339);
                        if (values.Length >= 1)
                            sampleFormat = (int)values[0];
                    }
                    if (sampleFormat == 1 || sampleFormat == 2)
                    {
                        if (bits != 8 && bits != 16 && bits != 32 && bits != 64)
                            throw new TerrainProfileException("DEM " + path
                                + ": unsupported integer TIFF sample width " + bits + " bits");
                    }
                    else if (sampleFormat == 3)
                    {
                        if (bits != 32 && bits != 64)
                            throw new TerrainProfileException("DEM " + path
                                + ": unsupported floating TIFF sample width " + bits
                                + " bits");
                    }
                    else
                    {
                        throw new TerrainProfileException("DEM " + path
                            + ": unsupported TIFF SampleFormat " + sampleFormat
                            + " (expected unsigned integer, signed integer or float)");
                    }

                    int predictor = 1;
                    if (entries.ContainsKey(317))
                    {
                        long[] values = ReadTagUInts(317);
                        if (values.Length >= 1)
                            predictor = (int)values[0];
                    }
                    if (predictor != 1 && predictor != 2)
                        throw new TerrainProfileException("DEM " + path
                            + ": TIFF predictor " + predictor
                            + " is not supported by the pure-C# reader; supported predictors "
                            + "are 1 (none) and 2 (horizontal differencing)");
                    if (predictor == 2 && sampleFormat == 3)
                        throw new TerrainProfileException("DEM " + path
                            + ": TIFF horizontal predictor (predictor=2) is not supported for "
                            + "floating-point samples");
                    if (predictor == 2 && bits != 8 && bits != 16 && bits != 32)
                        throw new TerrainProfileException("DEM " + path
                            + ": TIFF horizontal predictor (predictor=2) is only supported "
                            + "for 8/16/32-bit integer samples");

                    bool tiled = entries.ContainsKey(322) || entries.ContainsKey(323)
                        || entries.ContainsKey(324) || entries.ContainsKey(325);
                    int tileWidth = 0;
                    int tileLength = 0;
                    long[] tileOffsets = null;
                    long[] tileByteCounts = null;
                    long[] stripOffsets = null;
                    long[] stripByteCounts = null;
                    int rowsPerStrip = rows;
                    if (tiled)
                    {
                        if (!entries.ContainsKey(322) || !entries.ContainsKey(323)
                            || !entries.ContainsKey(324) || !entries.ContainsKey(325))
                            throw new TerrainProfileException("DEM " + path
                                + ": malformed tiled TIFF: TileWidth, TileLength, "
                                + "TileOffsets and TileByteCounts are all required");
                        long[] tileWidthValues = ReadTagUInts(322);
                        long[] tileLengthValues = ReadTagUInts(323);
                        if (tileWidthValues.Length < 1 || tileLengthValues.Length < 1
                            || tileWidthValues[0] <= 0 || tileLengthValues[0] <= 0
                            || tileWidthValues[0] > int.MaxValue
                            || tileLengthValues[0] > int.MaxValue)
                            throw new TerrainProfileException("DEM " + path
                                + ": invalid TIFF TileWidth/TileLength");
                        tileWidth = (int)tileWidthValues[0];
                        tileLength = (int)tileLengthValues[0];
                        tileOffsets = ReadTagUInts(324);
                        tileByteCounts = ReadTagUInts(325);
                        long tilesAcross = ((long)cols + tileWidth - 1) / tileWidth;
                        long tilesDown = ((long)rows + tileLength - 1) / tileLength;
                        long tilesNeeded = tilesAcross * tilesDown;
                        if (tileOffsets.Length < tilesNeeded
                            || tileByteCounts.Length < tilesNeeded)
                            throw new TerrainProfileException("DEM " + path
                                + ": TIFF tile offset/count arrays are smaller than the "
                                + "raster requires");
                    }
                    else
                    {
                        if (!entries.ContainsKey(273))
                            throw new TerrainProfileException("DEM " + path
                                + ": TIFF raster is missing StripOffsets");
                        stripOffsets = ReadTagUInts(273);
                        if (entries.ContainsKey(279))
                            stripByteCounts = ReadTagUInts(279);

                        if (entries.ContainsKey(278))
                        {
                            long[] values = ReadTagUInts(278);
                            if (values.Length >= 1 && values[0] > 0)
                                rowsPerStrip = values[0] > rows ? rows : (int)values[0];
                        }
                        if (rowsPerStrip <= 0)
                            rowsPerStrip = rows;
                        long stripsNeeded = ((long)rows + rowsPerStrip - 1) / rowsPerStrip;
                        if (stripOffsets.Length < stripsNeeded)
                            throw new TerrainProfileException("DEM " + path
                                + ": TIFF StripOffsets count is smaller than the raster "
                                + "requires");
                        if (compression != 1 && (stripByteCounts == null
                                || stripByteCounts.Length < stripsNeeded))
                            throw new TerrainProfileException("DEM " + path
                                + ": compressed strip TIFF is missing StripByteCounts");
                    }

                    double[] geotransform = null;
                    if (entries.ContainsKey(34264))
                    {
                        double[] matrix = ReadTagDoubles(34264);
                        if (matrix.Length >= 16)
                        {
                            geotransform = new[]
                            {
                                matrix[3], matrix[0], matrix[1], matrix[7], matrix[4],
                                matrix[5],
                            };
                        }
                    }
                    else if (entries.ContainsKey(33550) && entries.ContainsKey(33922))
                    {
                        double[] scale = ReadTagDoubles(33550);
                        double[] tie = ReadTagDoubles(33922);
                        if (scale.Length >= 2 && tie.Length >= 6)
                        {
                            double sx = scale[0];
                            double sy = scale[1];
                            double tieI = tie[0];
                            double tieJ = tie[1];
                            double tieX = tie[3];
                            double tieY = tie[4];
                            geotransform = new[]
                            {
                                tieX - tieI * sx, sx, 0.0,
                                tieY + tieJ * sy, 0.0, -sy,
                            };
                        }
                    }

                    double? noData = null;
                    if (entries.ContainsKey(42113))
                    {
                        TiffEntry noDataEntry = entries[42113];
                        byte[] bytes = GetEntryBytes(noDataEntry, stream, littleEndian, path);
                        string text = DecodeTiffAscii(bytes, noDataEntry.Count).Trim();
                        if (TryParseDoubleToken(text, out double parsedNoData))
                            noData = parsedNoData;
                    }

                    string crsLabel = null;
                    int? epsg = null;
                    bool? geographic = null;
                    if (entries.ContainsKey(34735))
                    {
                        long[] keys = ReadTagUInts(34735);
                        if (keys.Length >= 4)
                        {
                            int keyCount = (int)keys[3];
                            if (keys.Length >= 4 + 4 * keyCount)
                            {
                                int? modelType = null;
                                int? geographicType = null;
                                int? projectedType = null;
                                for (int keyIndex = 0; keyIndex < keyCount; keyIndex++)
                                {
                                    int baseIndex = 4 + 4 * keyIndex;
                                    int keyId = (int)keys[baseIndex];
                                    int location = (int)keys[baseIndex + 1];
                                    int value = (int)keys[baseIndex + 3];
                                    if (location != 0)
                                        continue;
                                    if (keyId == 1024)
                                        modelType = value;
                                    else if (keyId == 2048)
                                        geographicType = value;
                                    else if (keyId == 3072)
                                        projectedType = value;
                                }
                                int? geoCode = geographicType.HasValue
                                    && geographicType.Value > 0 && geographicType.Value < 32767
                                    ? geographicType
                                    : null;
                                int? projCode = projectedType.HasValue
                                    && projectedType.Value > 0 && projectedType.Value < 32767
                                    ? projectedType
                                    : null;
                                if (modelType == 2)
                                    geographic = true;
                                else if (modelType == 1)
                                    geographic = false;
                                else if (projCode.HasValue)
                                    geographic = false;
                                else if (geoCode.HasValue)
                                    geographic = true;
                                if (geographic == true)
                                {
                                    epsg = geoCode;
                                    if (epsg.HasValue)
                                        crsLabel = "EPSG:" + epsg.Value.ToString(
                                            CultureInfo.InvariantCulture);
                                }
                                else if (geographic == false)
                                {
                                    epsg = projCode;
                                    if (epsg.HasValue)
                                        crsLabel = "EPSG:" + epsg.Value.ToString(
                                            CultureInfo.InvariantCulture);
                                }
                            }
                        }
                    }

                    return new TiffRaster
                    {
                        _path = path,
                        _stripOffsets = stripOffsets,
                        _stripByteCounts = stripByteCounts,
                        _rowsPerStrip = rowsPerStrip,
                        _tiled = tiled,
                        _tileWidth = tileWidth,
                        _tileLength = tileLength,
                        _tileOffsets = tileOffsets,
                        _tileByteCounts = tileByteCounts,
                        _compression = compression,
                        _predictor = predictor,
                        _bits = bits,
                        _sampleFormat = sampleFormat,
                        _bytesPerSample = bits / 8,
                        _littleEndian = littleEndian,
                        Rows = rows,
                        Cols = cols,
                        GeoTransform = geotransform,
                        NoData = noData,
                        CrsLabel = crsLabel,
                        Epsg = epsg,
                        Geographic = geographic,
                        FormatName = "GeoTIFF",
                    };
                }
            }

            private double DecodeSample(byte[] bytes, int offset)
            {
                if (_sampleFormat == 3)
                {
                    if (_bits == 32)
                    {
                        return _littleEndian
                            ? BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(offset, 4))
                            : BinaryPrimitives.ReadSingleBigEndian(bytes.AsSpan(offset, 4));
                    }
                    return _littleEndian
                        ? BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(offset, 8))
                        : BinaryPrimitives.ReadDoubleBigEndian(bytes.AsSpan(offset, 8));
                }
                if (_bits == 8)
                {
                    return _sampleFormat == 1 ? bytes[offset] : (sbyte)bytes[offset];
                }
                if (_bits == 16)
                {
                    if (_sampleFormat == 1)
                    {
                        return _littleEndian
                            ? BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset, 2))
                            : BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset, 2));
                    }
                    return _littleEndian
                        ? BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(offset, 2))
                        : BinaryPrimitives.ReadInt16BigEndian(bytes.AsSpan(offset, 2));
                }
                if (_bits == 32)
                {
                    if (_sampleFormat == 1)
                    {
                        return _littleEndian
                            ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4))
                            : BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
                    }
                    return _littleEndian
                        ? BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset, 4))
                        : BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(offset, 4));
                }
                if (_sampleFormat == 1)
                {
                    return _littleEndian
                        ? (double)BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset, 8))
                        : (double)BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(offset, 8));
                }
                return _littleEndian
                    ? (double)BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(offset, 8))
                    : (double)BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(offset, 8));
            }

            public override SampledRaster ReadWindow(int xOff, int yOff, int xSize, int ySize)
            {
                if (_tiled)
                    return ReadWindowTiled(xOff, yOff, xSize, ySize);
                if (_compression == 1 && _predictor == 1)
                    return ReadWindowStripsUncompressed(xOff, yOff, xSize, ySize);
                return ReadWindowStripsDecoded(xOff, yOff, xSize, ySize);
            }

            private SampledRaster ReadWindowStripsUncompressed(int xOff, int yOff, int xSize,
                int ySize)
            {
                var raster = new SampledRaster
                {
                    Rows = ySize,
                    Cols = xSize,
                    Values = new double[xSize * ySize],
                };
                long rowBytes = (long)Cols * _bytesPerSample;
                int needed = xSize * _bytesPerSample;
                using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Read,
                           FileShare.Read))
                {
                    for (int rowOffset = 0; rowOffset < ySize; rowOffset++)
                    {
                        int row = yOff + rowOffset;
                        int stripIndex = row / _rowsPerStrip;
                        if (stripIndex < 0 || stripIndex >= _stripOffsets.Length)
                            throw new TerrainProfileException("DEM " + _path
                                + ": cannot read the DEM window touched by the profile line "
                                + "(strip index is out of range)");
                        int rowInStrip = row - stripIndex * _rowsPerStrip;
                        long offset = _stripOffsets[stripIndex]
                            + (long)rowInStrip * rowBytes
                            + (long)xOff * _bytesPerSample;
                        if (offset < 0 || offset + needed > stream.Length)
                            throw new TerrainProfileException("DEM " + _path
                                + ": cannot read the DEM window touched by the profile line "
                                + "(strip data lies outside the file)");
                        stream.Seek(offset, SeekOrigin.Begin);
                        byte[] bytes = ReadExactly(stream, needed);
                        for (int colOffset = 0; colOffset < xSize; colOffset++)
                        {
                            raster.Values[rowOffset * xSize + colOffset] =
                                DecodeSample(bytes, colOffset * _bytesPerSample);
                        }
                    }
                }
                return raster;
            }

            private SampledRaster ReadWindowStripsDecoded(int xOff, int yOff, int xSize,
                int ySize)
            {
                var raster = new SampledRaster
                {
                    Rows = ySize,
                    Cols = xSize,
                    Values = new double[xSize * ySize],
                };
                long rowBytes = (long)Cols * _bytesPerSample;
                using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Read,
                           FileShare.Read))
                {
                    int row = yOff;
                    int rowEnd = yOff + ySize;
                    while (row < rowEnd)
                    {
                        int stripIndex = row / _rowsPerStrip;
                        if (stripIndex < 0 || stripIndex >= _stripOffsets.Length)
                            throw new TerrainProfileException("DEM " + _path
                                + ": cannot read the DEM window touched by the profile line "
                                + "(strip index is out of range)");
                        int stripFirstRow = stripIndex * _rowsPerStrip;
                        int stripRows = Math.Min(_rowsPerStrip, Rows - stripFirstRow);
                        if (stripRows <= 0)
                            throw new TerrainProfileException("DEM " + _path
                                + ": cannot read the DEM window touched by the profile line "
                                + "(strip has no rows)");
                        long expectedLong = (long)stripRows * rowBytes;
                        if (expectedLong <= 0 || expectedLong > int.MaxValue)
                            throw new TerrainProfileException("DEM " + _path
                                + ": raster block is too large to decode");
                        int expectedBytes = (int)expectedLong;
                        long? blockLength = null;
                        if (_compression != 1)
                        {
                            if (_stripByteCounts == null
                                || stripIndex >= _stripByteCounts.Length)
                                throw new TerrainProfileException("DEM " + _path
                                    + ": compressed strip TIFF is missing StripByteCounts");
                            blockLength = _stripByteCounts[stripIndex];
                        }
                        byte[] decoded = ReadAndDecodeBlock(stream, _stripOffsets[stripIndex],
                            blockLength, expectedBytes, _path);
                        if (decoded.Length < expectedBytes)
                            throw new TerrainProfileException("DEM " + _path
                                + ": decoded TIFF strip is smaller than its rows require");
                        if (_predictor == 2)
                            ApplyPredictor2(decoded, Cols, stripRows, _bits, _littleEndian,
                                _path);

                        int copyEndRow = Math.Min(rowEnd, stripFirstRow + stripRows);
                        for (int globalRow = row; globalRow < copyEndRow; globalRow++)
                        {
                            int localRow = globalRow - stripFirstRow;
                            int destRow = globalRow - yOff;
                            int sourceRowBase = (int)((long)localRow * rowBytes);
                            for (int colOffset = 0; colOffset < xSize; colOffset++)
                            {
                                int sourceOffset = sourceRowBase
                                    + (xOff + colOffset) * _bytesPerSample;
                                raster.Values[destRow * xSize + colOffset] =
                                    DecodeSample(decoded, sourceOffset);
                            }
                        }
                        row = copyEndRow;
                    }
                }
                return raster;
            }

            private SampledRaster ReadWindowTiled(int xOff, int yOff, int xSize, int ySize)
            {
                var raster = new SampledRaster
                {
                    Rows = ySize,
                    Cols = xSize,
                    Values = new double[xSize * ySize],
                };
                long maxOutputLong = (long)_tileWidth * _tileLength * _bytesPerSample;
                if (maxOutputLong <= 0 || maxOutputLong > int.MaxValue)
                    throw new TerrainProfileException("DEM " + _path
                        + ": TIFF tile is too large to decode");
                int maxOutput = (int)maxOutputLong;
                long fullTileBytes = (long)_tileLength * _tileWidth * _bytesPerSample;
                long tilesAcross = ((long)Cols + _tileWidth - 1) / _tileWidth;
                int txStart = xOff / _tileWidth;
                int txEnd = (xOff + xSize - 1) / _tileWidth;
                int tyStart = yOff / _tileLength;
                int tyEnd = (yOff + ySize - 1) / _tileLength;
                using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Read,
                           FileShare.Read))
                {
                    for (int ty = tyStart; ty <= tyEnd; ty++)
                    {
                        int tileY0 = ty * _tileLength;
                        int effectiveRows = Math.Min(_tileLength, Rows - tileY0);
                        if (effectiveRows <= 0)
                            continue;
                        for (int tx = txStart; tx <= txEnd; tx++)
                        {
                            int tileX0 = tx * _tileWidth;
                            int effectiveCols = Math.Min(_tileWidth, Cols - tileX0);
                            if (effectiveCols <= 0)
                                continue;
                            long tileIndex = (long)ty * tilesAcross + tx;
                            if (tileIndex < 0 || tileIndex >= _tileOffsets.Length
                                || tileIndex >= _tileByteCounts.Length)
                                throw new TerrainProfileException("DEM " + _path
                                    + ": cannot read the DEM window touched by the profile line "
                                    + "(tile index is out of range)");
                            byte[] decoded = ReadAndDecodeBlock(stream,
                                _tileOffsets[tileIndex], _tileByteCounts[tileIndex],
                                maxOutput, _path);
                            int strideCols;
                            int storedRows;
                            if (decoded.Length >= fullTileBytes)
                            {
                                strideCols = _tileWidth;
                                storedRows = _tileLength;
                            }
                            else
                            {
                                long trimmedColsLong = (long)_tileLength * effectiveCols
                                    * _bytesPerSample;
                                long trimmedRowsLong = (long)effectiveRows * _tileWidth
                                    * _bytesPerSample;
                                long trimmedBothLong = (long)effectiveRows * effectiveCols
                                    * _bytesPerSample;
                                if (decoded.Length == trimmedColsLong)
                                {
                                    strideCols = effectiveCols;
                                    storedRows = _tileLength;
                                }
                                else if (decoded.Length == trimmedBothLong)
                                {
                                    strideCols = effectiveCols;
                                    storedRows = effectiveRows;
                                }
                                else if (decoded.Length == trimmedRowsLong)
                                {
                                    strideCols = _tileWidth;
                                    storedRows = effectiveRows;
                                }
                                else
                                {
                                    throw new TerrainProfileException("DEM " + _path
                                        + ": decoded TIFF tile has " + decoded.Length
                                        + " bytes, which does not match a "
                                        + _tileWidth + "x" + _tileLength + " tile");
                                }
                            }
                            if (_predictor == 2)
                                ApplyPredictor2(decoded, strideCols, storedRows, _bits,
                                    _littleEndian, _path);

                            int copyX0 = Math.Max(xOff, tileX0);
                            int copyX1 = Math.Min(xOff + xSize,
                                Math.Min(Cols, tileX0 + strideCols));
                            int copyY0 = Math.Max(yOff, tileY0);
                            int copyY1 = Math.Min(yOff + ySize,
                                Math.Min(Rows, tileY0 + storedRows));
                            for (int globalRow = copyY0; globalRow < copyY1; globalRow++)
                            {
                                int localRow = globalRow - tileY0;
                                int destRow = globalRow - yOff;
                                int sourceRowBase = localRow * strideCols * _bytesPerSample;
                                for (int globalCol = copyX0; globalCol < copyX1; globalCol++)
                                {
                                    int localCol = globalCol - tileX0;
                                    int sourceOffset = sourceRowBase
                                        + localCol * _bytesPerSample;
                                    raster.Values[destRow * xSize + (globalCol - xOff)] =
                                        DecodeSample(decoded, sourceOffset);
                                }
                            }
                        }
                    }
                }
                return raster;
            }

            private static byte[] ReadBytesAt(FileStream stream, long offset, int count,
                string path)
            {
                if (offset < 0 || count < 0 || (long)offset + count > stream.Length)
                    throw new TerrainProfileException("DEM " + path
                        + ": cannot read the DEM window touched by the profile line "
                        + "(block data lies outside the file)");
                stream.Seek(offset, SeekOrigin.Begin);
                return ReadExactly(stream, count);
            }

            private byte[] ReadAndDecodeBlock(FileStream stream, long offset, long? byteCount,
                int maxOutput, string path)
            {
                if (maxOutput < 0)
                    maxOutput = 0;
                if (_compression == 1)
                {
                    long count = maxOutput;
                    if (byteCount.HasValue)
                    {
                        if (byteCount.Value < 0)
                            throw new TerrainProfileException("DEM " + path
                                + ": malformed TIFF block length");
                        count = Math.Min(byteCount.Value, (long)maxOutput);
                    }
                    if (count > int.MaxValue)
                        throw new TerrainProfileException("DEM " + path
                            + ": TIFF block is too large to read");
                    return ReadBytesAt(stream, offset, (int)count, path);
                }
                if (!byteCount.HasValue || byteCount.Value < 0
                    || byteCount.Value > int.MaxValue)
                    throw new TerrainProfileException("DEM " + path
                        + ": malformed compressed TIFF block length");
                byte[] compressed = ReadBytesAt(stream, offset, (int)byteCount.Value, path);
                switch (_compression)
                {
                    case 5:
                        return DecodeLzw(compressed, maxOutput, path);
                    case 8:
                    case 32946:
                        return DecodeDeflate(compressed, _compression, maxOutput, path);
                    case 32773:
                        return DecodePackBits(compressed, maxOutput, path);
                    default:
                        throw new TerrainProfileException("DEM " + path
                            + ": unsupported TIFF compression " + _compression);
                }
            }

            private static byte[] DecodeLzw(byte[] data, int maxOutput, string path)
            {
                if (maxOutput < 0)
                    maxOutput = 0;
                byte[] output = new byte[maxOutput];
                int outLength = 0;
                int[] prefix = new int[4096];
                byte[] suffix = new byte[4096];
                byte[] first = new byte[4096];
                int[] lengths = new int[4096];
                int[] stack = new int[4096];
                for (int index = 0; index < 256; index++)
                {
                    prefix[index] = -1;
                    suffix[index] = (byte)index;
                    first[index] = (byte)index;
                    lengths[index] = 1;
                }
                for (int index = 256; index < 4096; index++)
                {
                    prefix[index] = -1;
                    lengths[index] = 0;
                }

                int codeWidth = 9;
                int nextCode = 258;
                int previous = -1;
                int bitPosition = 0;
                long totalBits = (long)data.Length * 8;
                int ReadBits(int width)
                {
                    if ((long)bitPosition + width > totalBits)
                        return -1;
                    int value = 0;
                    for (int bitIndex = 0; bitIndex < width; bitIndex++)
                    {
                        int byteIndex = bitPosition >> 3;
                        int bit = (data[byteIndex] >> (7 - (bitPosition & 7))) & 1;
                        value = (value << 1) | bit;
                        bitPosition++;
                    }
                    return value;
                }
                void Emit(int entry)
                {
                    int length = lengths[entry];
                    if (length <= 0 || (long)outLength + length > maxOutput)
                        throw new TerrainProfileException("DEM " + path
                            + ": LZW block expands past the expected raster block size");
                    int current = entry;
                    for (int index = length - 1; index >= 0; index--)
                    {
                        stack[index] = suffix[current];
                        current = prefix[current];
                    }
                    for (int index = 0; index < length; index++)
                        output[outLength++] = (byte)stack[index];
                }

                while (true)
                {
                    int code = ReadBits(codeWidth);
                    if (code < 0)
                        break;
                    if (code == 256)
                    {
                        codeWidth = 9;
                        nextCode = 258;
                        previous = -1;
                        continue;
                    }
                    if (code == 257)
                        break;
                    if (previous < 0)
                    {
                        if (code >= 256)
                            throw new TerrainProfileException("DEM " + path
                                + ": invalid initial LZW code " + code);
                        if (outLength >= maxOutput)
                            throw new TerrainProfileException("DEM " + path
                                + ": LZW block expands past the expected raster block size");
                        output[outLength++] = (byte)code;
                        previous = code;
                    }
                    else
                    {
                        int entry;
                        if (code == nextCode)
                        {
                            if (nextCode >= 4096)
                                throw new TerrainProfileException("DEM " + path
                                    + ": invalid LZW code " + code + " (table full)");
                            prefix[nextCode] = previous;
                            suffix[nextCode] = first[previous];
                            first[nextCode] = first[previous];
                            lengths[nextCode] = lengths[previous] + 1;
                            entry = nextCode;
                            nextCode++;
                            Emit(entry);
                            previous = entry;
                        }
                        else if (code < nextCode)
                        {
                            entry = code;
                            if (nextCode < 4096)
                            {
                                prefix[nextCode] = previous;
                                suffix[nextCode] = first[entry];
                                first[nextCode] = first[previous];
                                lengths[nextCode] = lengths[previous] + 1;
                                nextCode++;
                            }
                            Emit(entry);
                            previous = entry;
                        }
                        else
                        {
                            throw new TerrainProfileException("DEM " + path
                                + ": invalid LZW code " + code + " (next code "
                                + nextCode + ")");
                        }
                    }
                    if (codeWidth < 12 && nextCode == (1 << codeWidth) - 1)
                        codeWidth++;
                }
                if (outLength == output.Length)
                    return output;
                byte[] trimmed = new byte[outLength];
                Array.Copy(output, trimmed, outLength);
                return trimmed;
            }

            private static byte[] DecodeDeflate(byte[] data, int compression, int maxOutput,
                string path)
            {
                bool looksZlib = data.Length >= 2 && (data[0] & 0x0F) == 8
                    && (((data[0] << 8) | data[1]) % 31 == 0);
                bool zlibFirst = compression == 8 || looksZlib;
                if (compression == 32946 && !looksZlib)
                    zlibFirst = false;

                bool TryInflate(bool zlib, out byte[] result, out Exception error)
                {
                    result = null;
                    error = null;
                    try
                    {
                        using (var input = new MemoryStream(data, false))
                        using (Stream decoder = zlib
                                   ? (Stream)new ZLibStream(input,
                                       System.IO.Compression.CompressionMode.Decompress)
                                   : new DeflateStream(input,
                                       System.IO.Compression.CompressionMode.Decompress))
                        using (var output = new MemoryStream())
                        {
                            byte[] buffer = new byte[8192];
                            int read;
                            while ((read = decoder.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                if ((long)output.Length + read > maxOutput)
                                    throw new TerrainProfileException("DEM " + path
                                        + ": Deflate block expands past the expected raster "
                                        + "block size");
                                output.Write(buffer, 0, read);
                            }
                            result = output.ToArray();
                            return true;
                        }
                    }
                    catch (TerrainProfileException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        error = ex;
                        return false;
                    }
                }

                if (zlibFirst)
                {
                    if (TryInflate(true, out byte[] result, out Exception error))
                        return result;
                    if (TryInflate(false, out result, out Exception fallbackError))
                        return result;
                    throw new TerrainProfileException("DEM " + path
                        + ": Deflate decompression failed ("
                        + (error?.Message ?? fallbackError?.Message ?? "invalid stream")
                        + ")");
                }
                else
                {
                    if (TryInflate(false, out byte[] result, out Exception error))
                        return result;
                    if (TryInflate(true, out result, out Exception fallbackError))
                        return result;
                    throw new TerrainProfileException("DEM " + path
                        + ": Deflate decompression failed ("
                        + (error?.Message ?? fallbackError?.Message ?? "invalid stream")
                        + ")");
                }
            }

            private static byte[] DecodePackBits(byte[] data, int maxOutput, string path)
            {
                if (maxOutput < 0)
                    maxOutput = 0;
                var output = new List<byte>();
                if (output.Capacity < Math.Min(maxOutput, 65536))
                    output.Capacity = Math.Min(maxOutput, 65536);
                int index = 0;
                while (index < data.Length)
                {
                    sbyte header = (sbyte)data[index++];
                    if (header >= 0)
                    {
                        int count = header + 1;
                        if (index + count > data.Length)
                            throw new TerrainProfileException("DEM " + path
                                + ": PackBits block ended mid-run");
                        if ((long)output.Count + count > maxOutput)
                            throw new TerrainProfileException("DEM " + path
                                + ": PackBits block expands past the expected raster block "
                                + "size");
                        for (int offset = 0; offset < count; offset++)
                            output.Add(data[index++]);
                    }
                    else if (header != -128)
                    {
                        int count = 1 - header;
                        if (index >= data.Length)
                            throw new TerrainProfileException("DEM " + path
                                + ": PackBits block ended mid-repeat");
                        byte value = data[index++];
                        if ((long)output.Count + count > maxOutput)
                            throw new TerrainProfileException("DEM " + path
                                + ": PackBits block expands past the expected raster block "
                                + "size");
                        for (int offset = 0; offset < count; offset++)
                            output.Add(value);
                    }
                }
                return output.ToArray();
            }

            private static void WriteU16(byte[] data, int offset, ushort value,
                bool littleEndian)
            {
                if (littleEndian)
                    BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset, 2), value);
                else
                    BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(offset, 2), value);
            }

            private static void WriteU32(byte[] data, int offset, uint value,
                bool littleEndian)
            {
                if (littleEndian)
                    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset, 4), value);
                else
                    BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(offset, 4), value);
            }

            private static void ApplyPredictor2(byte[] data, int rowWidth, int rowCount,
                int bits, bool littleEndian, string path)
            {
                if (rowWidth <= 0 || rowCount <= 0)
                    return;
                int bytesPerSample = bits / 8;
                long rowBytesLong = (long)rowWidth * bytesPerSample;
                if ((long)rowCount * rowBytesLong > data.Length)
                    throw new TerrainProfileException("DEM " + path
                        + ": predictor=2 block is smaller than its rows require");
                for (int row = 0; row < rowCount; row++)
                {
                    int rowStart = (int)((long)row * rowBytesLong);
                    if (bits == 8)
                    {
                        for (int col = 1; col < rowWidth; col++)
                        {
                            int current = rowStart + col;
                            data[current] = (byte)(data[current] + data[current - 1]);
                        }
                    }
                    else if (bits == 16)
                    {
                        for (int col = 1; col < rowWidth; col++)
                        {
                            int previousIndex = rowStart + (col - 1) * 2;
                            int currentIndex = rowStart + col * 2;
                            ushort previous = ReadU16(data, previousIndex, littleEndian);
                            ushort currentValue = ReadU16(data, currentIndex, littleEndian);
                            ushort restored = unchecked((ushort)(currentValue + previous));
                            WriteU16(data, currentIndex, restored, littleEndian);
                        }
                    }
                    else if (bits == 32)
                    {
                        for (int col = 1; col < rowWidth; col++)
                        {
                            int previousIndex = rowStart + (col - 1) * 4;
                            int currentIndex = rowStart + col * 4;
                            uint previous = ReadU32(data, previousIndex, littleEndian);
                            uint currentValue = ReadU32(data, currentIndex, littleEndian);
                            uint restored = unchecked(currentValue + previous);
                            WriteU32(data, currentIndex, restored, littleEndian);
                        }
                    }
                    else
                    {
                        throw new TerrainProfileException("DEM " + path
                            + ": predictor=2 is only supported for 8/16/32-bit samples");
                    }
                }
            }
        }

        /// <summary>
        /// Read band-1 values of a local raster (ESRI ASCII or classic single-band GeoTIFF)
        /// for automatic classification breaks. NoData and non-finite cells are dropped; if the
        /// raster has more cells than <paramref name="limit"/> the values are stride-sampled.
        /// </summary>
        public static double[] SampleRasterData(string path, int limit = 65536)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new TerrainProfileException("raster path is required");
            if (limit < 2) limit = 2;
            using (DemRaster raster = OpenDemRaster(path))
            {
                SampledRaster window = raster.ReadWindow(0, 0, raster.Cols, raster.Rows);
                var values = new List<double>();
                double? nodata = raster.NoData;
                for (int row = 0; row < window.Rows; row++)
                {
                    for (int col = 0; col < window.Cols; col++)
                    {
                        double value = window.At(row, col);
                        if (!double.IsFinite(value)) continue;
                        if (nodata.HasValue && value == nodata.Value) continue;
                        values.Add(value);
                    }
                }
                if (values.Count == 0)
                    throw new TerrainProfileException("the raster holds no data cells");
                if (values.Count <= limit) return values.ToArray();
                var sampled = new double[limit];
                for (int i = 0; i < limit; i++)
                    sampled[i] = values[(int)((long)i * (values.Count - 1) / (limit - 1))];
                return sampled;
            }
        }

        private static DemRaster OpenDemRaster(string path)
        {
            byte[] head = new byte[4];
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                       FileShare.Read))
            {
                int read = stream.Read(head, 0, 4);
                if (read < 2)
                    throw new TerrainProfileException("DEM " + path
                        + ": file is too small to be a supported raster");
                if ((head[0] == (byte)'I' && head[1] == (byte)'I')
                    || (head[0] == (byte)'M' && head[1] == (byte)'M'))
                    return TiffRaster.Open(path);
            }
            return AsciiGridRaster.Open(path);
        }

        private static double[] InvertGeotransform(double[] geotransform)
        {
            double determinant = geotransform[1] * geotransform[5]
                - geotransform[2] * geotransform[4];
            if (Math.Abs(determinant) < 1e-15)
                throw new TerrainProfileException(string.Format(CultureInfo.InvariantCulture,
                    "the DEM geotransform is degenerate (determinant {0}); cannot map world "
                    + "coordinates to pixels",
                    determinant.ToString("G3", CultureInfo.InvariantCulture)));
            return new[]
            {
                geotransform[0], geotransform[1], geotransform[2],
                geotransform[3], geotransform[4], geotransform[5], determinant,
            };
        }

        private static double[] WorldToPixel(double[] geotransform, double determinant,
            double x, double y)
        {
            double deltaX = x - geotransform[0];
            double deltaY = y - geotransform[3];
            double column = (deltaX * geotransform[5] - deltaY * geotransform[2])
                / determinant;
            double row = (deltaY * geotransform[1] - deltaX * geotransform[4])
                / determinant;
            return new[] { column, row };
        }

        private static double BilinearSample(SampledRaster window, bool[] valid,
            double column, double row)
        {
            int rows = window.Rows;
            int cols = window.Cols;
            if (rows == 0 || cols == 0)
                return double.NaN;
            if (column < -0.5 || column > cols - 0.5 || row < -0.5 || row > rows - 0.5)
                return double.NaN;
            column = Math.Min(Math.Max(column, 0.0), cols - 1.0);
            row = Math.Min(Math.Max(row, 0.0), rows - 1.0);
            int col0 = (int)Math.Floor(column);
            int row0 = (int)Math.Floor(row);
            col0 = Math.Min(col0, Math.Max(0, cols - 2));
            row0 = Math.Min(row0, Math.Max(0, rows - 2));
            int col1 = Math.Min(col0 + 1, cols - 1);
            int row1 = Math.Min(row0 + 1, rows - 1);
            double fracCol = Math.Min(Math.Max(column - col0, 0.0), 1.0);
            double fracRow = Math.Min(Math.Max(row - row0, 0.0), 1.0);

            double weightedSum = 0.0;
            double weightSum = 0.0;
            void Add(int sampleRow, int sampleCol, double weight)
            {
                if (weight <= 0)
                    return;
                int index = sampleRow * cols + sampleCol;
                if (!valid[index])
                    return;
                weightedSum += weight * window.Values[index];
                weightSum += weight;
            }

            Add(row0, col0, (1.0 - fracCol) * (1.0 - fracRow));
            Add(row0, col1, fracCol * (1.0 - fracRow));
            Add(row1, col0, (1.0 - fracCol) * fracRow);
            Add(row1, col1, fracCol * fracRow);
            if (weightSum <= 0)
                return double.NaN;
            return weightedSum / weightSum;
        }

        private static int ClampToIntRange(double value, int minimum, int maximum)
        {
            if (double.IsNaN(value) || value <= minimum)
                return minimum;
            if (value >= maximum)
                return maximum;
            return (int)value;
        }

        private static bool IsDefaultGeoTransform(double[] geotransform)
        {
            return geotransform == null || geotransform.Length != 6
                || (geotransform[0] == 0.0 && geotransform[1] == 1.0
                    && geotransform[2] == 0.0 && geotransform[3] == 0.0
                    && geotransform[4] == 0.0 && geotransform[5] == 1.0);
        }

        private static DemProfile LoadDemProfile(JsonNode demPathNode,
            JsonNode lineCoordsNode, int nSamples, bool coordsWgs84, JsonNode nodataNode)
        {
            string rawPath = NonEmptyText(demPathNode, "dem_path");
            string path = NormalisePathText(ExpandUser(rawPath));
            if (!File.Exists(path))
                throw new TerrainProfileException("dem_path does not exist: " + path);
            if (nSamples < 2)
                throw new TerrainProfileException("n_samples must be >= 2");
            if (nSamples > MaxSamples)
                throw new TerrainProfileException("n_samples must be <= " + MaxSamples);
            var vertices = CleanVertices(lineCoordsNode, "line_coords");

            using (DemRaster raster = OpenDemRaster(path))
            {
                double[] rawGeotransform = raster.GeoTransform;
                if (IsDefaultGeoTransform(rawGeotransform))
                    throw new TerrainProfileException("DEM " + path
                        + " has no usable geotransform; cannot map the profile line");
                int rows = raster.Rows;
                int cols = raster.Cols;
                if (rows <= 0 || cols <= 0)
                    throw new TerrainProfileException("DEM " + path
                        + " has invalid raster dimensions");
                string crsLabel = raster.CrsLabel;
                double? bandNoData = raster.NoData;
                double? effectiveNoData = IsNull(nodataNode)
                    ? bandNoData
                    : (double?)FiniteNumber(nodataNode, "nodata_value");

                if (coordsWgs84)
                {
                    if (raster.CrsLabel == null && !raster.Epsg.HasValue
                        && !raster.Geographic.HasValue)
                        throw new TerrainProfileException(
                            "coords_wgs84=True needs a DEM with a coordinate reference system, "
                            + "but the raster has none");
                    if (raster.Epsg != 4326)
                        throw new TerrainProfileException(
                            "coords_wgs84=True needs a WGS84->DEM CRS reprojection "
                            + "(GDAL/OSR); the pure-C# TerrainProfile supports coords_wgs84 "
                            + "only when the DEM CRS is already EPSG:4326. Pass line_coords in "
                            + "the DEM CRS instead.");
                }

                bool geographic = raster.Geographic ?? (
                    Math.Max(Math.Abs(rawGeotransform[1]),
                        Math.Abs(rawGeotransform[5])) < 1.0);

                SampledPolyline sampled = SamplePolyline(vertices, nSamples, geographic);
                double[] inverted = InvertGeotransform(rawGeotransform);
                double determinant = inverted[6];
                var centreColumns = new double[nSamples];
                var centreRows = new double[nSamples];
                for (int index = 0; index < nSamples; index++)
                {
                    double[] pixel = WorldToPixel(inverted, determinant,
                        sampled.X[index], sampled.Y[index]);
                    centreColumns[index] = pixel[0] - 0.5;
                    centreRows[index] = pixel[1] - 0.5;
                }

                double minCol = centreColumns[0];
                double maxCol = centreColumns[0];
                double minRow = centreRows[0];
                double maxRow = centreRows[0];
                for (int index = 1; index < nSamples; index++)
                {
                    if (centreColumns[index] < minCol)
                        minCol = centreColumns[index];
                    if (centreColumns[index] > maxCol)
                        maxCol = centreColumns[index];
                    if (centreRows[index] < minRow)
                        minRow = centreRows[index];
                    if (centreRows[index] > maxRow)
                        maxRow = centreRows[index];
                }

                const int margin = 2;
                int xOff = ClampToIntRange(Math.Max(0.0, Math.Floor(minCol) - margin),
                    0, cols);
                int yOff = ClampToIntRange(Math.Max(0.0, Math.Floor(minRow) - margin),
                    0, rows);
                int xEnd = ClampToIntRange(Math.Min(cols, Math.Ceiling(maxCol) + margin + 1),
                    0, cols);
                int yEnd = ClampToIntRange(Math.Min(rows, Math.Ceiling(maxRow) + margin + 1),
                    0, rows);
                int xSize = Math.Max(0, xEnd - xOff);
                int ySize = Math.Max(0, yEnd - yOff);
                if (xSize == 0 || ySize == 0)
                    throw new TerrainProfileException(
                        "the profile line lies entirely outside the DEM raster extent");

                SampledRaster window = raster.ReadWindow(xOff, yOff, xSize, ySize);
                var valid = new bool[window.Values.Length];
                bool hasFiniteNoData = effectiveNoData.HasValue
                    && double.IsFinite(effectiveNoData.Value);
                for (int index = 0; index < window.Values.Length; index++)
                {
                    double value = window.Values[index];
                    valid[index] = double.IsFinite(value)
                        && (!hasFiniteNoData || value != effectiveNoData.Value);
                }

                var elevations = new double[nSamples];
                for (int index = 0; index < nSamples; index++)
                {
                    elevations[index] = BilinearSample(window, valid,
                        centreColumns[index] - xOff, centreRows[index] - yOff);
                }

                var warnings = new List<string>();
                int invalidCount = 0;
                int validCount = 0;
                foreach (double elevation in elevations)
                {
                    if (double.IsFinite(elevation))
                        validCount++;
                    else
                        invalidCount++;
                }
                if (invalidCount > 0)
                {
                    warnings.Add(string.Format(CultureInfo.InvariantCulture,
                        "{0} of {1} profile samples fall on DEM NoData or outside the raster "
                        + "extent", invalidCount, nSamples));
                }
                if (geographic)
                {
                    warnings.Add(
                        "the DEM uses a geographic CRS; distances use an equirectangular "
                        + "metre approximation, not an ellipsoidal geodesic");
                }
                if (validCount < 2)
                {
                    throw new TerrainProfileException(string.Format(CultureInfo.InvariantCulture,
                        "fewer than two valid elevation samples were read from {0}; check the "
                        + "line coordinates, NoData mask and coords_wgs84 flag",
                        Path.GetFileName(path)));
                }

                return new DemProfile
                {
                    X = sampled.X,
                    Y = sampled.Y,
                    DistancesKm = sampled.DistancesKm,
                    ElevationsM = elevations,
                    TotalLengthKm = sampled.TotalLengthKm,
                    Mode = "dem",
                    Source = path,
                    Crs = crsLabel,
                    DistanceBasis = geographic ? "geographic_approx" : "projected",
                    Warnings = warnings,
                };
            }
        }
    }
}

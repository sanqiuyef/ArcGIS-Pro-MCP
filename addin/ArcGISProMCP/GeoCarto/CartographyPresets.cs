// Ported from GeoCarto-Pro cartography_presets.py and template_presets.py.
// Pure C# port: no Python runtime and no external NuGet dependencies.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ArcGISProMCP.GeoCarto
{
    internal static class CartographyPresets
    {
        private const string JournalPresetsAsset = "journal-presets.json";
        private const string AcademicTemplatesAsset = "academic-templates.json";
        private const string JournalPresetsResource = "geocarto/geocarto_pro/assets/" + JournalPresetsAsset;
        private const string AcademicTemplatesResource = "geocarto/geocarto_pro/assets/" + AcademicTemplatesAsset;

        private static readonly string[] RequiredSystems = { "esa_worldcover", "esri_lulc", "clcd", "cnlucc" };

        private static readonly string[] RequiredThematic =
        {
            "population_density", "dem_elevation", "slope", "terrain_relief", "ndvi",
            "nighttime_light", "temperature", "precipitation", "gdp_density",
            "gwr_coefficient", "hotspot_gi", "lisa_cluster",
        };

        private static readonly string[] RequiredPalettes =
        {
            "ylorrd", "ylgnbu", "viridis", "magma", "greens", "blues", "terrain_dem",
            "rdbu", "rdylbu", "brbg", "prgn", "set2_qual",
        };

        private static readonly Dictionary<string, int[]> ExpectedCodes = new Dictionary<string, int[]>
        {
            ["esa_worldcover"] = new[] { 10, 20, 30, 40, 50, 60, 70, 80, 90, 95, 100 },
            ["esri_lulc"] = new[] { 1, 2, 4, 5, 7, 8, 9, 10, 11 },
            ["clcd"] = new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 },
            ["cnlucc"] = new[]
            {
                1, 11, 12, 2, 21, 22, 23, 24, 3, 31, 32, 33, 4, 41, 42, 43, 44, 45, 46,
                5, 51, 52, 53, 6, 61, 62, 63, 64, 65, 66, 67,
            },
        };

        private static readonly string[] Categories = { "sequential", "diverging", "categorical" };
        private static readonly string[] Methods = { "auto", "log", "jenks", "nice", "categorical" };
        private static readonly string[] LandcoverLevels = { "primary", "secondary", "all" };
        private static readonly string[] ThematicTextFields =
        {
            "unit_zh", "unit_en", "legend_title_zh", "legend_title_en", "source_note_zh", "source_note_en",
        };

        private static readonly Dictionary<string, string> SystemAliases = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["esa"] = "esa_worldcover",
            ["esa_world_cover"] = "esa_worldcover",
            ["worldcover"] = "esa_worldcover",
            ["world_cover"] = "esa_worldcover",
            ["esa_worldcover_academic"] = "esa_worldcover_academic",
            ["esa_academic"] = "esa_worldcover_academic",
            ["worldcover_academic"] = "esa_worldcover_academic",
            ["academic"] = "esa_worldcover_academic",
            ["esri"] = "esri_lulc",
            ["esri_lulc"] = "esri_lulc",
            ["esri_10m_lulc"] = "esri_lulc",
            ["lulc"] = "esri_lulc",
            ["clcd"] = "clcd",
            ["cnlucc"] = "cnlucc",
            ["cn_lucc"] = "cnlucc",
            ["cas_cnlucc"] = "cnlucc",
        };

        // Template style contract, in declaration order of TEMPLATE_STYLE_DEFAULTS.
        private static readonly string[] TemplateStyleKeys =
        {
            "scalebar_unit", "scalebar_divisions", "scalebar_subdivisions",
            "legend_show_layer_name", "legend_show_heading", "legend_title_pt",
            "legend_item_pt", "graticule_style", "note_offset_mm", "title_pt",
            "title_offset_mm", "neatline_outer_pt", "neatline_inner_pt", "neatline_gap_mm",
        };

        private static readonly string[] PositiveStyleKeys =
        {
            "legend_title_pt", "legend_item_pt", "note_offset_mm", "title_pt", "title_offset_mm",
            "neatline_outer_pt", "neatline_inner_pt", "neatline_gap_mm",
        };

        private static readonly string[] BooleanStyleKeys = { "legend_show_layer_name", "legend_show_heading" };
        private static readonly string[] ScalebarUnits = { "kilometers", "meters" };
        private static readonly string[] GraticuleStyles = { "grid", "ticks_only", "none" };

        private static readonly HashSet<string> TemplateStyleKeySet =
            new HashSet<string>(TemplateStyleKeys, StringComparer.Ordinal);

        private static readonly Regex KeyStripRegex = new Regex(@"[\s_\-]+", RegexOptions.Compiled);
        private static readonly Regex SeparatorRegex = new Regex(@"[\s\-]+", RegexOptions.Compiled);
        private static readonly Regex IntegerTokenRegex =
            new Regex(@"^-?(0|[1-9][0-9]*)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly object PresetsGate = new object();
        private static JsonObject _presetsDocument;

        private static readonly object TemplatesGate = new object();
        private static JsonObject _templatesDocument;

        // -----------------------------------------------------------------
        // Public API
        // -----------------------------------------------------------------

        /// <summary>
        /// Resolves a thematic preset by canonical ID or Chinese/English alias.
        /// Matching is case-insensitive and treats spaces, underscores and hyphens as equivalent.
        /// Returns a deep copy of the JSON entry plus legend_title, unit, source_note and language.
        /// </summary>
        public static JsonNode GetThematicPreset(string topic, bool english = false)
        {
            if (!IsNonEmptyString(topic))
                throw new ArgumentException("topic must be a non-empty string");

            var data = LoadPresets();
            var raw = GetProperty(data, "thematic_presets");
            var items = new List<(string TopicId, JsonNode Preset)>();
            if (raw is JsonObject rawObj)
            {
                foreach (var kv in rawObj)
                    items.Add((kv.Key, kv.Value));
            }
            else if (raw is JsonArray rawArr)
            {
                foreach (var entry in rawArr)
                {
                    if (entry is JsonObject entryObj)
                    {
                        var idNode = GetProperty(entryObj, "id");
                        items.Add((PyStrNode(idNode), entry));
                    }
                }
            }

            var wanted = NormaliseKey(topic);
            foreach (var item in items)
            {
                if (item.Preset is not JsonObject preset)
                    continue;
                var keys = new HashSet<string>(StringComparer.Ordinal) { NormaliseKey(item.TopicId) };
                var aliasesNode = GetProperty(preset, "aliases");
                if (aliasesNode is JsonArray aliasesArr)
                {
                    foreach (var alias in aliasesArr)
                        keys.Add(NormaliseKey(PyStrNode(alias)));
                }
                if (!keys.Contains(wanted))
                    continue;

                var result = (JsonObject)CloneNode(preset);
                var suffix = english ? "en" : "zh";
                result["legend_title"] = CloneNode(GetProperty(result, "legend_title_" + suffix));
                result["unit"] = CloneNode(GetProperty(result, "unit_" + suffix));
                result["source_note"] = CloneNode(GetProperty(result, "source_note_" + suffix));
                result["language"] = JsonValue.Create(suffix);
                return result;
            }

            throw new InvalidOperationException("Unknown thematic preset or alias " + PyReprString(topic));
        }

        /// <summary>
        /// Returns [[code, label, [r, g, b]], ...] for the requested land-cover system.
        /// </summary>
        public static JsonArray GetLandcoverTable(string systemName, bool english = false, string level = "all")
        {
            var normalisedLevel = level == null ? "none" : level.Trim().ToLowerInvariant();
            if (!LandcoverLevels.Contains(normalisedLevel))
                throw new ArgumentException("level must be one of " + string.Join(", ", LandcoverLevels));

            var data = LoadPresets();
            if (GetProperty(data, "landcover_systems") is not JsonObject systems)
                throw new InvalidOperationException("Invalid cartography presets: landcover_systems must be an object");

            var key = NormaliseSystemName(systemName ?? "None");
            if (!systems.ContainsKey(key))
            {
                var available = string.Join(", ", systems.Select(kv => kv.Key).OrderBy(s => s, StringComparer.Ordinal));
                throw new InvalidOperationException(
                    "Unknown land-cover system " + PyReprStringOrNull(systemName) + "; available: " + available);
            }

            var systemObj = GetProperty(systems, key) as JsonObject;
            if (systemObj == null || GetProperty(systemObj, "classes") is not JsonArray classes)
                throw new InvalidOperationException("Invalid cartography presets (" + key + "): missing classes");

            List<JsonNode> entries;
            if (normalisedLevel == "primary")
                entries = classes.Where(e => e is JsonObject o && !o.ContainsKey("parent_code")).ToList();
            else if (normalisedLevel == "secondary")
                entries = classes.Where(e => e is JsonObject o && o.ContainsKey("parent_code")).ToList();
            else if (key == "cnlucc")
                entries = classes.Where(e => e is JsonObject o && !o.ContainsKey("parent_code")).ToList()
                    .Concat(classes.Where(e => e is JsonObject o && o.ContainsKey("parent_code"))).ToList();
            else
                entries = classes.ToList();

            var field = english ? "en" : "zh";
            var result = new JsonArray();
            foreach (var entryNode in entries)
            {
                if (entryNode is not JsonObject entry)
                    continue;
                var codeNode = GetProperty(entry, "code");
                if (!TryGetInteger(codeNode, out var code))
                    throw new InvalidOperationException("Invalid cartography presets: class code must be an integer");
                var label = PyStrNode(GetProperty(entry, field));
                if (GetProperty(entry, "rgb") is not JsonArray rgbArr)
                    throw new InvalidOperationException("Invalid cartography presets: class rgb must be a list");
                var rgb = new JsonArray();
                foreach (var channelNode in rgbArr)
                {
                    if (!TryGetInteger(channelNode, out var channel))
                        throw new InvalidOperationException("Invalid cartography presets: invalid RGB channel");
                    rgb.Add(IntegerNode(channel));
                }
                var row = new JsonArray();
                row.Add(IntegerNode(code));
                row.Add(JsonValue.Create(label));
                row.Add(rgb);
                result.Add(row);
            }
            return result;
        }

        /// <summary>
        /// Linearly interpolates a palette to exactly nClasses RGB triples.
        /// </summary>
        public static JsonArray SamplePalette(string paletteName, int nClasses, bool reverse = false)
        {
            if (nClasses < 2)
                throw new ArgumentException("n_classes must be an integer >= 2");

            var data = LoadPresets();
            if (GetProperty(data, "palettes") is not JsonObject palettes)
                throw new InvalidOperationException("Invalid cartography presets: palettes must be an object");

            var key = NormalisePaletteName(paletteName ?? "None");
            if (!palettes.ContainsKey(key))
            {
                var available = string.Join(", ", palettes.Select(kv => kv.Key).OrderBy(s => s, StringComparer.Ordinal));
                throw new InvalidOperationException(
                    "Unknown palette " + PyReprStringOrNull(paletteName) + "; available: " + available);
            }

            var paletteNode = GetProperty(palettes, key);
            JsonNode colorsNode;
            if (paletteNode is JsonObject paletteObj)
                colorsNode = GetProperty(paletteObj, "colors_rgb");
            else
                colorsNode = paletteNode;

            if (colorsNode is not JsonArray colors || colors.Count < 2)
            {
                throw InvalidOperationExceptionForPresetError(
                    "palettes." + key + ".colors_rgb", "needs at least 2 colors");
            }

            var baseColors = new List<int[]>();
            foreach (var colorNode in colors)
            {
                if (!TryGetRgb(colorNode, out var rgb))
                {
                    throw InvalidOperationExceptionForPresetError(
                        "palettes." + key + ".colors_rgb", "invalid RGB " + PyRepr(colorNode));
                }
                baseColors.Add(rgb);
            }

            if (reverse)
                baseColors.Reverse();

            if (nClasses == baseColors.Count)
            {
                var same = new JsonArray();
                foreach (var color in baseColors)
                    same.Add(RgbArray(color));
                return same;
            }

            var result = new JsonArray();
            for (var index = 0; index < nClasses; index++)
            {
                var position = index * (baseColors.Count - 1) / (double)(nClasses - 1);
                var lower = (int)Math.Floor(position);
                var upper = Math.Min(baseColors.Count - 1, lower + 1);
                var fraction = position - lower;
                var color = new int[3];
                for (var channel = 0; channel < 3; channel++)
                {
                    var value = baseColors[lower][channel]
                        + (baseColors[upper][channel] - baseColors[lower][channel]) * fraction;
                    var rounded = (int)Math.Round(value, MidpointRounding.ToEven);
                    color[channel] = Math.Max(0, Math.Min(255, rounded));
                }
                result.Add(RgbArray(color));
            }
            return result;
        }

        /// <summary>
        /// Returns one template by canonical name or Chinese/English alias, as a deep copy.
        /// </summary>
        public static JsonObject GetTemplate(string name)
        {
            if (!IsNonEmptyString(name))
                throw new InvalidOperationException("template name must be a non-empty string");

            var wanted = name.Trim().ToLowerInvariant();
            var document = ReadTemplateDocument();
            var templates = (JsonObject)GetProperty(document, "templates");
            foreach (var kv in templates)
            {
                if (kv.Value is not JsonObject template)
                    continue;
                var names = new List<string> { PyStrNode(GetProperty(template, "name")) };
                if (GetProperty(template, "aliases") is JsonArray aliases)
                {
                    foreach (var alias in aliases)
                        names.Add(PyStrNode(alias));
                }
                if (names.Any(candidate => candidate.ToLowerInvariant() == wanted))
                    return (JsonObject)CloneNode(template);
            }

            var available = string.Join(", ", templates.Select(kv => kv.Key));
            throw new InvalidOperationException(
                "unknown academic template " + PyReprString(name) + "; available: " + available);
        }

        /// <summary>
        /// Returns a complete, validated 14-key template_style object.
        /// templateName null yields the neutral top-journal defaults; overrides may contain any subset.
        /// </summary>
        public static JsonObject BuildTemplateStyle(string templateName = null, JsonObject overrides = null)
        {
            JsonObject baseStyle;
            if (templateName == null)
            {
                baseStyle = CreateDefaultStyle();
            }
            else
            {
                var template = GetTemplate(templateName);
                baseStyle = (JsonObject)CloneNode(GetProperty(template, "template_style"));
            }

            if (overrides != null && overrides.Count > 0)
            {
                var unknown = overrides.Select(kv => kv.Key)
                    .Where(k => !TemplateStyleKeySet.Contains(k))
                    .OrderBy(k => k, StringComparer.Ordinal)
                    .ToList();
                if (unknown.Count > 0)
                    throw new ArgumentException("unknown template_style override(s): " + string.Join(", ", unknown));
                foreach (var kv in overrides)
                    baseStyle[kv.Key] = CloneNode(kv.Value);
            }

            return NormaliseStyle(baseStyle);
        }

        /// <summary>
        /// Returns compact summaries of all original templates in declaration order.
        /// </summary>
        public static JsonArray ListTemplates()
        {
            var document = ReadTemplateDocument();
            var templates = (JsonObject)GetProperty(document, "templates");
            var result = new JsonArray();
            foreach (var kv in templates)
            {
                if (kv.Value is not JsonObject template)
                    continue;
                var item = new JsonObject();
                item["name"] = CloneNode(GetProperty(template, "name"));
                item["title"] = CloneNode(GetProperty(template, "title"));
                item["description"] = CloneNode(GetProperty(template, "description"));
                item["aliases"] = CloneNode(GetProperty(template, "aliases"));
                item["page_mm"] = CloneNode(GetProperty(template, "page_mm"));
                item["frame_rect"] = CloneNode(GetProperty(template, "frame_rect"));
                item["english"] = CloneNode(GetProperty(template, "english"));
                item["font"] = CloneNode(GetProperty(template, "font"));
                item["latin_font"] = CloneNode(GetProperty(template, "latin_font"));
                item["template_style"] = CloneNode(GetProperty(template, "template_style"));
                result.Add(item);
            }
            return result;
        }

        /// <summary>
        /// Returns a deep copy of the validated template document
        /// ({schema_version, library, templates: {name: template}}).
        /// </summary>
        public static JsonNode LoadTemplatesDocument()
        {
            return CloneNode(ReadTemplateDocument());
        }

        // -----------------------------------------------------------------
        // Journal preset loading + validation
        // -----------------------------------------------------------------

        private static JsonObject LoadPresets()
        {
            lock (PresetsGate)
            {
                if (_presetsDocument == null)
                {
                    JsonObject data;
                    try
                    {
                        data = GeoCartoAssets.LoadObject(JournalPresetsAsset);
                    }
                    catch (InvalidOperationException ex) when (ex.Message.StartsWith("Embedded GeoCarto asset not found", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("Preset file not found: " + JournalPresetsResource, ex);
                    }
                    catch (InvalidOperationException ex)
                    {
                        throw new InvalidOperationException("Cannot read preset file " + JournalPresetsResource + ": " + ex.Message, ex);
                    }
                    catch (JsonException ex)
                    {
                        throw new InvalidOperationException(
                            "Invalid JSON in preset file " + JournalPresetsResource + ": " + ex.Message, ex);
                    }

                    var validation = ValidatePresetDocument(data);
                    if (validation.Errors.Count > 0)
                    {
                        var messages = validation.Errors.Take(5)
                            .Select(item => item.Path + ": " + item.Message);
                        throw new InvalidOperationException(
                            "Invalid cartography presets (" + validation.Errors.Count + " error(s)): " + string.Join("; ", messages));
                    }
                    _presetsDocument = data;
                }
                return (JsonObject)CloneNode(_presetsDocument);
            }
        }

        private static (JsonObject Report, List<(string Path, string Message)> Errors, List<(string Path, string Message)> Warnings)
            ValidatePresetDocument(JsonNode data)
        {
            var errors = new List<(string Path, string Message)>();
            var warnings = new List<(string Path, string Message)>();
            long landcoverSystems = 0;
            long landcoverClasses = 0;
            long thematicPresets = 0;
            long palettesCount = 0;

            if (data is not JsonObject root)
            {
                errors.Add(("<root>", "preset document must be a JSON object"));
                return BuildReport(errors, warnings, landcoverSystems, landcoverClasses, thematicPresets, palettesCount);
            }

            root.TryGetPropertyValue("landcover_systems", out var systemsNode);
            root.TryGetPropertyValue("thematic_presets", out var thematicRaw);
            root.TryGetPropertyValue("palettes", out var palettesNode);

            // --- palettes first: thematic presets reference them ---
            var paletteMap = new JsonObject();
            if (palettesNode is not JsonObject palettesObj)
            {
                errors.Add(("palettes", "must be an object"));
            }
            else
            {
                paletteMap = palettesObj;
                palettesCount = palettesObj.Count;
                foreach (var name in RequiredPalettes)
                {
                    if (!palettesObj.ContainsKey(name))
                        errors.Add(("palettes." + name, "required palette is missing"));
                }
                foreach (var kv in palettesObj)
                {
                    var name = kv.Key;
                    var palette = kv.Value;
                    var path = "palettes." + name;
                    JsonNode colors;
                    if (palette is JsonObject paletteObj)
                        colors = GetProperty(paletteObj, "colors_rgb");
                    else
                        colors = palette;

                    if (colors is not JsonArray colorsArr)
                    {
                        errors.Add((path + ".colors_rgb", "must be a list of RGB triples"));
                        continue;
                    }
                    if (colorsArr.Count < 2)
                        errors.Add((path + ".colors_rgb", "needs at least 2 colors, got " + colorsArr.Count));
                    for (var index = 0; index < colorsArr.Count; index++)
                    {
                        if (!TryGetRgb(colorsArr[index], out _))
                        {
                            errors.Add((path + ".colors_rgb[" + index + "]",
                                "RGB must be three integers in 0..255, got " + PyRepr(colorsArr[index])));
                        }
                    }
                    if (palette is JsonObject pobj)
                    {
                        if (!pobj.TryGetPropertyValue("colorblind_safe", out var cbNode) || !IsBoolNode(cbNode))
                            errors.Add((path + ".colorblind_safe", "must be a boolean"));
                        if (pobj.TryGetPropertyValue("category", out var categoryNode) && categoryNode != null)
                        {
                            if (!TryGetString(categoryNode, out var category) || !Categories.Contains(category))
                                errors.Add((path + ".category", "unknown category " + PyRepr(categoryNode)));
                        }
                        foreach (var field in new[] { "name_zh", "name_en" })
                        {
                            if (pobj.TryGetPropertyValue(field, out var fieldNode) && !IsNonEmptyText(fieldNode))
                                errors.Add((path + "." + field, "must be a non-empty string"));
                        }
                    }
                    else
                    {
                        errors.Add((path, "palette must be an object with colors_rgb and colorblind_safe"));
                    }
                }
            }

            // --- land-cover systems ---
            if (systemsNode is not JsonObject systemsObj)
            {
                errors.Add(("landcover_systems", "must be an object"));
            }
            else
            {
                landcoverSystems = systemsObj.Count;
                foreach (var systemName in RequiredSystems)
                {
                    if (!systemsObj.ContainsKey(systemName))
                        errors.Add(("landcover_systems." + systemName, "required system is missing"));
                }
                foreach (var kv in systemsObj)
                {
                    var systemName = kv.Key;
                    var systemNode = kv.Value;
                    var basePath = "landcover_systems." + systemName;
                    if (systemNode is not JsonObject systemObj)
                    {
                        errors.Add((basePath, "must be an object"));
                        continue;
                    }
                    var classesNode = GetProperty(systemObj, "classes");
                    if (classesNode is not JsonArray classesArr || classesArr.Count == 0)
                    {
                        errors.Add((basePath + ".classes", "must be a non-empty list"));
                        continue;
                    }
                    landcoverClasses += classesArr.Count;
                    var codes = new List<BigInteger>();
                    for (var index = 0; index < classesArr.Count; index++)
                    {
                        var path = basePath + ".classes[" + index + "]";
                        if (classesArr[index] is not JsonObject entry)
                        {
                            errors.Add((path, "class entry must be an object"));
                            continue;
                        }
                        var codeNode = GetProperty(entry, "code");
                        if (!TryGetInteger(codeNode, out var code))
                            errors.Add((path + ".code", "code must be an integer, got " + PyRepr(codeNode)));
                        else
                            codes.Add(code);
                        foreach (var field in new[] { "zh", "en" })
                        {
                            if (!IsNonEmptyText(GetProperty(entry, field)))
                                errors.Add((path + "." + field, "must be a non-empty string"));
                        }
                        var rgbNode = GetProperty(entry, "rgb");
                        if (!TryGetRgb(rgbNode, out _))
                            errors.Add((path + ".rgb", "RGB must be three integers in 0..255, got " + PyRepr(rgbNode)));
                        var parentNode = GetProperty(entry, "parent_code");
                        if (parentNode != null)
                        {
                            if (!TryGetInteger(parentNode, out var parentCode))
                            {
                                errors.Add((path + ".parent_code", "must be an integer"));
                            }
                            else if (systemName == "cnlucc" && (parentCode < 1 || parentCode > 6))
                            {
                                errors.Add((path + ".parent_code",
                                    "unknown CNLUCC primary parent " + PyRepr(parentNode)));
                            }
                        }
                    }

                    var duplicates = codes.GroupBy(c => c).Where(g => g.Count() > 1)
                        .Select(g => g.Key).OrderBy(c => c).ToList();
                    if (duplicates.Count > 0)
                        errors.Add((basePath + ".classes", "duplicate code(s): " + FormatBigIntList(duplicates)));

                    if (ExpectedCodes.TryGetValue(systemName, out var expected))
                    {
                        var codeSet = new HashSet<BigInteger>(codes);
                        var expectedSet = new HashSet<BigInteger>(expected.Select(e => new BigInteger(e)));
                        var missing = expectedSet.Where(c => !codeSet.Contains(c)).OrderBy(c => c).ToList();
                        var extra = codeSet.Where(c => !expectedSet.Contains(c)).OrderBy(c => c).ToList();
                        if (missing.Count > 0)
                            errors.Add((basePath + ".classes", "missing code(s): " + FormatBigIntList(missing)));
                        if (extra.Count > 0)
                            errors.Add((basePath + ".classes", "unexpected code(s): " + FormatBigIntList(extra)));
                        if (classesArr.Count != expected.Length)
                        {
                            errors.Add((basePath + ".classes",
                                "expected " + expected.Length + " classes, got " + classesArr.Count));
                        }
                    }

                    if (systemName == "cnlucc")
                    {
                        var primaryNodes = new List<JsonNode>();
                        var primaryKeys = new HashSet<string>(StringComparer.Ordinal);
                        var secondaryEntries = new List<JsonObject>();
                        foreach (var entryNode in classesArr)
                        {
                            if (entryNode is not JsonObject entryObj)
                                continue;
                            if (!entryObj.ContainsKey("parent_code"))
                            {
                                var codeNode = GetProperty(entryObj, "code");
                                if (primaryKeys.Add(CodeSetKey(codeNode)))
                                    primaryNodes.Add(codeNode);
                            }
                            else
                            {
                                secondaryEntries.Add(entryObj);
                            }
                        }
                        var expectedPrimary = new HashSet<string>(
                            Enumerable.Range(1, 6).Select(i => "i:" + i), StringComparer.Ordinal);
                        if (!primaryKeys.SetEquals(expectedPrimary))
                        {
                            errors.Add((basePath + ".classes",
                                "CNLUCC primary codes must be 1..6, got " + FormatSortedNodes(primaryNodes)));
                        }
                        if (secondaryEntries.Count != 25)
                        {
                            errors.Add((basePath + ".classes",
                                "CNLUCC must have 25 secondary classes, got " + secondaryEntries.Count));
                        }
                        foreach (var secondary in secondaryEntries)
                        {
                            var parentNode = GetProperty(secondary, "parent_code");
                            var validParent = TryGetInteger(parentNode, out var parentCode)
                                && parentCode >= 1 && parentCode <= 6;
                            if (!validParent)
                            {
                                errors.Add((basePath + ".classes",
                                    "secondary " + PyRepr(GetProperty(secondary, "code")) + " has invalid parent_code"));
                            }
                        }
                    }
                }
            }

            // --- thematic presets ---
            var thematicItems = new List<(string TopicId, JsonNode Preset)>();
            if (thematicRaw is JsonObject thematicObj)
            {
                foreach (var kv in thematicObj)
                    thematicItems.Add((kv.Key, kv.Value));
            }
            else if (thematicRaw is JsonArray thematicArr)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (var index = 0; index < thematicArr.Count; index++)
                {
                    if (thematicArr[index] is not JsonObject item)
                    {
                        errors.Add(("thematic_presets[" + index + "]", "preset must be an object"));
                        continue;
                    }
                    var topicIdNode = GetProperty(item, "id");
                    if (!IsNonEmptyText(topicIdNode))
                    {
                        errors.Add(("thematic_presets[" + index + "].id", "missing id"));
                        continue;
                    }
                    var topicId = GetString(topicIdNode);
                    if (!seen.Add(topicId))
                    {
                        errors.Add(("thematic_presets[" + index + "].id", "duplicate id " + PyReprString(topicId)));
                        continue;
                    }
                    thematicItems.Add((topicId, item));
                }
            }
            else
            {
                errors.Add(("thematic_presets", "must be an object or a list"));
            }
            thematicPresets = thematicItems.Count;
            if (thematicRaw is JsonObject || thematicRaw is JsonArray)
            {
                var presentIds = new HashSet<string>(thematicItems.Select(i => i.TopicId), StringComparer.Ordinal);
                foreach (var topicId in RequiredThematic)
                {
                    if (!presentIds.Contains(topicId))
                    {
                        errors.Add(("thematic_presets." + topicId, "required thematic preset is missing"));
                    }
                }
            }

            foreach (var item in thematicItems)
            {
                var topicId = item.TopicId;
                var presetNode = item.Preset;
                var basePath = "thematic_presets." + topicId;
                if (presetNode is not JsonObject preset)
                {
                    errors.Add((basePath, "must be an object"));
                    continue;
                }
                var idNode = GetProperty(preset, "id");
                if (!TryGetString(idNode, out var idText) || idText != topicId)
                    errors.Add((basePath + ".id", "id must match the key " + PyReprString(topicId)));
                var aliasesNode = GetProperty(preset, "aliases");
                if (aliasesNode is not JsonArray aliasesArr || aliasesArr.Count < 2)
                {
                    errors.Add((basePath + ".aliases", "must contain at least two Chinese/English aliases"));
                }
                else
                {
                    var normalised = new List<string>();
                    foreach (var alias in aliasesArr)
                    {
                        if (!IsNonEmptyText(alias))
                        {
                            errors.Add((basePath + ".aliases", "aliases must be non-empty strings"));
                            continue;
                        }
                        normalised.Add(NormaliseKey(GetString(alias)));
                    }
                    if (normalised.Distinct(StringComparer.Ordinal).Count() != normalised.Count)
                        warnings.Add((basePath + ".aliases", "duplicate aliases"));
                }
                var categoryNode = GetProperty(preset, "category");
                if (!TryGetString(categoryNode, out var category) || !Categories.Contains(category))
                    errors.Add((basePath + ".category", "unknown category " + PyRepr(categoryNode)));
                var methodNode = GetProperty(preset, "recommended_method");
                if (!TryGetString(methodNode, out var method) || !Methods.Contains(method))
                    errors.Add((basePath + ".recommended_method", "unknown method " + PyRepr(methodNode)));
                var defaultClassesNode = GetProperty(preset, "default_classes");
                var defaultClassesIsInt = TryGetInteger(defaultClassesNode, out var defaultClassesValue);
                if (!defaultClassesIsInt || defaultClassesValue < 2)
                    errors.Add((basePath + ".default_classes", "must be an integer >= 2"));
                var paletteNameNode = GetProperty(preset, "palette_name");
                if (!IsNonEmptyText(paletteNameNode))
                {
                    errors.Add((basePath + ".palette_name", "must be a non-empty string"));
                }
                else
                {
                    var paletteName = GetString(paletteNameNode);
                    if (paletteMap.Count > 0 && !paletteMap.ContainsKey(paletteName))
                    {
                        errors.Add((basePath + ".palette_name",
                            "references missing palette " + PyReprString(paletteName)));
                    }
                }
                var colorsNode = GetProperty(preset, "colors_rgb");
                if (colorsNode is not JsonArray colorsArr)
                {
                    errors.Add((basePath + ".colors_rgb", "must be a list of RGB triples"));
                }
                else
                {
                    if (colorsArr.Count < 7)
                    {
                        errors.Add((basePath + ".colors_rgb",
                            "must contain at least 7 colors, got " + colorsArr.Count));
                    }
                    for (var index = 0; index < colorsArr.Count; index++)
                    {
                        if (!TryGetRgb(colorsArr[index], out _))
                        {
                            errors.Add((basePath + ".colors_rgb[" + index + "]",
                                "RGB must be three integers in 0..255, got " + PyRepr(colorsArr[index])));
                        }
                    }
                    if (defaultClassesIsInt && defaultClassesValue > colorsArr.Count)
                        warnings.Add((basePath + ".default_classes", "default_classes exceeds colors_rgb length"));
                }
                foreach (var field in ThematicTextFields)
                {
                    if (!IsNonEmptyText(GetProperty(preset, field)))
                        errors.Add((basePath + "." + field, "must be a non-empty string"));
                }
                if (!IsBoolNode(GetProperty(preset, "colorblind_safe")))
                    errors.Add((basePath + ".colorblind_safe", "must be a boolean"));
            }

            return BuildReport(errors, warnings, landcoverSystems, landcoverClasses, thematicPresets, palettesCount);
        }

        private static (JsonObject Report, List<(string Path, string Message)> Errors, List<(string Path, string Message)> Warnings)
            BuildReport(
                List<(string Path, string Message)> errors,
                List<(string Path, string Message)> warnings,
                long landcoverSystems,
                long landcoverClasses,
                long thematicPresets,
                long palettes)
        {
            var report = new JsonObject();
            report["valid"] = JsonValue.Create(errors.Count == 0);
            report["error_count"] = JsonValue.Create(errors.Count);
            report["warning_count"] = JsonValue.Create(warnings.Count);
            report["errors"] = ReportItems(errors);
            report["warnings"] = ReportItems(warnings);
            var stats = new JsonObject();
            stats["landcover_systems"] = JsonValue.Create(landcoverSystems);
            stats["landcover_classes"] = JsonValue.Create(landcoverClasses);
            stats["thematic_presets"] = JsonValue.Create(thematicPresets);
            stats["palettes"] = JsonValue.Create(palettes);
            report["stats"] = stats;
            return (report, errors, warnings);
        }

        private static JsonArray ReportItems(List<(string Path, string Message)> items)
        {
            var array = new JsonArray();
            foreach (var item in items)
            {
                var obj = new JsonObject();
                obj["path"] = JsonValue.Create(item.Path);
                obj["message"] = JsonValue.Create(item.Message);
                array.Add(obj);
            }
            return array;
        }

        private static InvalidOperationException InvalidOperationExceptionForPresetError(string path, string message)
        {
            return new InvalidOperationException(
                "Invalid cartography presets (1 error(s)): " + path + ": " + message);
        }

        private static string CodeSetKey(JsonNode codeNode)
        {
            if (TryGetInteger(codeNode, out var value))
                return "i:" + value.ToString(CultureInfo.InvariantCulture);
            return "r:" + PyRepr(codeNode);
        }

        private static string FormatBigIntList(IEnumerable<BigInteger> values)
        {
            return "[" + string.Join(", ", values.Select(v => v.ToString(CultureInfo.InvariantCulture))) + "]";
        }

        private static string FormatSortedNodes(List<JsonNode> nodes)
        {
            if (nodes.All(n => TryGetInteger(n, out _)))
            {
                var sorted = nodes.Select(n =>
                {
                    TryGetInteger(n, out var value);
                    return (Value: value, Repr: PyRepr(n));
                }).OrderBy(p => p.Value).Select(p => p.Repr);
                return "[" + string.Join(", ", sorted) + "]";
            }
            var fallback = nodes.Select(n => PyRepr(n)).OrderBy(s => s, StringComparer.Ordinal);
            return "[" + string.Join(", ", fallback) + "]";
        }

        // -----------------------------------------------------------------
        // Template loading + validation
        // -----------------------------------------------------------------

        private static JsonObject ReadTemplateDocument()
        {
            lock (TemplatesGate)
            {
                if (_templatesDocument == null)
                    _templatesDocument = BuildTemplateDocument();
                return _templatesDocument;
            }
        }

        private static JsonObject BuildTemplateDocument()
        {
            JsonObject raw;
            try
            {
                raw = GeoCartoAssets.LoadObject(AcademicTemplatesAsset);
            }
            catch (InvalidOperationException ex) when (ex.Message.StartsWith("Embedded GeoCarto asset not found", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("academic template library is missing: " + AcademicTemplatesResource, ex);
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException("cannot read academic template library: " + ex.Message, ex);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException("cannot read academic template library: " + ex.Message, ex);
            }

            if (GetProperty(raw, "templates") is not JsonArray templatesArray)
                throw new InvalidOperationException("template library must contain a templates array");

            var templates = new JsonObject();
            for (var index = 0; index < templatesArray.Count; index++)
            {
                var template = ValidateTemplate(templatesArray[index], index);
                var name = PyStrNode(GetProperty(template, "name"));
                if (templates.ContainsKey(name))
                    throw new InvalidOperationException("duplicate template name: " + name);
                templates[name] = template;
            }
            if (templates.Count == 0)
                throw new InvalidOperationException("template library must define at least one template");

            JsonNode schemaVersion;
            if (raw.TryGetPropertyValue("schema_version", out var schemaNode))
                schemaVersion = CloneNode(schemaNode);
            else
                schemaVersion = JsonValue.Create(1);

            JsonNode library;
            if (raw.TryGetPropertyValue("library", out var libraryNode))
                library = CloneNode(libraryNode);
            else
                library = JsonValue.Create("");

            var document = new JsonObject();
            document["schema_version"] = schemaVersion;
            document["library"] = library;
            document["templates"] = templates;
            return document;
        }

        private static JsonObject ValidateTemplate(JsonNode rawNode, int index)
        {
            if (rawNode is not JsonObject raw)
                throw new InvalidOperationException("templates[" + index + "] must be an object");

            var nameNode = GetProperty(raw, "name");
            if (!TryGetString(nameNode, out var name) || name.Trim().Length == 0)
                throw new InvalidOperationException("templates[" + index + "].name must be a non-empty string");

            foreach (var key in new[] { "title", "description", "font", "latin_font" })
            {
                if (!TryGetString(GetProperty(raw, key), out var text) || text.Trim().Length == 0)
                    throw new InvalidOperationException(name + "." + key + " must be a non-empty string");
            }

            if (!IsBoolNode(GetProperty(raw, "english")))
                throw new InvalidOperationException(name + ".english must be a boolean");

            var pageNode = GetProperty(raw, "page_mm");
            if (pageNode is not JsonArray pageArr || pageArr.Count != 2
                || pageArr.Any(v => !IsNumberNode(v) || ReadNumber(v) <= 0))
                throw new InvalidOperationException(name + ".page_mm must be two positive numbers");
            var pageX = ReadNumber(pageArr[0]);
            var pageY = ReadNumber(pageArr[1]);

            var rectNode = GetProperty(raw, "frame_rect");
            if (rectNode is not JsonArray rectArr || rectArr.Count != 4
                || rectArr.Any(v => !IsNumberNode(v)))
                throw new InvalidOperationException(name + ".frame_rect must be four finite numbers");
            var rect = rectArr.Select(v => ReadNumber(v)).ToArray();
            if (rect[2] <= 0 || rect[3] <= 0)
                throw new InvalidOperationException(name + ".frame_rect needs positive width/height");
            if (rect[0] + rect[2] > pageX + 1e-6 || rect[1] + rect[3] > pageY + 1e-6)
                throw new InvalidOperationException(name + ".frame_rect does not fit page_mm");

            JsonNode aliasesNode;
            if (raw.TryGetPropertyValue("aliases", out var rawAliases))
                aliasesNode = rawAliases;
            else
                aliasesNode = new JsonArray();
            if (aliasesNode is not JsonArray aliasesArr
                || aliasesArr.Any(a => !TryGetString(a, out var aliasText) || aliasText.Trim().Length == 0))
                throw new InvalidOperationException(name + ".aliases must be a list of non-empty strings");

            JsonNode styleNode;
            if (raw.TryGetPropertyValue("template_style", out var rawStyle))
                styleNode = rawStyle;
            else
                styleNode = new JsonObject();

            JsonObject style;
            try
            {
                style = NormaliseStyle(styleNode);
            }
            catch (ArgumentException ex)
            {
                throw new InvalidOperationException(name + ".template_style is invalid: " + ex.Message, ex);
            }

            var template = (JsonObject)CloneNode(raw);
            template["name"] = JsonValue.Create(name.Trim());
            var pageOut = new JsonArray { FloatNode(pageX), FloatNode(pageY) };
            template["page_mm"] = pageOut;
            var rectOut = new JsonArray();
            foreach (var value in rect)
                rectOut.Add(FloatNode(value));
            template["frame_rect"] = rectOut;
            var aliasesOut = new JsonArray();
            foreach (var aliasNode in aliasesArr)
            {
                TryGetString(aliasNode, out var aliasText);
                aliasesOut.Add(JsonValue.Create(aliasText.Trim()));
            }
            template["aliases"] = aliasesOut;
            template["template_style"] = style;
            return template;
        }

        private static JsonObject NormaliseStyle(JsonNode styleNode)
        {
            if (styleNode is not JsonObject style)
                throw new ArgumentException("template_style must be a dict");

            var unknown = style.Select(kv => kv.Key)
                .Where(k => !TemplateStyleKeySet.Contains(k))
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToList();
            if (unknown.Count > 0)
                throw new ArgumentException("unknown template_style key(s): " + string.Join(", ", unknown));

            var merged = CreateDefaultStyle();
            foreach (var kv in style)
                merged[kv.Key] = CloneNode(kv.Value);

            var unitNode = GetProperty(merged, "scalebar_unit");
            if (!TryGetString(unitNode, out var unit) || !ScalebarUnits.Contains(unit))
                throw new ArgumentException("scalebar_unit must be one of " + string.Join(", ", ScalebarUnits));

            var graticuleNode = GetProperty(merged, "graticule_style");
            if (!TryGetString(graticuleNode, out var graticule) || !GraticuleStyles.Contains(graticule))
                throw new ArgumentException("graticule_style must be one of " + string.Join(", ", GraticuleStyles));

            foreach (var key in BooleanStyleKeys)
            {
                if (!IsBoolNode(GetProperty(merged, key)))
                    throw new ArgumentException(key + " must be a boolean");
            }

            var result = new JsonObject();
            result["scalebar_unit"] = JsonValue.Create(unit);
            result["scalebar_divisions"] = PositiveIntNode(merged, "scalebar_divisions", false);
            result["scalebar_subdivisions"] = PositiveIntNode(merged, "scalebar_subdivisions", true);
            result["legend_show_layer_name"] = JsonValue.Create(ReadBool(GetProperty(merged, "legend_show_layer_name")));
            result["legend_show_heading"] = JsonValue.Create(ReadBool(GetProperty(merged, "legend_show_heading")));
            result["graticule_style"] = JsonValue.Create(graticule);
            foreach (var key in PositiveStyleKeys)
                result[key] = PositiveNumberNode(merged, key);
            return result;
        }

        private static JsonNode PositiveIntNode(JsonObject style, string key, bool allowZero)
        {
            var node = GetProperty(style, key);
            var minimum = allowZero ? 0 : 1;
            if (!TryGetInteger(node, out var value) || value < new BigInteger(minimum))
                throw new ArgumentException(key + " must be an integer >= " + minimum);
            return IntegerNode(value);
        }

        private static JsonNode PositiveNumberNode(JsonObject style, string key)
        {
            var node = GetProperty(style, key);
            if (!IsNumberNode(node))
                throw new ArgumentException(key + " must be a positive finite number");
            var value = ReadNumber(node);
            if (value <= 0)
                throw new ArgumentException(key + " must be a positive finite number");
            return FloatNode(value);
        }

        private static JsonObject CreateDefaultStyle()
        {
            var style = new JsonObject();
            style["scalebar_unit"] = JsonValue.Create("kilometers");
            style["scalebar_divisions"] = JsonValue.Create(4);
            style["scalebar_subdivisions"] = JsonValue.Create(2);
            style["legend_show_layer_name"] = JsonValue.Create(false);
            style["legend_show_heading"] = JsonValue.Create(false);
            style["legend_title_pt"] = FloatNode(11.0);
            style["legend_item_pt"] = FloatNode(9.0);
            style["graticule_style"] = JsonValue.Create("grid");
            style["note_offset_mm"] = FloatNode(11.0);
            style["title_pt"] = FloatNode(22.0);
            style["title_offset_mm"] = FloatNode(12.0);
            style["neatline_outer_pt"] = FloatNode(1.2);
            style["neatline_inner_pt"] = FloatNode(0.35);
            style["neatline_gap_mm"] = FloatNode(1.8);
            return style;
        }

        // -----------------------------------------------------------------
        // Normalisation helpers
        // -----------------------------------------------------------------

        private static string NormaliseKey(string text)
        {
            return KeyStripRegex.Replace((text ?? "None").Trim().ToLowerInvariant(), "");
        }

        private static string NormaliseSystemName(string name)
        {
            var key = SeparatorRegex.Replace(name.Trim().ToLowerInvariant(), "_");
            return SystemAliases.TryGetValue(key, out var resolved) ? resolved : key;
        }

        private static string NormalisePaletteName(string name)
        {
            return SeparatorRegex.Replace(name.Trim().ToLowerInvariant(), "_");
        }

        private static bool IsNonEmptyString(string value)
        {
            return value != null && value.Trim().Length > 0;
        }

        private static JsonNode GetProperty(JsonObject obj, string key)
        {
            return obj != null && obj.TryGetPropertyValue(key, out var node) ? node : null;
        }

        private static JsonNode CloneNode(JsonNode node)
        {
            return node == null ? null : GeoCartoAssets.Clone(node);
        }

        private static JsonNode IntegerNode(BigInteger value)
        {
            if (value >= long.MinValue && value <= long.MaxValue)
                return JsonValue.Create((long)value);
            return JsonNode.Parse(value.ToString(CultureInfo.InvariantCulture));
        }

        private static JsonNode FloatNode(double value)
        {
            var text = value.ToString("R", CultureInfo.InvariantCulture);
            if (text.IndexOf('.') < 0 && text.IndexOf('e') < 0 && text.IndexOf('E') < 0)
                text += ".0";
            return JsonNode.Parse(text);
        }

        private static JsonArray RgbArray(int[] color)
        {
            var array = new JsonArray();
            array.Add(JsonValue.Create(color[0]));
            array.Add(JsonValue.Create(color[1]));
            array.Add(JsonValue.Create(color[2]));
            return array;
        }

        // -----------------------------------------------------------------
        // JSON value inspection helpers
        // -----------------------------------------------------------------

        private static bool TryGetElement(JsonNode node, out JsonElement element)
        {
            element = default;
            if (node is JsonValue value)
            {
                try
                {
                    if (value.TryGetValue<JsonElement>(out element))
                        return true;
                }
                catch (Exception)
                {
                }
            }
            return false;
        }

        private static bool TryGetString(JsonNode node, out string value)
        {
            value = null;
            if (node is not JsonValue jsonValue)
                return false;
            if (TryGetElement(node, out var element))
                return element.ValueKind == JsonValueKind.String && (value = element.GetString()) != null;
            if (jsonValue.TryGetValue<string>(out var text))
            {
                value = text;
                return true;
            }
            return false;
        }

        private static string GetString(JsonNode node)
        {
            return TryGetString(node, out var value) ? value : null;
        }

        private static bool IsNonEmptyText(JsonNode node)
        {
            return TryGetString(node, out var text) && text.Trim().Length > 0;
        }

        private static bool IsBoolNode(JsonNode node)
        {
            if (node is not JsonValue jsonValue)
                return false;
            if (TryGetElement(node, out var element))
                return element.ValueKind == JsonValueKind.True || element.ValueKind == JsonValueKind.False;
            return jsonValue.TryGetValue<bool>(out _);
        }

        private static bool ReadBool(JsonNode node)
        {
            if (node is JsonValue jsonValue && jsonValue.TryGetValue<bool>(out var value))
                return value;
            return false;
        }

        private static bool TryGetInteger(JsonNode node, out BigInteger value)
        {
            value = default;
            if (node is not JsonValue jsonValue)
                return false;
            if (TryGetElement(node, out var element))
            {
                if (element.ValueKind != JsonValueKind.Number)
                    return false;
                var raw = element.GetRawText();
                if (!IntegerTokenRegex.IsMatch(raw))
                    return false;
                return BigInteger.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
            }
            if (jsonValue.GetValueKind() != JsonValueKind.Number)
                return false;
            if (jsonValue.TryGetValue<bool>(out _))
                return false;
            if (jsonValue.TryGetValue<int>(out var i)) { value = i; return true; }
            if (jsonValue.TryGetValue<long>(out var l)) { value = l; return true; }
            if (jsonValue.TryGetValue<short>(out var s)) { value = s; return true; }
            if (jsonValue.TryGetValue<byte>(out var b)) { value = b; return true; }
            if (jsonValue.TryGetValue<sbyte>(out var sb)) { value = sb; return true; }
            if (jsonValue.TryGetValue<uint>(out var ui)) { value = ui; return true; }
            if (jsonValue.TryGetValue<ulong>(out var ul)) { value = ul; return true; }
            if (jsonValue.TryGetValue<ushort>(out var us)) { value = us; return true; }
            return false;
        }

        private static bool IsNumberNode(JsonNode node)
        {
            if (node is not JsonValue jsonValue)
                return false;
            if (TryGetElement(node, out var element))
            {
                if (element.ValueKind != JsonValueKind.Number)
                    return false;
                if (!element.TryGetDouble(out var number))
                    return false;
                return double.IsFinite(number);
            }
            if (jsonValue.GetValueKind() != JsonValueKind.Number)
                return false;
            if (jsonValue.TryGetValue<double>(out var d)) return double.IsFinite(d);
            if (jsonValue.TryGetValue<float>(out var f)) return float.IsFinite(f);
            if (jsonValue.TryGetValue<decimal>(out _)) return true;
            return TryGetInteger(node, out _);
        }

        private static double ReadNumber(JsonNode node)
        {
            if (TryGetElement(node, out var element))
                return element.GetDouble();
            if (node is JsonValue jsonValue)
            {
                if (jsonValue.TryGetValue<double>(out var d)) return d;
                if (jsonValue.TryGetValue<float>(out var f)) return f;
                if (jsonValue.TryGetValue<decimal>(out var m)) return (double)m;
            }
            if (TryGetInteger(node, out var value))
                return (double)value;
            throw new InvalidOperationException("number expected");
        }

        private static bool TryGetRgb(JsonNode node, out int[] rgb)
        {
            rgb = null;
            if (node is not JsonArray array || array.Count != 3)
                return false;
            var channels = new int[3];
            for (var i = 0; i < 3; i++)
            {
                if (!TryGetInteger(array[i], out var channel) || channel < 0 || channel > 255)
                    return false;
                channels[i] = (int)channel;
            }
            rgb = channels;
            return true;
        }

        // -----------------------------------------------------------------
        // Python-like formatting helpers for error messages
        // -----------------------------------------------------------------

        private static string PyStrNode(JsonNode node)
        {
            if (node == null)
                return "None";
            if (TryGetString(node, out var text))
                return text;
            if (TryGetElement(node, out var element))
            {
                switch (element.ValueKind)
                {
                    case JsonValueKind.Null: return "None";
                    case JsonValueKind.True: return "True";
                    case JsonValueKind.False: return "False";
                    case JsonValueKind.String: return element.GetString();
                    case JsonValueKind.Number: return PyReprNumber(element);
                    default: return PyRepr(element);
                }
            }
            if (IsBoolNode(node))
                return ReadBool(node) ? "True" : "False";
            if (TryGetInteger(node, out var integer))
                return integer.ToString(CultureInfo.InvariantCulture);
            if (IsNumberNode(node))
                return PyReprDouble(ReadNumber(node));
            return PyRepr(node);
        }

        private static string PyRepr(JsonNode node)
        {
            if (node == null)
                return "None";
            if (TryGetElement(node, out var element))
                return PyRepr(element);
            if (TryGetString(node, out var text))
                return PyReprString(text);
            if (IsBoolNode(node))
                return ReadBool(node) ? "True" : "False";
            if (TryGetInteger(node, out var integer))
                return integer.ToString(CultureInfo.InvariantCulture);
            if (IsNumberNode(node))
                return PyReprDouble(ReadNumber(node));
            if (node is JsonArray array)
                return "[" + string.Join(", ", array.Select(PyRepr)) + "]";
            if (node is JsonObject obj)
            {
                var parts = obj.Select(kv => PyReprString(kv.Key) + ": " + PyRepr(kv.Value));
                return "{" + string.Join(", ", parts) + "}";
            }
            return node.ToJsonString();
        }

        private static string PyRepr(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null:
                    return "None";
                case JsonValueKind.True:
                    return "True";
                case JsonValueKind.False:
                    return "False";
                case JsonValueKind.String:
                    return PyReprString(element.GetString());
                case JsonValueKind.Number:
                    return PyReprNumber(element);
                case JsonValueKind.Array:
                    return "[" + string.Join(", ", element.EnumerateArray().Select(PyRepr)) + "]";
                case JsonValueKind.Object:
                {
                    var parts = element.EnumerateObject()
                        .Select(p => PyReprString(p.Name) + ": " + PyRepr(p.Value));
                    return "{" + string.Join(", ", parts) + "}";
                }
                default:
                    return element.GetRawText();
            }
        }

        private static string PyReprNumber(JsonElement element)
        {
            var raw = element.GetRawText();
            if (IntegerTokenRegex.IsMatch(raw))
                return raw;
            if (element.TryGetDouble(out var number))
                return PyReprDouble(number);
            return raw;
        }

        private static string PyReprDouble(double value)
        {
            if (double.IsNaN(value))
                return "nan";
            if (double.IsPositiveInfinity(value))
                return "inf";
            if (double.IsNegativeInfinity(value))
                return "-inf";
            var text = value.ToString("R", CultureInfo.InvariantCulture);
            if (text.IndexOf('.') < 0 && text.IndexOf('e') < 0 && text.IndexOf('E') < 0)
                text += ".0";
            return text.Replace("E", "e");
        }

        private static string PyReprStringOrNull(string value)
        {
            return value == null ? "None" : PyReprString(value);
        }

        private static string PyReprString(string value)
        {
            if (value == null)
                return "None";
            var hasSingle = value.IndexOf('\'') >= 0;
            var hasDouble = value.IndexOf('"') >= 0;
            var quote = hasSingle && !hasDouble ? '"' : '\'';
            var builder = new StringBuilder();
            builder.Append(quote);
            foreach (var c in value)
            {
                switch (c)
                {
                    case '\\':
                        builder.Append("\\\\");
                        break;
                    case '\n':
                        builder.Append("\\n");
                        break;
                    case '\r':
                        builder.Append("\\r");
                        break;
                    case '\t':
                        builder.Append("\\t");
                        break;
                    case '\b':
                        builder.Append("\\x08");
                        break;
                    case '\f':
                        builder.Append("\\x0c");
                        break;
                    case '\0':
                        builder.Append("\\x00");
                        break;
                    default:
                        if (c == quote)
                        {
                            builder.Append('\\');
                            builder.Append(c);
                        }
                        else if (char.IsControl(c))
                        {
                            builder.Append("\\x");
                            builder.Append(((int)c).ToString("x2", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            builder.Append(c);
                        }
                        break;
                }
            }
            builder.Append(quote);
            return builder.ToString();
        }
    }
}

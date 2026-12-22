using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ArcGISProMCP.Bridge;

namespace ArcGISProMCP.Commands
{
    /// <summary>
    /// Deterministic cartography lookups and palette/template data served
    /// directly from the add-in (C#), replacing the per-call Python child
    /// process these four tools used to need. The preset JSON documents are
    /// the same embedded GeoCarto assets the Python engine ships, so the
    /// output stays identical while calls drop to sub-millisecond time.
    /// </summary>
    internal static class CartographyDataCommands
    {
        private const string Group = "cartography";

        private static readonly Lazy<JsonObject> Presets =
            new Lazy<JsonObject>(() => LoadAsset("journal-presets.json"));
        private static readonly Lazy<JsonObject> Templates =
            new Lazy<JsonObject>(() => LoadAsset("academic-templates.json"));

        private static readonly Dictionary<string, string> SystemAliases =
            new Dictionary<string, string>(StringComparer.Ordinal)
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

        private static readonly string[] LandcoverLevels = { "primary", "secondary", "all" };

        // Order and defaults mirror template_presets.TEMPLATE_STYLE_DEFAULTS.
        private static readonly (string Name, object Default)[] TemplateStyleDefaults =
        {
            ("scalebar_unit", "kilometers"),
            ("scalebar_divisions", 4),
            ("scalebar_subdivisions", 2),
            ("legend_show_layer_name", false),
            ("legend_show_heading", false),
            ("graticule_style", "grid"),
            ("legend_title_pt", 11.0),
            ("legend_item_pt", 9.0),
            ("note_offset_mm", 11.0),
            ("title_pt", 22.0),
            ("title_offset_mm", 12.0),
            ("neatline_outer_pt", 1.2),
            ("neatline_inner_pt", 0.35),
            ("neatline_gap_mm", 1.8),
        };

        public static void Register()
        {
            CommandRouter.Register("get_thematic_preset", Group,
                "Resolve a thematic pattern preset by ID or alias (C# fast path).",
                GetThematicPreset);
            CommandRouter.Register("get_landcover_table", Group,
                "Land-cover classes as unique-value colour rows (C# fast path).",
                GetLandcoverTable);
            CommandRouter.Register("sample_palette", Group,
                "Interpolate a publication palette to N RGB classes (C# fast path).",
                SamplePalette);
            CommandRouter.Register("list_academic_templates", Group,
                "List GeoCarto academic templates and presets (C# fast path).",
                ListAcademicTemplates);
        }

        // ------------------------------------------------------------ resources

        private static JsonObject LoadAsset(string fileName)
        {
            var resource = "geocarto/geocarto_pro/assets/" + fileName;
            var assembly = typeof(CartographyDataCommands).Assembly;
            using (var stream = assembly.GetManifestResourceStream(resource))
            {
                if (stream == null)
                    throw new InvalidOperationException(
                        "Embedded asset not found: " + resource);
                using (var reader = new StreamReader(stream, System.Text.Encoding.UTF8))
                {
                    return JsonNode.Parse(reader.ReadToEnd()) as JsonObject
                        ?? throw new InvalidOperationException(
                            "Embedded asset is not a JSON object: " + resource);
                }
            }
        }

        private static JsonElement ToElement(JsonNode node)
            => JsonSerializer.SerializeToElement(node);

        private static JsonNode Clone(JsonNode node) => JsonNode.Parse(node.ToJsonString());

        private static string NormaliseKey(string text)
            => Regex.Replace((text ?? "").Trim().ToLowerInvariant(), @"[\s_\-]+", "");

        private static string NormaliseSystemName(string name)
        {
            var key = Regex.Replace((name ?? "").Trim().ToLowerInvariant(), @"[\s\-]+", "_");
            return SystemAliases.TryGetValue(key, out var mapped) ? mapped : key;
        }

        private static string NormalisePaletteName(string name)
            => Regex.Replace((name ?? "").Trim().ToLowerInvariant(), @"[\s\-]+", "_");

        // ------------------------------------------------------------ tools

        private static object GetThematicPreset(Params parameters)
        {
            var topic = parameters.Require("topic");
            if (string.IsNullOrWhiteSpace(topic))
                throw new ArgumentException("topic must be a non-empty string");
            var english = parameters.GetBool("english");
            var raw = Presets.Value["thematic_presets"];
            IEnumerable<(string Id, JsonObject Preset)> items;
            if (raw is JsonObject obj)
            {
                items = obj.Select(kv => (kv.Key,
                    kv.Value as JsonObject ?? new JsonObject()));
            }
            else if (raw is JsonArray arr)
            {
                items = arr.OfType<JsonObject>().Select(entry =>
                    (entry["id"]?.ToString(), entry));
            }
            else
            {
                items = Array.Empty<(string, JsonObject)>();
            }
            var wanted = NormaliseKey(topic);
            foreach (var (id, preset) in items)
            {
                if (preset == null) continue;
                var keys = new HashSet<string> { NormaliseKey(id) };
                if (preset["aliases"] is JsonArray aliases)
                {
                    foreach (var alias in aliases)
                        if (alias != null) keys.Add(NormaliseKey(alias.ToString()));
                }
                if (!keys.Contains(wanted)) continue;

                var result = (JsonObject)Clone(preset);
                var suffix = english ? "en" : "zh";
                result["legend_title"] = result["legend_title_" + suffix]?.ToString() ?? "";
                result["unit"] = result["unit_" + suffix]?.ToString() ?? "";
                result["source_note"] = result["source_note_" + suffix]?.ToString() ?? "";
                result["language"] = suffix;
                return ToElement(result);
            }
            throw new InvalidOperationException(
                $"Unknown thematic preset or alias '{topic}'; available: "
                + string.Join(", ", items.Select(i => i.Id)));
        }

        private static object GetLandcoverTable(Params parameters)
        {
            var systemName = parameters.Require("system_name");
            var english = parameters.GetBool("english");
            var level = (parameters.GetString("level", "all") ?? "all").Trim().ToLowerInvariant();
            if (!LandcoverLevels.Contains(level))
                throw new ArgumentException(
                    "level must be one of " + string.Join(", ", LandcoverLevels));

            var systems = Presets.Value["landcover_systems"] as JsonObject
                ?? throw new InvalidOperationException("Preset file has no landcover_systems.");
            var key = NormaliseSystemName(systemName);
            if (!systems.TryGetPropertyValue(key, out var systemNode)
                || systemNode is not JsonObject system)
            {
                throw new InvalidOperationException(
                    $"Unknown land-cover system '{systemName}'; available: "
                    + string.Join(", ", systems.Select(kv => kv.Key).OrderBy(x => x, StringComparer.Ordinal)));
            }
            var entries = (system["classes"] as JsonArray ?? new JsonArray())
                .OfType<JsonObject>().ToList();
            bool HasParent(JsonObject e) => e.ContainsKey("parent_code");

            if (level == "primary")
                entries = entries.Where(e => !HasParent(e)).ToList();
            else if (level == "secondary")
                entries = entries.Where(e => HasParent(e)).ToList();
            else if (key == "cnlucc")
                entries = entries.Where(e => !HasParent(e))
                    .Concat(entries.Where(e => HasParent(e))).ToList();

            var field = english ? "en" : "zh";
            var table = new List<List<object>>();
            foreach (var entry in entries)
            {
                var rgb = (entry["rgb"] as JsonArray ?? new JsonArray())
                    .Select(v => (object)(v?.GetValue<int>() ?? 0)).ToList();
                table.Add(new List<object>
                {
                    entry["code"]?.GetValue<int>() ?? 0,
                    entry[field]?.ToString() ?? "",
                    rgb,
                });
            }
            return table;
        }

        private static object SamplePalette(Params parameters)
        {
            var paletteName = parameters.Require("palette_name");
            var nClasses = parameters.GetInt("n_classes");
            if (nClasses < 2)
                throw new ArgumentException("n_classes must be an integer >= 2");
            var reverse = parameters.GetBool("reverse");

            var palettes = Presets.Value["palettes"] as JsonObject
                ?? throw new InvalidOperationException("Preset file has no palettes.");
            var key = NormalisePaletteName(paletteName);
            if (!palettes.TryGetPropertyValue(key, out var paletteNode) || paletteNode == null)
            {
                throw new InvalidOperationException(
                    $"Unknown palette '{paletteName}'; available: "
                    + string.Join(", ", palettes.Select(kv => kv.Key).OrderBy(x => x, StringComparer.Ordinal)));
            }
            var colorsNode = paletteNode is JsonObject po ? po["colors_rgb"] : paletteNode;
            var raw = colorsNode as JsonArray;
            if (raw == null || raw.Count < 2)
                throw new InvalidOperationException(
                    $"Palette '{paletteName}' needs at least 2 colors.");
            var palette = new List<int[]>();
            foreach (var item in raw)
            {
                if (item is not JsonArray channels || channels.Count != 3)
                    throw new InvalidOperationException(
                        $"Palette '{paletteName}' contains an invalid RGB triple.");
                var triple = new int[3];
                for (int c = 0; c < 3; c++)
                {
                    var value = channels[c]?.GetValue<int>() ?? -1;
                    if (value < 0 || value > 255)
                        throw new InvalidOperationException(
                            $"Palette '{paletteName}' contains an out-of-range RGB channel.");
                    triple[c] = value;
                }
                palette.Add(triple);
            }
            if (reverse) palette.Reverse();
            if (nClasses == palette.Count)
                return palette.Select(t => new List<int>(t)).ToList();

            var result = new List<List<int>>();
            for (int index = 0; index < nClasses; index++)
            {
                double position = index * (palette.Count - 1) / (double)(nClasses - 1);
                int lower = (int)Math.Floor(position);
                int upper = Math.Min(palette.Count - 1, lower + 1);
                double fraction = position - lower;
                var color = new List<int>();
                for (int channel = 0; channel < 3; channel++)
                {
                    double value = palette[lower][channel]
                                   + (palette[upper][channel] - palette[lower][channel]) * fraction;
                    int rounded = (int)Math.Round(value, MidpointRounding.ToEven);
                    color.Add(Math.Max(0, Math.Min(255, rounded)));
                }
                result.Add(color);
            }
            return result;
        }

        private static object ListAcademicTemplates(Params parameters)
        {
            var templates = Templates.Value["templates"] as JsonArray ?? new JsonArray();
            var output = new JsonArray();
            foreach (var node in templates.OfType<JsonObject>())
            {
                output.Add(new JsonObject
                {
                    ["name"] = node["name"]?.ToString() ?? "",
                    ["title"] = node["title"]?.ToString() ?? "",
                    ["description"] = node["description"]?.ToString() ?? "",
                    ["aliases"] = Clone(node["aliases"]) ?? new JsonArray(),
                    ["page_mm"] = DoubleArray(node["page_mm"]),
                    ["frame_rect"] = DoubleArray(node["frame_rect"]),
                    ["english"] = node["english"]?.GetValue<bool>() ?? false,
                    ["font"] = node["font"]?.ToString() ?? "",
                    ["latin_font"] = node["latin_font"]?.ToString() ?? "",
                    ["template_style"] = NormalizeTemplateStyle(node["template_style"] as JsonObject),
                });
            }
            if (Templates.Value["composite_templates"] is JsonArray composites)
            {
                foreach (var node in composites.OfType<JsonObject>())
                {
                    var clone = (JsonObject)Clone(node);
                    if (!clone.ContainsKey("kind")) clone["kind"] = "composite_preset";
                    output.Add(clone);
                }
            }
            return ToElement(output);
        }

        private static JsonArray DoubleArray(JsonNode node)
        {
            var arr = new JsonArray();
            if (node is JsonArray source)
            {
                foreach (var item in source)
                {
                    if (item == null) continue;
                    arr.Add(item.GetValue<double>());
                }
            }
            return arr;
        }

        private static JsonObject NormalizeTemplateStyle(JsonObject style)
        {
            var result = new JsonObject();
            var raw = style ?? new JsonObject();
            foreach (var (name, dflt) in TemplateStyleDefaults)
            {
                var node = raw[name];
                switch (dflt)
                {
                    case string:
                        result[name] = node?.ToString() ?? (string)dflt;
                        break;
                    case bool:
                        result[name] = node?.GetValue<bool>() ?? (bool)dflt;
                        break;
                    case int:
                        result[name] = node?.GetValue<int>() ?? (int)dflt;
                        break;
                    case double:
                        result[name] = node != null ? node.GetValue<double>() : (double)dflt;
                        break;
                }
            }
            return result;
        }
    }
}

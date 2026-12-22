#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ArcGISProMCP.GeoCarto
{
    /// <summary>
    /// Pure C# port of the GeoCarto Python modules <c>map_qa_checker.py</c>
    /// (24-rule academic cartography QA) and <c>export_check.py</c>
    /// (exported PDF/PNG inspection).
    /// </summary>
    internal static class MapQaChecker
    {
        internal sealed class ExportCheckException : Exception
        {
            public ExportCheckException(string message) : base(message) { }
        }

        private sealed record RuleDef(string Id, string Name, string Severity);

        private static readonly RuleDef[] QaRules =
        {
            new RuleDef("QA01_FINAL_WIDTH", "最终图幅宽度", "error"),
            new RuleDef("QA02_MIN_FONT_SIZE", "最终印刷字号", "error"),
            new RuleDef("QA03_FONTS", "中英文字体", "error"),
            new RuleDef("QA04_TITLE_PLACEMENT", "图题位置", "error"),
            new RuleDef("QA05_TEXT_OVERFLOW", "图中文字溢出", "error"),
            new RuleDef("QA06_LEGEND_OVERFLOW", "图例内容溢出", "error"),
            new RuleDef("QA07_ELEMENT_IN_BOUNDS", "图面元素越界", "error"),
            new RuleDef("QA08_BROKEN_SOURCES", "地图数据源断链", "error"),
            new RuleDef("QA09_MAP_FRAME_REFERENCE", "地图框与引用地图", "error"),
            new RuleDef("QA10_BREAKS_VALID", "分级断点合法", "error"),
            new RuleDef("QA11_LEGEND_SYMBOL_MATCH", "图例与实际符号对应", "error"),
            new RuleDef("QA12_CLASS_COLOR_MATCH", "分类颜色与类别对应", "error"),
            new RuleDef("QA13_UNIT_PRECISION", "单位及数值精度", "error"),
            new RuleDef("QA14_SCALEBAR_FRAME", "比例尺与地图框对应", "error"),
            new RuleDef("QA15_CRS_NOTE", "坐标系及投影注记", "error"),
            new RuleDef("QA16_PANEL_LABELS", "多面板编号完整", "error"),
            new RuleDef("QA17_SERIES_EXTENT", "系列图范围一致", "error"),
            new RuleDef("QA18_SERIES_BREAKS_COLORS", "系列图断点与颜色一致", "error"),
            new RuleDef("QA19_COMPLIANCE", "数据来源及地图公开合规", "error"),
            new RuleDef("QA20_FILL_RATIO", "研究区填充率", "error"),
            new RuleDef("QA21_AUX_OCCLUSION", "辅助元素遮挡", "error"),
            new RuleDef("QA22_COLOR_VISION", "灰度与色觉可辨性", "warning"),
            new RuleDef("QA23_EXPORT_RESOLUTION", "导出格式与有效分辨率", "error"),
            new RuleDef("QA24_PDF_FONTS", "PDF 字体嵌入与类型", "error"),
        };

        private static readonly string[] Statuses =
        {
            "pass", "warn", "fail", "unknown", "not_applicable", "manual",
        };

        private static readonly string[] CjkFontTokens =
        {
            "simsun", "simhei", "宋体", "黑体", "yahei", "微软雅黑", "kaiti", "楷体",
            "fangsong", "仿宋", "dengxian", "等线", "song", "hei", "华文", "方正",
        };

        private static readonly string[] LatinFontTokens =
        {
            "times new roman", "times", "latin", "arial", "helvetica", "calibri",
        };

        private static readonly string[] ChineseFontTokens =
            CjkFontTokens.Concat(new[] { "song", "hei" }).ToArray();

        private static readonly string[] AuxiliaryTokens =
        {
            "legend", "locator", "inset", "scale", "north", "title",
            "图例", "区位", "比例尺", "指北针", "标题",
        };

        private static readonly string[] OverflowKeys =
        {
            "is_overflowing", "isOverflowing", "overflowing",
        };

        private const double Eps = 1e-9;

        private static readonly Regex CjkRegex =
            new Regex("[\u4e00-\u9fff]", RegexOptions.Compiled);

        private static readonly Regex PanelPrefixRegex =
            new Regex(@"^\s*[(（]([a-zA-Z])[)）]\s*", RegexOptions.Compiled);

        private static readonly Regex BaseFontRegex =
            new Regex(@"/BaseFont[ \t\r\n\f\v]*/([A-Za-z0-9+\-_,#]+)", RegexOptions.Compiled);

        private static readonly Regex Type3Regex =
            new Regex(@"/Subtype[ \t\r\n\f\v]*/Type3\b", RegexOptions.Compiled);

        private static readonly Regex MediaBoxRegex =
            new Regex(@"/MediaBox[ \t\r\n\f\v]*\[([^\]]+)\]", RegexOptions.Compiled);

        // -----------------------------------------------------------------
        // small JSON helpers (Python semantics over JsonNode)
        // -----------------------------------------------------------------

        private static bool IsNullNode(JsonNode? node)
        {
            if (node == null) return true;
            return node.GetValueKind() == JsonValueKind.Null;
        }

        private static JsonNode? Get(JsonObject? obj, string key)
        {
            if (obj != null && obj.TryGetPropertyValue(key, out var value) && !IsNullNode(value))
                return value;
            return null;
        }

        private static JsonNode? GetWithDefault(JsonObject obj, string key, JsonNode? fallback)
        {
            if (obj.TryGetPropertyValue(key, out var value))
                return IsNullNode(value) ? null : value;
            return fallback;
        }

        private static bool HasKey(JsonObject obj, string key)
        {
            return obj.ContainsKey(key);
        }

        private static JsonNode? First(JsonObject obj, params string[] names)
        {
            foreach (var name in names)
            {
                if (obj.TryGetPropertyValue(name, out var value) && !IsNullNode(value))
                    return value;
            }
            return null;
        }

        private static bool TryNumber(JsonNode? node, out double value)
        {
            value = 0;
            if (node is JsonValue v && v.GetValueKind() == JsonValueKind.Number
                && v.TryGetValue<double>(out value))
                return double.IsFinite(value);
            return false;
        }

        private static bool IsNumber(JsonNode? node)
        {
            return TryNumber(node, out _);
        }

        private static bool IsInt(JsonNode? node)
        {
            if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number)
                return false;
            if (v.TryGetValue<JsonElement>(out var el))
            {
                if (el.ValueKind != JsonValueKind.Number) return false;
                var raw = el.GetRawText();
                if (raw.IndexOf('.') >= 0 || raw.IndexOf('e') >= 0 || raw.IndexOf('E') >= 0)
                    return false;
                return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
            }
            if (v.TryGetValue<long>(out _)) return true;
            if (v.TryGetValue<int>(out _)) return true;
            return false;
        }

        private static int GetIntValue(JsonNode? node)
        {
            if (node is JsonValue v)
            {
                if (v.TryGetValue<int>(out var i)) return i;
                if (TryNumber(node, out var d)) return (int)d;
            }
            return 0;
        }

        private static string? AsString(JsonNode? node)
        {
            if (node is JsonValue v && v.GetValueKind() == JsonValueKind.String
                && v.TryGetValue<string>(out var s))
                return s;
            return null;
        }

        private static bool NonEmptyTextString(string? s)
        {
            return !string.IsNullOrEmpty(s) && s.Trim().Length > 0;
        }

        private static bool NonEmptyText(JsonNode? node)
        {
            return NonEmptyTextString(AsString(node));
        }

        private static bool IsFalseNode(JsonNode? node)
        {
            return node is JsonValue v && v.GetValueKind() == JsonValueKind.False;
        }

        private static bool PyTruthy(JsonNode? node)
        {
            if (IsNullNode(node)) return false;
            if (node is JsonObject o) return o.Count > 0;
            if (node is JsonArray a) return a.Count > 0;
            switch (node!.GetValueKind())
            {
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                case JsonValueKind.String:
                    return (AsString(node) ?? string.Empty).Length > 0;
                case JsonValueKind.Number:
                    return TryNumber(node, out var d) ? d != 0 : true;
                default: return false;
            }
        }

        private static string GetNumberRawText(JsonValue v)
        {
            if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number)
                return el.GetRawText();
            return v.ToJsonString();
        }

        private static string FormatPyFloat(double value)
        {
            if (double.IsNaN(value)) return "nan";
            if (double.IsInfinity(value)) return value > 0 ? "inf" : "-inf";
            var s = value.ToString("R", CultureInfo.InvariantCulture);
            if (s.IndexOf('E') >= 0 || s.IndexOf('e') >= 0)
            {
                s = s.Replace("E", "e");
                return s;
            }
            if (s.IndexOf('.') < 0)
                s += ".0";
            return s;
        }

        private static string FormatG(double value)
        {
            if (double.IsNaN(value)) return "nan";
            if (double.IsInfinity(value)) return value > 0 ? "inf" : "-inf";
            return value.ToString("G6", CultureInfo.InvariantCulture).Replace("E", "e");
        }

        private static string FormatFixed(double value, int digits)
        {
            return value.ToString("F" + digits.ToString(CultureInfo.InvariantCulture),
                CultureInfo.InvariantCulture);
        }

        private static string PyReprString(string? s)
        {
            if (s == null) return "None";
            char quote = '\'';
            if (s.IndexOf('\'') >= 0 && s.IndexOf('"') < 0)
                quote = '"';
            var sb = new StringBuilder();
            sb.Append(quote);
            foreach (char c in s)
            {
                if (c == '\\') { sb.Append('\\'); sb.Append('\\'); }
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\t') sb.Append("\\t");
                else if (c == '\b') sb.Append("\\b");
                else if (c == '\f') sb.Append("\\f");
                else if (c == '\v') sb.Append("\\v");
                else if (c == '\a') sb.Append("\\a");
                else if (c == '\0') sb.Append("\\x00");
                else if (c == quote) { sb.Append('\\'); sb.Append(c); }
                else if (c < 0x20 || c == 0x7f)
                    sb.Append("\\x").Append(((int)c).ToString("x2", CultureInfo.InvariantCulture));
                else sb.Append(c);
            }
            sb.Append(quote);
            return sb.ToString();
        }

        private static string PyStr(JsonNode? node)
        {
            if (IsNullNode(node)) return "None";
            if (node is JsonObject o)
            {
                var parts = new List<string>();
                foreach (var kv in o)
                    parts.Add(PyReprString(kv.Key) + ": " + PyRepr(kv.Value));
                return "{" + string.Join(", ", parts) + "}";
            }
            if (node is JsonArray a)
            {
                var parts = new List<string>();
                foreach (var item in a)
                    parts.Add(PyRepr(item));
                return "[" + string.Join(", ", parts) + "]";
            }
            switch (node!.GetValueKind())
            {
                case JsonValueKind.True: return "True";
                case JsonValueKind.False: return "False";
                case JsonValueKind.String: return AsString(node) ?? string.Empty;
                case JsonValueKind.Number:
                    if (IsInt(node))
                    {
                        var raw = GetNumberRawText((JsonValue)node);
                        if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lv))
                            return lv.ToString(CultureInfo.InvariantCulture);
                        return raw;
                    }
                    if (TryNumber(node, out var d))
                        return FormatPyFloat(d);
                    return GetNumberRawText((JsonValue)node);
                default: return "None";
            }
        }

        private static string PyRepr(JsonNode? node)
        {
            if (IsNullNode(node)) return "None";
            if (node is JsonValue v && v.GetValueKind() == JsonValueKind.String)
                return PyReprString(AsString(node));
            return PyStr(node);
        }

        private static IEnumerable<JsonNode?> EnumerateIterable(JsonNode? node)
        {
            if (IsNullNode(node)) yield break;
            if (node is JsonArray a)
            {
                for (int i = 0; i < a.Count; i++)
                    yield return a[i];
                yield break;
            }
            if (node is JsonObject o)
            {
                foreach (var kv in o)
                    yield return JsonValue.Create(kv.Key);
                yield break;
            }
            if (node is JsonValue v && v.GetValueKind() == JsonValueKind.String)
            {
                var s = AsString(node) ?? string.Empty;
                foreach (char c in s)
                    yield return JsonValue.Create(c.ToString());
            }
        }

        private static string JoinIterable(JsonNode? node, string sep, int? limit = null)
        {
            var parts = new List<string>();
            foreach (var item in EnumerateIterable(node))
            {
                if (limit.HasValue && parts.Count >= limit.Value) break;
                parts.Add(PyStr(item));
            }
            return string.Join(sep, parts);
        }

        // -----------------------------------------------------------------
        // rule helpers
        // -----------------------------------------------------------------

        private static JsonObject Check(RuleDef rule, string status, string message, string suggestion)
        {
            if (!Statuses.Contains(status)) status = "fail";
            return new JsonObject
            {
                ["id"] = rule.Id,
                ["name"] = rule.Name,
                ["severity"] = rule.Severity,
                ["status"] = status,
                ["passed"] = status == "pass" || status == "warn" || status == "not_applicable",
                ["message"] = message,
                ["suggestion"] = suggestion,
            };
        }

        private static List<string> FontValues(JsonObject spec)
        {
            var values = new List<string>();
            foreach (var key in new[]
            {
                "font", "font_name", "font_family", "latin_font", "chinese_font",
                "font_zh", "font_en", "fonts",
            })
            {
                var value = Get(spec, key);
                if (value is JsonValue && value.GetValueKind() == JsonValueKind.String)
                {
                    var s = AsString(value);
                    if (NonEmptyTextString(s))
                        values.Add(s!.Trim().ToLowerInvariant());
                }
                else if (value is JsonObject obj)
                {
                    foreach (var kv in obj)
                    {
                        var s = AsString(kv.Value);
                        if (NonEmptyTextString(s))
                            values.Add(s!.Trim().ToLowerInvariant());
                    }
                }
                else if (value is JsonArray arr)
                {
                    foreach (var item in arr)
                    {
                        var s = AsString(item);
                        if (NonEmptyTextString(s))
                            values.Add(s!.Trim().ToLowerInvariant());
                    }
                }
            }
            return values;
        }

        private static void CollectTextValues(JsonNode? value, List<string> output)
        {
            if (IsNullNode(value)) return;
            if (value is JsonValue v && v.GetValueKind() == JsonValueKind.String)
            {
                output.Add(AsString(value) ?? string.Empty);
                return;
            }
            if (value is JsonObject obj)
            {
                foreach (var kv in obj)
                    CollectTextValues(kv.Value, output);
                return;
            }
            if (value is JsonArray arr)
            {
                foreach (var item in arr)
                    CollectTextValues(item, output);
                return;
            }
        }

        private static IEnumerable<(string Field, string Text)> IterDisplayTexts(JsonObject spec)
        {
            foreach (var key in new[]
            {
                "title", "main_title", "legend_title", "source_note", "crs_note",
                "data_source", "source", "crs",
            })
            {
                var value = Get(spec, key);
                if (NonEmptyText(value))
                    yield return (key, AsString(value)!);
            }
            foreach (var key in new[]
            {
                "titles", "legend_titles", "class_labels", "labels", "texts",
            })
            {
                var values = new List<string>();
                CollectTextValues(Get(spec, key), values);
                for (int index = 0; index < values.Count; index++)
                {
                    if (NonEmptyTextString(values[index]))
                        yield return (key + "[" + index.ToString(CultureInfo.InvariantCulture) + "]", values[index]);
                }
            }
            var uniqueValues = Get(spec, "unique_values");
            if (uniqueValues is JsonArray uv)
            {
                for (int index = 0; index < uv.Count; index++)
                {
                    var item = uv[index];
                    if (item is JsonArray itemArr && itemArr.Count >= 2 && NonEmptyText(itemArr[1]))
                        yield return ("unique_values[" + index.ToString(CultureInfo.InvariantCulture) + "]",
                            AsString(itemArr[1])!);
                    else if (item is JsonObject itemObj && NonEmptyText(Get(itemObj, "label")))
                        yield return ("unique_values[" + index.ToString(CultureInfo.InvariantCulture) + "]",
                            AsString(Get(itemObj, "label"))!);
                }
            }
        }

        private static JsonNode? MainTitle(JsonObject spec)
        {
            var title = First(spec, "title", "main_title");
            if (title == null)
            {
                var titles = Get(spec, "titles");
                if (titles is JsonArray arr && arr.Count > 0)
                    title = arr[0];
            }
            return title;
        }

        private static List<JsonObject> ElementDicts(JsonObject layout)
        {
            var result = new List<JsonObject>();
            var raw = Get(layout, "elements");
            if (raw is JsonArray arr)
            {
                foreach (var item in arr)
                    if (item is JsonObject o) result.Add(o);
                return result;
            }
            if (raw is JsonObject obj)
            {
                foreach (var kv in obj)
                {
                    if (kv.Value is JsonObject val)
                    {
                        var copy = (JsonObject)val.DeepClone();
                        if (!copy.ContainsKey("name"))
                            copy["name"] = kv.Key;
                        result.Add(copy);
                    }
                }
            }
            return result;
        }

        private sealed class OrderedMap<T>
        {
            private readonly List<string> _keys = new List<string>();
            private readonly Dictionary<string, T> _values = new Dictionary<string, T>(StringComparer.Ordinal);

            public void Set(string key, T value)
            {
                if (!_values.ContainsKey(key)) _keys.Add(key);
                _values[key] = value;
            }

            public bool TryGet(string key, out T value)
            {
                return _values.TryGetValue(key, out value!);
            }

            public IReadOnlyList<string> Keys => _keys;
            public int Count => _keys.Count;
        }

        private static OrderedMap<JsonNode?>? ElementRects(JsonObject layout)
        {
            var raw = Get(layout, "elements");
            if (raw is JsonObject obj)
            {
                var map = new OrderedMap<JsonNode?>();
                foreach (var kv in obj)
                    map.Set(kv.Key, kv.Value);
                return map;
            }
            if (raw is JsonArray arr)
            {
                var map = new OrderedMap<JsonNode?>();
                for (int index = 0; index < arr.Count; index++)
                {
                    if (arr[index] is not JsonObject item) continue;
                    var rect = Get(item, "rect");
                    if (ParseRect(rect) == null) continue;
                    var nameNode = Get(item, "name");
                    string name = PyTruthy(nameNode)
                        ? PyStr(nameNode)
                        : "element_" + index.ToString(CultureInfo.InvariantCulture);
                    map.Set(name, rect);
                }
                return map;
            }
            return null;
        }

        private static List<string> CollectFonts(JsonObject spec, JsonObject layout)
        {
            var values = FontValues(spec);
            var lf = Get(layout, "fonts");
            if (lf is JsonArray fontsArr)
            {
                foreach (var item in fontsArr)
                {
                    var s = AsString(item);
                    if (NonEmptyTextString(s))
                        values.Add(s!.Trim().ToLowerInvariant());
                }
            }
            else if (lf is JsonValue lv && lv.GetValueKind() == JsonValueKind.String)
            {
                foreach (char c in AsString(lf) ?? string.Empty)
                {
                    var cs = c.ToString();
                    if (NonEmptyTextString(cs))
                        values.Add(cs.ToLowerInvariant());
                }
            }
            else if (lf is JsonObject fo)
            {
                foreach (var kv in fo)
                {
                    var s = kv.Key;
                    if (NonEmptyTextString(s))
                        values.Add(s.Trim().ToLowerInvariant());
                }
            }
            foreach (var item in ElementDicts(layout))
            {
                var name = AsString(Get(item, "font_name"));
                if (NonEmptyTextString(name))
                    values.Add(name!.Trim().ToLowerInvariant());
            }
            var unique = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var v in values)
            {
                if (seen.Add(v)) unique.Add(v);
            }
            return unique;
        }

        private static List<double> CollectFontSizes(JsonObject spec, JsonObject layout)
        {
            var values = new List<double>();
            foreach (var source in new[] { Get(spec, "font_sizes_pt"), Get(layout, "font_sizes_pt") })
            {
                if (source is JsonArray arr)
                {
                    foreach (var item in arr)
                        if (TryNumber(item, out var d)) values.Add(d);
                }
                else if (TryNumber(source, out var single))
                {
                    values.Add(single);
                }
            }
            foreach (var item in ElementDicts(layout))
            {
                foreach (var key in new[] { "font_size_pt", "title_size_pt", "item_size_pt" })
                {
                    if (TryNumber(Get(item, key), out var d))
                        values.Add(d);
                }
            }
            return values;
        }

        private static List<JsonObject>? DeclaredFrames(JsonObject layout)
        {
            var frames = Get(layout, "frames");
            if (frames is JsonArray arr)
            {
                var list = new List<JsonObject>();
                foreach (var item in arr)
                    if (item is JsonObject o) list.Add(o);
                return list;
            }
            var built = new List<JsonObject>();
            foreach (var item in ElementDicts(layout))
            {
                if (AsString(Get(item, "kind")) == "map_frame")
                {
                    var o = new JsonObject
                    {
                        ["name"] = Get(item, "name")?.DeepClone(),
                        ["map"] = Get(item, "map")?.DeepClone(),
                    };
                    built.Add(o);
                }
            }
            return built.Count > 0 ? built : null;
        }

        private static List<JsonObject>? DeclaredScalebars(JsonObject layout)
        {
            var scalebars = Get(layout, "scalebars");
            if (scalebars is JsonArray arr)
            {
                var list = new List<JsonObject>();
                foreach (var item in arr)
                    if (item is JsonObject o) list.Add(o);
                return list;
            }
            var built = new List<JsonObject>();
            foreach (var item in ElementDicts(layout))
            {
                if (AsString(Get(item, "kind")) == "scalebar")
                    built.Add(item);
            }
            return built.Count > 0 ? built : null;
        }

        private static List<JsonObject>? DeclaredLegends(JsonObject layout)
        {
            var legends = Get(layout, "legends");
            if (legends is JsonArray arr)
            {
                var list = new List<JsonObject>();
                foreach (var item in arr)
                    if (item is JsonObject o) list.Add(o);
                return list;
            }
            var built = new List<JsonObject>();
            foreach (var item in ElementDicts(layout))
            {
                if (AsString(Get(item, "kind")) == "legend")
                    built.Add(item);
            }
            return built.Count > 0 ? built : null;
        }

        private static double[]? ParseRect(JsonNode? value)
        {
            if (value is JsonArray arr && arr.Count == 4)
            {
                var nums = new double[4];
                for (int i = 0; i < 4; i++)
                    if (!TryNumber(arr[i], out nums[i])) return null;
                return nums;
            }
            if (value is JsonObject obj)
            {
                var x = Get(obj, "x");
                var y = Get(obj, "y");
                var width = obj.TryGetPropertyValue("w", out var wv) ? wv : Get(obj, "width");
                var height = obj.TryGetPropertyValue("h", out var hv) ? hv : Get(obj, "height");
                if (TryNumber(x, out var xv) && TryNumber(y, out var yv)
                    && TryNumber(width, out var wd) && TryNumber(height, out var ht))
                    return new[] { xv, yv, wd, ht };
            }
            return null;
        }

        private static double[]? ParsePage(JsonNode? value)
        {
            if (value is JsonArray arr && arr.Count == 2)
            {
                if (TryNumber(arr[0], out var w) && w > 0 && TryNumber(arr[1], out var h) && h > 0)
                    return new[] { w, h };
                return null;
            }
            if (value is JsonObject obj)
            {
                var width = obj.TryGetPropertyValue("width", out var wv) ? wv : Get(obj, "w");
                var height = obj.TryGetPropertyValue("height", out var hv) ? hv : Get(obj, "h");
                if (TryNumber(width, out var w) && TryNumber(height, out var h) && w > 0 && h > 0)
                    return new[] { w, h };
            }
            return null;
        }

        private static double OverlapArea(double[] left, double[] right)
        {
            double ax = left[0], ay = left[1], aw = left[2], ah = left[3];
            double bx = right[0], by = right[1], bw = right[2], bh = right[3];
            double width = Math.Min(ax + aw, bx + bw) - Math.Max(ax, bx);
            double height = Math.Min(ay + ah, by + bh) - Math.Max(ay, by);
            if (width <= Eps || height <= Eps) return 0.0;
            return width * height;
        }

        private static bool IsAuxiliary(string name)
        {
            var lowered = name.Trim().ToLowerInvariant();
            return AuxiliaryTokens.Any(token => lowered.Contains(token));
        }

        private static int[]? ValidRgb(JsonNode? value)
        {
            if (value is not JsonArray arr || arr.Count != 3) return null;
            var channels = new int[3];
            for (int i = 0; i < 3; i++)
            {
                var ch = arr[i];
                if (!IsInt(ch)) return null;
                int c = GetIntValue(ch);
                if (c < 0 || c > 255) return null;
                channels[i] = c;
            }
            return channels;
        }

        private static string FormatFloatTuple(double[] values)
        {
            return "(" + string.Join(", ", values.Select(FormatPyFloat)) + ")";
        }

        // -----------------------------------------------------------------
        // the 24 rules
        // -----------------------------------------------------------------

        private static JsonObject Qa01(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            var rule = QaRules[0];
            var page = PyTruthy(Get(layout, "page_mm")) ? Get(layout, "page_mm") : Get(spec, "page_mm");
            if (IsNullNode(page) && TryNumber(Get(layout, "page_width_mm"), out _))
            {
                var widthNode = Get(layout, "page_width_mm");
                JsonNode? heightNode;
                if (layout.TryGetPropertyValue("page_height_mm", out var hv))
                    heightNode = IsNullNode(hv) ? null : hv;
                else
                    heightNode = JsonValue.Create(0);
                page = new JsonArray(widthNode?.DeepClone(), heightNode?.DeepClone());
            }
            var pageSize = page != null ? ParsePage(page) : null;
            var prof = profile != null && profile.Count > 0 ? profile : null;
            var profileWidth = prof != null ? Get(prof, "width_mm") : null;
            var target = PyTruthy(profileWidth) ? profileWidth : Get(spec, "target_width_mm");
            if (pageSize == null || !IsNumber(target))
            {
                var missing = new List<string>();
                if (pageSize == null) missing.Add("page_mm");
                if (!IsNumber(target)) missing.Add("target_width_mm/profile.width_mm");
                return Check(rule, "unknown",
                    "缺少" + string.Join("、", missing) + "，无法核对最终图幅宽度。",
                    "传入页面尺寸与目标宽度（profile 或 target_width_mm）。");
            }
            double tol;
            if (prof != null && prof.TryGetPropertyValue("width_tolerance_mm", out var tolNode))
                tol = TryNumber(tolNode, out var tv) ? tv : 1.0;
            else if (spec.TryGetPropertyValue("width_tolerance_mm", out var stol))
                tol = TryNumber(stol, out var sv) ? sv : 1.0;
            else
                tol = 1.0;
            TryNumber(target, out var targetVal);
            double diff = Math.Abs(pageSize[0] - targetVal);
            if (diff <= tol)
                return Check(rule, "pass",
                    "成品宽度 " + FormatFixed(pageSize[0], 1) + " mm，与目标 "
                    + FormatFixed(targetVal, 1) + " mm 一致。",
                    "保持成品宽度。");
            return Check(rule, "fail",
                "成品宽度 " + FormatFixed(pageSize[0], 1) + " mm，与目标 "
                + FormatFixed(targetVal, 1) + " mm 相差 " + FormatFixed(diff, 1) + " mm。",
                "按目标期刊/学位论文版心设置页面宽度。");
        }

        private static JsonObject Qa02(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            var rule = QaRules[1];
            var prof = profile != null && profile.Count > 0 ? profile : null;
            var floorCandidate = prof != null ? Get(prof, "min_font_pt") : null;
            var floorNode = PyTruthy(floorCandidate) ? floorCandidate : Get(spec, "min_font_pt");
            if (floorNode == null && prof != null && Get(prof, "final_font_pt") is JsonObject finalFont)
            {
                var vals = new List<double>();
                foreach (var kv in finalFont)
                    if (TryNumber(kv.Value, out var v)) vals.Add(v);
                if (vals.Count > 0)
                    floorNode = JsonValue.Create(vals.Min());
            }
            double floor = 7.0;
            if (floorNode != null && TryNumber(floorNode, out var fv))
                floor = fv;
            var sizes = CollectFontSizes(spec, layout);
            if (sizes.Count == 0)
                return Check(rule, "unknown", "未提供字号信息，无法核对印刷字号。",
                    "传入 font_sizes_pt 或 inspect_layout 元素字号。");
            var below = sizes.Where(s => s < floor - 1e-9).Distinct().OrderBy(s => s).ToList();
            if (below.Count > 0)
                return Check(rule, "fail",
                    "存在小于 " + FormatFixed(floor, 1) + " pt 的字号："
                    + string.Join("、", below.Select(FormatG)) + "。",
                    "按成品尺寸把字号调到 ≥ " + FormatG(floor) + " pt。");
            return Check(rule, "pass",
                "最小字号 " + FormatG(sizes.Min()) + " pt，满足 ≥ " + FormatG(floor) + " pt。",
                "保持字号不低于成品下限。");
        }

        private static JsonObject Qa03(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            var rule = QaRules[2];
            var fonts = CollectFonts(spec, layout);
            if (fonts.Count == 0)
                return Check(rule, "unknown", "未提供字体信息，无法核验中英文字体规范。",
                    "补充 font/font_name，或传入布局元素字体。");
            bool english = PyTruthy(Get(spec, "english"));
            if (english)
            {
                foreach (var (field, text) in IterDisplayTexts(spec))
                {
                    if (CjkRegex.IsMatch(text))
                    {
                        var snippet = text.Length > 40 ? text.Substring(0, 40) : text;
                        return Check(rule, "fail",
                            "英文模式仍含中文字符：" + field + "=" + PyReprString(snippet) + "。",
                            "英文模式标题、图例、类别与注记全部改为英文。");
                    }
                }
                var cjk = fonts.Where(font => CjkFontTokens.Any(t => font.Contains(t))).ToList();
                if (cjk.Count > 0)
                    return Check(rule, "fail", "英文模式使用了中文字体：" + string.Join("、", cjk) + "。",
                        "英文模式统一使用 Times New Roman 或 Latin 字体。");
                if (fonts.All(font => LatinFontTokens.Any(t => font.Contains(t))))
                    return Check(rule, "pass", "英文模式字体符合 Latin/Times New Roman 规范。", "保持字体一致。");
                return Check(rule, "fail",
                    "英文模式字体不在 Times New Roman/Latin 白名单：" + string.Join("、", fonts) + "。",
                    "统一改为 Times New Roman 或 Latin 字体。");
            }
            bool hasChinese = fonts.Any(font => ChineseFontTokens.Any(t => font.Contains(t)));
            var unknownFonts = fonts.Where(font =>
                !ChineseFontTokens.Any(t => font.Contains(t)) &&
                !LatinFontTokens.Any(t => font.Contains(t))).ToList();
            if (hasChinese && unknownFonts.Count == 0)
                return Check(rule, "pass", "中文模式使用宋体/黑体等中文字体（可搭配 Latin 数字字体）。",
                    "保持中文字体一致。");
            if (!hasChinese)
                return Check(rule, "fail",
                    "中文模式未使用宋体/黑体等中文字体：" + string.Join("、", fonts) + "。",
                    "中文正文推荐 SimSun（宋体），标题可用 SimHei（黑体）。");
            return Check(rule, "fail",
                "中文模式存在无法识别的字体：" + string.Join("、", unknownFonts) + "。",
                "使用 SimSun/SimHei 与 Times New Roman 的组合。");
        }

        private static JsonObject Qa04(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            var rule = QaRules[3];
            var prof = profile != null && profile.Count > 0 ? profile : null;
            var expectedCandidate = prof != null ? Get(prof, "figure_title") : null;
            var expected = PyTruthy(expectedCandidate) ? expectedCandidate : Get(spec, "expected_figure_title");
            var actualCandidate = Get(spec, "figure_title");
            var actual = PyTruthy(actualCandidate) ? actualCandidate : Get(layout, "figure_title");
            if (expected == null)
            {
                if (actual == null)
                    return Check(rule, "unknown", "未提供图题位置要求，无法核对图题位置。",
                        "传入 profile（含 figure_title）或 expected_figure_title。");
                expected = actual;
            }
            if (actual == null)
                return Check(rule, "unknown", "未报告当前图题位置（figure_title）。",
                    "传入 figure_title=caption_below 或 in_layout。");
            if (PyStr(expected).ToLowerInvariant() != PyStr(actual).ToLowerInvariant())
                return Check(rule, "fail",
                    "图题位置为 " + PyStr(actual) + "，与要求的 " + PyStr(expected) + " 不一致。",
                    "按目标刊稿约把图题放在图注（caption_below）或图内（in_layout）。");
            if (PyStr(actual).ToLowerInvariant() == "in_layout")
            {
                var title = MainTitle(spec);
                if (!NonEmptyText(title))
                    return Check(rule, "fail", "图内模式缺少图题文本。", "补充标题，或改为图注模式。");
                var titleStr = AsString(title)!;
                int length = titleStr.Trim().Length;
                if (length > 120)
                    return Check(rule, "fail",
                        "图题长度 " + length.ToString(CultureInfo.InvariantCulture) + " 字符，存在溢出风险。",
                        "压缩到 120 字符以内，或拆成主副标题。");
                if (length > 80)
                    return Check(rule, "warn",
                        "图题长度 " + length.ToString(CultureInfo.InvariantCulture) + " 字符，建议检查版面宽度。",
                        "确认图题未溢出。");
            }
            return Check(rule, "pass", "图题位置 " + PyStr(actual) + " 与要求一致。", "保持图题位置一致。");
        }

        private static JsonObject Qa05(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            var rule = QaRules[4];
            var items = Get(layout, "overflow_texts");
            if (items == null)
            {
                var flagged = ElementDicts(layout)
                    .Where(item => OverflowKeys.Any(key => PyTruthy(Get(item, key))))
                    .ToList();
                if (flagged.Count > 0)
                {
                    var arr = new JsonArray();
                    foreach (var item in flagged)
                    {
                        var nameNode = Get(item, "name");
                        arr.Add(PyTruthy(nameNode) ? nameNode!.DeepClone() : JsonValue.Create("text"));
                    }
                    items = arr;
                }
            }
            if (items == null)
                return Check(rule, "unknown", "未提供文字溢出信息（布局检视不返回 isOverflowing）。",
                    "在 ArcGIS Pro 中检查文字元素后传入 overflow_texts。");
            if (PyTruthy(items))
                return Check(rule, "fail", "文字溢出：" + JoinIterable(items, "、", 6) + "。",
                    "缩小字号/文本框或改短文本。");
            return Check(rule, "pass", "未发现文字溢出。", "保持。");
        }

        private static JsonObject Qa06(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            var rule = QaRules[5];
            var items = Get(layout, "legend_overflow");
            if (items == null)
            {
                var legends = DeclaredLegends(layout) ?? new List<JsonObject>();
                var flagged = legends
                    .Where(item => OverflowKeys.Any(key => PyTruthy(Get(item, key))))
                    .ToList();
                if (flagged.Count > 0)
                {
                    var arr = new JsonArray();
                    foreach (var item in flagged)
                    {
                        var nameNode = Get(item, "name");
                        arr.Add(PyTruthy(nameNode) ? nameNode!.DeepClone() : JsonValue.Create("legend"));
                    }
                    items = arr;
                }
            }
            if (items == null)
                return Check(rule, "unknown", "未提供图例溢出信息。",
                    "在 ArcGIS Pro 中检查图例后传入 legend_overflow。");
            if (PyTruthy(items))
                return Check(rule, "fail", "图例内容溢出：" + JoinIterable(items, "、", 6) + "。",
                    "缩小图例字号、增加列数或调整图例框。");
            return Check(rule, "pass", "未发现图例溢出。", "保持。");
        }

        private static JsonObject Qa07(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            var rule = QaRules[6];
            var page = Get(layout, "page_mm");
            var rects = ElementRects(layout);
            if (page == null)
            {
                var width = Get(layout, "page_width_mm");
                var height = Get(layout, "page_height_mm");
                if (IsNumber(width) && IsNumber(height))
                    page = new JsonArray(width!.DeepClone(), height!.DeepClone());
            }
            if (page == null || rects == null)
                return Check(rule, "unknown", "未提供 page_mm 或 elements，无法核验元素边界。",
                    "传入页面尺寸与元素框（inspect_layout 可自动提供）。");
            var pageSize = ParsePage(page);
            if (pageSize == null)
                return Check(rule, "fail", "page_mm 格式无效：" + PyRepr(page) + "。",
                    "提供 [width, height]。");
            double pageWidth = pageSize[0], pageHeight = pageSize[1];
            var outside = new List<string>();
            foreach (var name in rects.Keys)
            {
                rects.TryGet(name, out var value);
                var rect = ParseRect(value);
                if (rect == null)
                {
                    outside.Add(name + "(格式无效)");
                    continue;
                }
                double x = rect[0], y = rect[1], width = rect[2], height = rect[3];
                if (x < -Eps || y < -Eps || width < 0 || height < 0
                    || x + width > pageWidth + Eps || y + height > pageHeight + Eps)
                    outside.Add(name + FormatFloatTuple(rect));
            }
            if (outside.Count > 0)
                return Check(rule, "fail",
                    "元素超出画幅：" + string.Join("；", outside.Take(6)) + "。",
                    "把元素移入 0..page_mm 范围。");
            return Check(rule, "pass", "所有元素均在画面边界内。", "保持元素不越界。");
        }

        private static JsonObject Qa08(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            var rule = QaRules[7];
            var broken = Get(layout, "broken_sources");
            if (broken == null) broken = Get(layout, "broken_layers");
            if (broken == null)
                return Check(rule, "unknown", "未提供断链检查结果，无法确认数据源。",
                    "运行 get_broken_layers 或经 academic_preflight 自动检查。");
            if (broken is JsonObject bo)
            {
                if (bo.TryGetPropertyValue("broken_layers", out var bl))
                    broken = IsNullNode(bl) ? null : bl;
                else if (bo.TryGetPropertyValue("items", out var bi))
                    broken = IsNullNode(bi) ? null : bi;
                else
                    broken = new JsonArray();
            }
            if (broken is not JsonArray brokenArr)
                return Check(rule, "fail", "broken_sources 格式无效：" + PyRepr(broken) + "。",
                    "提供数据源名称列表。");
            if (brokenArr.Count > 0)
            {
                var names = new List<string>();
                foreach (var item in brokenArr)
                {
                    if (item is JsonObject io)
                    {
                        var parts = new List<string>();
                        foreach (var k in new[] { "map", "layer" })
                        {
                            var v = Get(io, k);
                            if (PyTruthy(v)) parts.Add(PyStr(v));
                        }
                        names.Add(parts.Count > 0 ? string.Join("/", parts) : PyStr(item));
                    }
                    else
                    {
                        names.Add(PyStr(item));
                    }
                }
                return Check(rule, "fail", "数据源断链：" + string.Join("；", names.Take(6)) + "。",
                    "运行 repair_layer_source 或重新添加数据源。");
            }
            return Check(rule, "pass", "未发现断链数据源。", "保持。");
        }

        private static JsonObject Qa09(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            var rule = QaRules[8];
            var frames = DeclaredFrames(layout);
            if (frames == null)
                return Check(rule, "unknown", "未提供地图框信息，无法核对地图框引用。",
                    "传入 inspect_layout 结果或 frames 列表。");
            if (frames.Count == 0)
                return Check(rule, "fail", "布局中没有地图框。", "添加地图框并绑定地图。");
            var bad = new List<string>();
            foreach (var frame in frames)
            {
                if (!NonEmptyText(Get(frame, "map")))
                {
                    var nameNode = Get(frame, "name");
                    var mapNode = Get(frame, "map");
                    bad.Add(PyTruthy(nameNode) ? PyStr(nameNode)
                        : (PyTruthy(mapNode) ? PyStr(mapNode) : "map_frame"));
                }
            }
            if (bad.Count > 0)
                return Check(rule, "fail", "地图框未绑定地图：" + string.Join("、", bad.Take(6)) + "。",
                    "为每个地图框指定地图。");
            var maps = frames.Select(frame => PyStr(Get(frame, "name")) + "→" + PyStr(Get(frame, "map"))).ToList();
            return Check(rule, "pass", "地图框引用正常：" + string.Join("、", maps.Take(4)) + "。",
                "保持地图框绑定。");
        }

        private static JsonObject Qa10(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            var rule = QaRules[9];
            var breaksNode = Get(spec, "breaks");
            if (breaksNode == null)
                return Check(rule, "not_applicable", "未提供分级断点，本规则不适用。", "无需处理。");
            if (breaksNode is not JsonArray breaks || breaks.Count < 2)
                return Check(rule, "fail", "breaks 必须为至少包含 2 个数值的序列。",
                    "提供递增的 breaks，例如 [0, 10, 100, 1000]。");
            if (!breaks.All(IsNumber))
                return Check(rule, "fail", "breaks 中存在非数值或非有限值。", "断点必须全部为有限数值。");
            var nums = new List<double>();
            foreach (var b in breaks)
            {
                TryNumber(b, out var d);
                nums.Add(d);
            }
            for (int i = 0; i < nums.Count - 1; i++)
            {
                if (nums[i + 1] <= nums[i])
                    return Check(rule, "fail", "breaks 不是严格递增序列：" + PyRepr(breaks) + "。",
                        "修正重复或逆序断点，确保严格递增。");
            }
            int expected = breaks.Count - 1;
            var labels = Get(spec, "class_labels");
            if (labels != null && (labels is not JsonArray la || la.Count != expected))
                return Check(rule, "fail",
                    "class_labels 数量与分级数不一致（应为 " + expected.ToString(CultureInfo.InvariantCulture) + "）。",
                    "为每个区间提供一个标签。");
            var colors = Get(spec, "colors");
            if (colors != null && (colors is not JsonArray ca || ca.Count != expected))
                return Check(rule, "fail",
                    "colors 数量与分级数不一致（应为 " + expected.ToString(CultureInfo.InvariantCulture) + "）。",
                    "为每个区间提供一个 RGB 颜色。");
            if (nums[0] < 0 && 0 < nums[nums.Count - 1] && !nums.Any(v => Math.Abs(v) <= 1e-12))
                return Check(rule, "fail", "断点跨零但缺少 0：" + PyRepr(breaks) + "。",
                    "把 0 显式加入 breaks，保证正负值分属不同色级。");
            return Check(rule, "pass", "breaks 严格递增、分级数量匹配，跨零时包含 0。",
                "保持断点与标签、颜色数量一致。");
        }

        private static JsonObject Qa11(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            var rule = QaRules[10];
            var expectedCandidate = Get(spec, "symbol_labels");
            var expectedNode = PyTruthy(expectedCandidate) ? expectedCandidate : Get(layout, "symbol_labels");
            List<JsonNode?>? expectedItems = null;
            if (expectedNode != null)
            {
                expectedItems = EnumerateIterable(expectedNode).ToList();
            }
            else
            {
                var uv = Get(spec, "unique_values");
                if (uv is JsonArray uvArr)
                {
                    expectedItems = new List<JsonNode?>();
                    foreach (var item in uvArr)
                    {
                        if (item is JsonArray ia)
                        {
                            if (ia.Count >= 2 && NonEmptyText(ia[1]))
                                expectedItems.Add(ia[1]);
                        }
                        else if (item is JsonObject io)
                        {
                            if (NonEmptyText(Get(io, "label")))
                                expectedItems.Add(Get(io, "label"));
                        }
                    }
                }
                else
                {
                    var cl = Get(spec, "class_labels");
                    if (cl is JsonArray clArr)
                        expectedItems = clArr.ToList();
                }
            }
            var actualNode = Get(layout, "legend_items");
            List<JsonNode?>? actualItems = null;
            if (actualNode != null)
            {
                actualItems = EnumerateIterable(actualNode).ToList();
            }
            else
            {
                var legends = DeclaredLegends(layout);
                if (legends != null && legends.Count > 0)
                {
                    var items = new List<JsonNode?>();
                    foreach (var legend in legends)
                    {
                        var li = Get(legend, "items");
                        if (PyTruthy(li))
                            items.AddRange(EnumerateIterable(li));
                    }
                    if (items.Count > 0)
                        actualItems = items;
                }
            }
            if (expectedItems == null || actualItems == null)
                return Check(rule, "unknown", "缺少图例条目或实际符号标签，无法核对二者是否对应。",
                    "传入 legend_items 与 symbol_labels/unique_values。");
            var exp = new HashSet<string>(StringComparer.Ordinal);
            foreach (var x in expectedItems)
            {
                var s = PyStr(x);
                if (NonEmptyTextString(s))
                    exp.Add(s.Trim().ToLowerInvariant());
            }
            var got = new HashSet<string>(StringComparer.Ordinal);
            foreach (var x in actualItems)
            {
                var s = PyStr(x);
                if (NonEmptyTextString(s))
                    got.Add(s.Trim().ToLowerInvariant());
            }
            var extra = got.Except(exp).OrderBy(s => s, StringComparer.Ordinal).ToList();
            var miss = exp.Except(got).OrderBy(s => s, StringComparer.Ordinal).ToList();
            if (extra.Count > 0 || miss.Count > 0)
            {
                var parts = new List<string>();
                if (miss.Count > 0)
                    parts.Add("图例缺少：" + string.Join("、", miss.Take(6)));
                if (extra.Count > 0)
                    parts.Add("图例多出：" + string.Join("、", extra.Take(6)));
                return Check(rule, "fail", "图例与符号不一致（" + string.Join("；", parts) + "）。",
                    "让图例条目与实际图层/分类一一对应。");
            }
            return Check(rule, "pass", "图例条目与实际符号一致。", "保持。");
        }

        private sealed class ActualColorValue
        {
            public bool IsTuple;
            public List<JsonNode?> Elements = new List<JsonNode?>();
            public JsonNode? Original;
        }

        private static string FormatRgbTuple(int[] rgb)
        {
            return "(" + string.Join(", ", rgb.Select(c => c.ToString(CultureInfo.InvariantCulture))) + ")";
        }

        private static bool TupleEqualsRgb(ActualColorValue entry, int[] rgb)
        {
            if (!entry.IsTuple) return false;
            if (entry.Elements.Count != rgb.Length) return false;
            for (int i = 0; i < rgb.Length; i++)
            {
                if (!TryNumber(entry.Elements[i], out var d) || d != rgb[i]) return false;
            }
            return true;
        }

        private static string FormatActualGot(ActualColorValue? entry)
        {
            if (entry == null) return "None";
            if (entry.IsTuple)
                return "(" + string.Join(", ", entry.Elements.Select(PyRepr)) + ")";
            if (IsNullNode(entry.Original)) return "None";
            return PyStr(entry.Original);
        }

        private static JsonObject Qa12(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            var rule = QaRules[11];
            var problems = new List<string>();
            var expectedMap = new OrderedMap<int[]>();

            var colorsNode = Get(spec, "colors");
            if (colorsNode != null)
            {
                if (colorsNode is not JsonArray colorsArr)
                    problems.Add("colors 不是列表");
                else
                {
                    for (int index = 0; index < colorsArr.Count; index++)
                    {
                        if (ValidRgb(colorsArr[index]) == null)
                            problems.Add("colors[" + index.ToString(CultureInfo.InvariantCulture) + "]="
                                + PyRepr(colorsArr[index]));
                    }
                }
            }
            var uniqueValuesNode = Get(spec, "unique_values");
            if (uniqueValuesNode != null)
            {
                if (uniqueValuesNode is not JsonArray uvArr)
                    problems.Add("unique_values 不是列表");
                else
                {
                    for (int index = 0; index < uvArr.Count; index++)
                    {
                        var item = uvArr[index];
                        JsonNode? label;
                        JsonNode? rgb;
                        if (item is JsonArray ia && ia.Count >= 3)
                        {
                            label = ia[1];
                            rgb = ia[2];
                        }
                        else if (item is JsonObject io)
                        {
                            label = Get(io, "label");
                            rgb = Get(io, "rgb");
                        }
                        else
                        {
                            problems.Add("unique_values[" + index.ToString(CultureInfo.InvariantCulture)
                                + "] 结构无效");
                            continue;
                        }
                        var rgbVal = ValidRgb(rgb);
                        if (rgbVal == null)
                            problems.Add("unique_values[" + index.ToString(CultureInfo.InvariantCulture)
                                + "] RGB=" + PyRepr(rgb));
                        else
                        {
                            var ls = PyStr(label);
                            if (NonEmptyTextString(ls))
                                expectedMap.Set(ls.Trim().ToLowerInvariant(), rgbVal);
                        }
                    }
                }
            }
            var classLabelsNode = Get(spec, "class_labels");
            if (colorsNode != null && classLabelsNode is JsonArray clArr
                && colorsNode is JsonArray colorsArr2 && clArr.Count == colorsArr2.Count)
            {
                for (int i = 0; i < clArr.Count; i++)
                {
                    var rgbVal = ValidRgb(colorsArr2[i]);
                    var ls = PyStr(clArr[i]);
                    if (rgbVal != null && NonEmptyTextString(ls))
                        expectedMap.Set(ls.Trim().ToLowerInvariant(), rgbVal);
                }
            }
            if (problems.Count > 0)
                return Check(rule, "fail",
                    "非法 RGB：" + string.Join("；", problems.Take(6)) + "。",
                    "每个颜色必须为 3 个 0..255 的整数通道。");

            var actualNode = Get(layout, "class_colors");
            var actualMap = new OrderedMap<ActualColorValue>();
            bool actualTruthy = false;
            if (actualNode is JsonObject actualObj && actualObj.Count > 0)
            {
                actualTruthy = true;
                foreach (var kv in actualObj)
                {
                    var key = kv.Key.Trim().ToLowerInvariant();
                    var entry = new ActualColorValue();
                    if (kv.Value is JsonArray va)
                    {
                        entry.IsTuple = true;
                        foreach (var el in va)
                            entry.Elements.Add(el);
                    }
                    else
                    {
                        entry.IsTuple = false;
                        entry.Original = IsNullNode(kv.Value) ? null : kv.Value;
                    }
                    actualMap.Set(key, entry);
                }
            }
            if (expectedMap.Count > 0 && actualTruthy)
            {
                var mismatched = new List<string>();
                foreach (var label in expectedMap.Keys)
                {
                    expectedMap.TryGet(label, out var rgb);
                    string gotDisplay;
                    bool matches = false;
                    if (!actualMap.TryGet(label, out var got))
                    {
                        gotDisplay = "None";
                    }
                    else
                    {
                        gotDisplay = FormatActualGot(got);
                        matches = TupleEqualsRgb(got, rgb);
                    }
                    if (!matches)
                        mismatched.Add(label + " 期望" + FormatRgbTuple(rgb) + " 实际" + gotDisplay);
                }
                var extra = actualMap.Keys.Where(k => !expectedMap.TryGet(k, out _))
                    .OrderBy(s => s, StringComparer.Ordinal).ToList();
                if (mismatched.Count > 0 || extra.Count > 0)
                {
                    var parts = mismatched.Take(4).ToList();
                    if (extra.Count > 0)
                        parts.Add("多出类别：" + string.Join("、", extra.Take(4)));
                    return Check(rule, "fail",
                        "分类颜色与类别不一致：" + string.Join("；", parts) + "。",
                        "让每个类别的颜色与分类字典一致。");
                }
                return Check(rule, "pass", "分类颜色与类别一一对应。", "保持分类字典一致。");
            }
            if (expectedMap.Count == 0 && !actualTruthy)
                return Check(rule, "unknown", "未提供分类颜色信息，无法核对分类颜色。",
                    "传入 colors/unique_values 或布局分类颜色映射。");
            if (expectedMap.Count > 0 && !actualTruthy)
                return Check(rule, "unknown", "RGB 合法，但未提供布局中的分类颜色映射（class_colors）。",
                    "传入 class_colors（label→RGB）或检查布局符号。");
            return Check(rule, "unknown", "未提供期望的分类颜色映射，无法逐类核对。",
                "传入 colors/unique_values/class_labels。");
        }

        private static readonly Regex UnitParensRegex =
            new Regex(@"[（(][^）)]+[）)]", RegexOptions.Compiled);

        private static readonly Regex DecimalLabelRegex =
            new Regex(@"^\s*-?\d+(?:\.(\d+))?", RegexOptions.Compiled);

        private static JsonObject Qa13(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            var rule = QaRules[12];
            var unitCandidate = Get(spec, "unit");
            var unit = PyTruthy(unitCandidate) ? unitCandidate : Get(layout, "unit");
            var titleCandidate = Get(spec, "legend_title");
            var title = PyTruthy(titleCandidate) ? titleCandidate : Get(layout, "legend_title");
            var dtCandidate = Get(spec, "data_type");
            string dataType = (PyTruthy(dtCandidate) ? PyStr(dtCandidate) : "").ToLowerInvariant();
            if (dataType == "categorical" || dataType == "classes" || dataType == "landcover")
                return Check(rule, "not_applicable", "分类数据不需要量纲单位。", "无需处理。");
            string? titleStr = NonEmptyText(title) ? AsString(title) : null;
            bool generic = titleStr != null && (titleStr.Trim() == "值"
                || titleStr.Trim() == "Value" || titleStr.Trim() == "value");
            if (generic)
                return Check(rule, "fail", "图例标题只写「" + titleStr + "」，没有说明指标或单位。",
                    "改为有含义的标题并带单位，如“高程 (m)”“水深 (m)”。");
            if (unit == null)
            {
                if (titleStr != null && (UnitParensRegex.IsMatch(titleStr) || titleStr.Contains('/')))
                    return Check(rule, "pass", "图例标题含单位形态：" + titleStr + "。",
                        "确认单位与数值精度一致。");
                if (PyTruthy(Get(spec, "quantitative")))
                    return Check(rule, "unknown", "定量数据未提供单位，无法核对图例标题单位。",
                        "传入 unit 并在 legend_title 中写明单位。");
                return Check(rule, "unknown", "未提供单位信息，无法判断是否需要单位。",
                    "传入 unit 或 data_type。");
            }
            if (titleStr == null)
                return Check(rule, "unknown", "提供了单位但缺少图例标题，无法核对单位写法。",
                    "补充 legend_title。");
            var unitStr = PyStr(unit);
            if (!titleStr.ToLowerInvariant().Contains(unitStr.ToLowerInvariant()))
                return Check(rule, "fail",
                    "图例标题「" + titleStr + "」未包含单位「" + unitStr + "」。",
                    "图例标题写成“指标 (单位)”或“指标/单位”。");
            string? warnMsg = null;
            var labels = Get(spec, "class_labels");
            if (labels is JsonArray labelsArr && labelsArr.Count >= 2)
            {
                var decimals = new HashSet<int>();
                bool numeric = true;
                foreach (var label in labelsArr)
                {
                    var match = DecimalLabelRegex.Match(PyStr(label));
                    if (!match.Success)
                    {
                        numeric = false;
                        break;
                    }
                    var g = match.Groups[1];
                    decimals.Add(g.Success ? g.Value.Length : 0);
                }
                if (numeric && decimals.Count > 1)
                    warnMsg = "分级标签小数位不一致："
                        + string.Join("、", labelsArr.Take(4).Select(PyStr)) + "。";
            }
            if (warnMsg != null)
                return Check(rule, "warn", "单位「" + unitStr + "」正确；" + warnMsg,
                    "统一同一组数值的小数位数。");
            return Check(rule, "pass", "图例标题含单位「" + unitStr + "」。", "保持单位与数值精度一致。");
        }

        private static JsonObject Qa14(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            var rule = QaRules[13];
            var scalebars = DeclaredScalebars(layout);
            var frames = DeclaredFrames(layout);
            if (scalebars == null || frames == null)
                return Check(rule, "unknown", "缺少比例尺或地图框信息，无法核对比例尺引用。",
                    "传入 inspect_layout 结果或 scalebars/frames。");
            if (scalebars.Count == 0)
                return Check(rule, "fail", "布局中没有比例尺。", "添加线段比例尺并绑定地图框。");
            var frameNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var frame in frames)
            {
                var nameNode = Get(frame, "name");
                if (PyTruthy(nameNode)) frameNames.Add(PyStr(nameNode));
            }
            var bad = new List<string>();
            foreach (var bar in scalebars)
            {
                var reference = Get(bar, "map_frame");
                if (!NonEmptyText(reference)
                    || (frameNames.Count > 0 && !frameNames.Contains(PyStr(reference))))
                {
                    var nameNode = Get(bar, "name");
                    bad.Add(PyTruthy(nameNode) ? PyStr(nameNode) : "scalebar");
                }
            }
            if (bad.Count > 0)
                return Check(rule, "fail", "比例尺未绑定到有效地图框：" + string.Join("、", bad.Take(6)) + "。",
                    "让比例尺的 map_frame 指向现有地图框。");
            return Check(rule, "pass", "比例尺与地图框对应正常。", "保持比例尺绑定。");
        }

        private static JsonObject Qa15(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            var rule = QaRules[14];
            if (IsFalseNode(Get(spec, "journal")))
                return Check(rule, "not_applicable", "非期刊模式，本规则不适用。", "无需处理。");
            var source = First(spec, "source_note", "data_source", "source");
            if (!PyTruthy(source)) source = Get(layout, "source_note");
            var crs = First(spec, "crs_note", "crs");
            if (!PyTruthy(crs)) crs = Get(layout, "crs_note");
            var missing = new List<string>();
            if (!NonEmptyText(source)) missing.Add("数据来源");
            if (!NonEmptyText(crs)) missing.Add("坐标系/投影注记");
            if (missing.Count > 0)
                return Check(rule, "fail", "缺少" + string.Join("、", missing) + "。",
                    "补充 source_note 与 crs_note（如 WKID 102012）。");
            return Check(rule, "pass", "已包含数据来源与坐标系注记。", "保持注记完整。");
        }

        private static JsonObject Qa16(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            var rule = QaRules[15];
            var titlesCandidate = Get(spec, "titles");
            var titles = PyTruthy(titlesCandidate) ? titlesCandidate : Get(layout, "panel_headings");
            var frames = DeclaredFrames(layout);
            if (titles == null)
            {
                if (frames != null && frames.Count >= 2)
                    return Check(rule, "fail", "多面板布局缺少面板编号/标题。",
                        "为每个面板加 (a)(b)(c) 标题。");
                return Check(rule, "unknown", "未提供面板标题，无法核对多面板编号。",
                    "传入 titles 或 inspect_layout 的文本元素。");
            }
            if (titles is not JsonArray titlesArr || titlesArr.Count < 2)
                return Check(rule, "not_applicable", "单面板，无需多面板编号。", "无需处理。");
            const string expected = "abcdefghijklmnopqrstuvwxyz";
            var problems = new List<string>();
            for (int index = 0; index < titlesArr.Count; index++)
            {
                string title = PyStr(titlesArr[index]);
                var match = PanelPrefixRegex.Match(title);
                char expChar = index < expected.Length ? expected[index] : '?';
                bool ok = match.Success && index < expected.Length
                    && match.Groups[1].Value.ToLowerInvariant()[0] == expChar;
                if (!ok)
                    problems.Add("第 " + (index + 1).ToString(CultureInfo.InvariantCulture)
                        + " 个面板「" + title + "」缺少 (" + expChar + ") 编号");
            }
            if (problems.Count > 0)
                return Check(rule, "fail", string.Join("；", problems.Take(6)) + "。",
                    "按顺序给面板加 (a)(b)(c) 编号。");
            return Check(rule, "pass", "面板编号 (a)(b)(c) 完整且顺序正确。", "保持。");
        }

        private static JsonObject SeriesRule(JsonObject spec, RuleDef rule, string[] fields,
            string missingMessage, string failMessage, string passMessage)
        {
            var seriesNode = Get(spec, "series");
            if (!PyTruthy(seriesNode) || seriesNode is not JsonArray series || series.Count < 2)
                return Check(rule, "not_applicable", "不是系列图，本规则不适用。", "无需处理。");
            var result = ComputeSeriesConsistency(series, fields);
            var missingFields = (JsonArray)result["missing_fields"]!;
            if (missingFields.Count > 0)
            {
                var names = missingFields.Select(item =>
                    item is JsonObject o ? PyStr(Get(o, "field")) : PyStr(item));
                return Check(rule, "unknown",
                    missingMessage + "（缺：" + string.Join("、", names) + "）",
                    "为每幅系列图提供完整的比较字段。");
            }
            var differences = (JsonArray)result["differences"]!;
            if (differences.Count > 0)
            {
                var first = differences[0] as JsonObject;
                string field = PyStr(Get(first, "field"));
                string figure = PyStr(Get(first, "figure"));
                string baseline = PyStr(Get(first, "baseline_figure"));
                return Check(rule, "fail",
                    failMessage + "（" + field + "：" + figure + " 与 " + baseline + " 不一致）",
                    "同组系列图锁定范围、断点、颜色与页面尺寸。");
            }
            return Check(rule, "pass", passMessage, "保持系列图一致。");
        }

        private static JsonObject Qa17(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            return SeriesRule(spec, QaRules[16], new[] { "extent" },
                "系列图范围信息不完整，无法比较",
                "系列图范围不一致", "系列图范围一致。");
        }

        private static JsonObject Qa18(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            return SeriesRule(spec, QaRules[17], new[] { "breaks", "colors" },
                "系列图断点/颜色信息不完整，无法比较",
                "系列图断点或颜色不一致", "系列图断点与颜色一致。");
        }

        private static JsonObject Qa19(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            var rule = QaRules[18];
            var infoCandidate = Get(spec, "compliance");
            var info = PyTruthy(infoCandidate) ? infoCandidate : Get(layout, "compliance");
            if (info is not JsonObject infoObj || !PyTruthy(Get(infoObj, "reviewed")))
                return Check(rule, "manual",
                    "数据来源与地图公开合规需人工复核（标准地图、南海诸岛/台湾岛、审图号）。",
                    "核对后传入 compliance={reviewed:true, ...}。");
            var bad = new List<string>();
            foreach (var key in new[] { "standard_map", "south_china_sea", "boundary_ok" })
            {
                if (IsFalseNode(Get(infoObj, key)))
                    bad.Add(key);
            }
            if (bad.Count > 0)
                return Check(rule, "fail", "合规检查未通过：" + string.Join("、", bad) + "。",
                    "换用标准地图底图并完整表示南海诸岛、台湾岛等。");
            return Check(rule, "pass", "已人工复核地图公开合规。", "保留核对记录。");
        }

        private static JsonObject Qa20(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            var rule = QaRules[19];
            var ratio = Get(layout, "fill_ratio");
            if (ratio == null)
                return Check(rule, "unknown", "未提供 fill_ratio，无法核验研究区填充率。",
                    "传入 layout_meta.fill_ratio 后重试。");
            if (!TryNumber(ratio, out var rv) || rv < 0 || rv > 1)
                return Check(rule, "fail", "fill_ratio 无效：" + PyRepr(ratio) + "。",
                    "提供 0~1 之间的研究区填充率。");
            if (rv >= 0.75)
                return Check(rule, "pass",
                    "研究区填充率为 " + FormatFixed(rv, 3) + "，满足 >= 0.75 规范。",
                    "保持研究区充满图框。");
            return Check(rule, "fail",
                "研究区填充率为 " + FormatFixed(rv, 3) + "，低于 0.75。",
                "放大主图或裁剪外围空白，使填充率 >= 0.75。");
        }

        private static JsonObject Qa21(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            var rule = QaRules[20];
            var rects = ElementRects(layout);
            var ratio = Get(layout, "overlap_ratio");
            if (rects == null && ratio == null)
                return Check(rule, "unknown", "未提供元素框或遮挡率，无法核验辅助元素遮挡。",
                    "传入 inspect_layout 结果或 overlap_ratio。");
            var detail = new List<string>();
            bool failed = false;
            bool warned = false;
            if (rects != null)
            {
                var names = new List<string>();
                foreach (var name in rects.Keys)
                    if (IsAuxiliary(name)) names.Add(name);
                if (names.Count == 0)
                    names.AddRange(rects.Keys);
                var collisions = new List<string>();
                double total = 0.0;
                for (int index = 0; index < names.Count; index++)
                {
                    for (int j = index + 1; j < names.Count; j++)
                    {
                        rects.TryGet(names[index], out var leftNode);
                        rects.TryGet(names[j], out var rightNode);
                        var left = ParseRect(leftNode);
                        var right = ParseRect(rightNode);
                        if (left == null || right == null) continue;
                        double area = OverlapArea(left, right);
                        if (area > Eps)
                        {
                            collisions.Add(names[index] + "/" + names[j] + "="
                                + FormatFixed(area, 2) + "mm²");
                            total += area;
                        }
                    }
                }
                if (collisions.Count > 0)
                {
                    failed = true;
                    detail.Add("辅助元素重叠：" + string.Join("；", collisions.Take(5))
                        + "；合计 " + FormatFixed(total, 2) + "mm²");
                }
                else
                {
                    detail.Add("辅助元素两两不重叠");
                }
            }
            if (ratio != null)
            {
                if (!TryNumber(ratio, out var rv) || rv < 0 || rv > 1)
                    return Check(rule, "fail", "overlap_ratio 无效：" + PyRepr(ratio) + "。",
                        "提供 0~1 之间的遮挡率。");
                if (rv >= 0.15)
                {
                    failed = true;
                    detail.Add("遮挡率 " + FormatFixed(rv, 3) + " 达到 15%");
                }
                else if (rv >= 0.05)
                {
                    warned = true;
                    detail.Add("遮挡率 " + FormatFixed(rv, 3) + " 处于 5%~15% 警告区间");
                }
                else
                {
                    detail.Add("遮挡率 " + FormatFixed(rv, 3) + " 低于 5%");
                }
            }
            string text = string.Join("；", detail) + "。";
            if (failed)
                return Check(rule, "fail", text, "移动图例、区位图、比例尺、指北针或标题，避开主体。");
            if (warned)
                return Check(rule, "warn", text, "尽量把辅助元素移到主体研究区之外。");
            return Check(rule, "pass", text, "保持辅助元素不压主体。");
        }

        private static JsonObject Qa22(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            var rule = QaRules[21];
            var colorsNode = Get(spec, "colors");
            List<JsonNode?>? colorsList = null;
            if (colorsNode != null)
            {
                if (colorsNode is JsonArray colorsArr)
                    colorsList = colorsArr.ToList();
            }
            else
            {
                var uv = Get(spec, "unique_values");
                if (uv is JsonArray uvArr)
                {
                    colorsList = new List<JsonNode?>();
                    foreach (var item in uvArr)
                    {
                        if (item is JsonArray ia && ia.Count >= 3) colorsList.Add(ia[2]);
                        else if (item is JsonObject io) colorsList.Add(Get(io, "rgb"));
                        else colorsList.Add(null);
                    }
                }
            }
            if (colorsList == null || colorsList.Count == 0)
                return Check(rule, "unknown", "未提供颜色列表，无法计算灰度可辨性。",
                    "传入 colors 或 unique_values。");
            var valid = new List<int[]>();
            foreach (var c in colorsList)
            {
                var rgb = ValidRgb(c);
                if (rgb != null) valid.Add(rgb);
            }
            if (valid.Count < 2)
            {
                if (valid.Count == 0)
                    return Check(rule, "fail", "颜色列表中没有合法 RGB。", "提供 0..255 的 RGB。");
                return Check(rule, "not_applicable", "只有一个颜色，无需比较。", "无需处理。");
            }
            var lum = valid.Select(rgb => (0.2126 * rgb[0] + 0.7152 * rgb[1] + 0.0722 * rgb[2]) / 255.0).ToList();
            var weak = new List<string>();
            for (int index = 0; index < lum.Count - 1; index++)
            {
                double gap = Math.Abs(lum[index + 1] - lum[index]);
                if (gap < 0.10)
                    weak.Add("第 " + (index + 1).ToString(CultureInfo.InvariantCulture) + "/"
                        + (index + 2).ToString(CultureInfo.InvariantCulture) + " 级灰度差 "
                        + FormatFixed(gap, 2));
            }
            if (weak.Count > 0)
                return Check(rule, "fail",
                    "相邻色阶灰度差不足 10%：" + string.Join("；", weak.Take(5)) + "。",
                    "拉开相邻等级明度差，或增加线型/点纹编码。");
            return Check(rule, "pass", "相邻色阶灰度差均 ≥ 10%；色觉可辨性仍需看图确认。",
                "用灰度预览和色盲检查复核。");
        }

        private static JsonObject Qa23(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            var rule = QaRules[22];
            var export = Get(spec, "export") as JsonObject ?? new JsonObject();
            var fmt = GetWithDefault(export, "format", Get(spec, "export_format"));
            var dpiNode = GetWithDefault(export, "dpi", Get(spec, "export_dpi"));
            var effectiveNode = GetWithDefault(export, "effective_dpi", Get(spec, "effective_dpi"));
            var prof = profile != null && profile.Count > 0 ? profile : null;
            var pExport = prof != null ? Get(prof, "export") : null;
            var pFormats = pExport is JsonObject peo ? Get(peo, "formats") : null;
            var allowed = PyTruthy(pFormats) ? pFormats : Get(spec, "allowed_formats");
            if (!NonEmptyText(fmt))
                return Check(rule, "unknown", "缺少导出格式（export.format）。",
                    "传入 export={format:\"pdf\", dpi:600} 等。");
            var fmtStr = AsString(fmt)!;
            var fmtLower = fmtStr.ToLowerInvariant();
            if (PyTruthy(allowed))
            {
                var allowedLower = EnumerateIterable(allowed).Select(x => PyStr(x).ToLowerInvariant()).ToList();
                if (!allowedLower.Contains(fmtLower))
                    return Check(rule, "fail",
                        "导出格式 " + fmtStr + " 不在允许列表 " + PyStr(allowed) + " 中。",
                        "改用目标刊允许的格式。");
            }
            if (fmtLower == "pdf" || fmtLower == "svg" || fmtLower == "eps")
                return Check(rule, "pass", "矢量格式 " + fmtStr + "，不受导出 dpi 限制。",
                    "确认 PDF 字体嵌入（QA24）。");
            if (!TryNumber(dpiNode, out var dpi))
                return Check(rule, "unknown", "缺少导出分辨率（export_dpi/export.dpi），无法核对。",
                    "传入 export={format:\"png\", dpi:600} 等。");
            var problems = new List<string>();
            var warns = new List<string>();
            if (dpi < 150)
                problems.Add("导出分辨率 " + FormatG(dpi) + " dpi 低于 150");
            else if (dpi < 300)
                warns.Add("导出分辨率 " + FormatG(dpi) + " dpi 低于 300");
            bool hasEffective = TryNumber(effectiveNode, out var effective);
            if (hasEffective)
            {
                if (effective < 150)
                    problems.Add("有效分辨率 " + FormatG(effective) + " dpi 低于 150（按最终放置尺寸）");
                else if (effective < 300)
                    warns.Add("有效分辨率 " + FormatG(effective) + " dpi 低于 300（按最终放置尺寸）");
            }
            string text = "格式 " + fmtStr + "，导出 " + FormatG(dpi) + " dpi";
            if (hasEffective)
                text += "，有效 " + FormatG(effective) + " dpi";
            if (problems.Count > 0)
                return Check(rule, "fail", text + "；" + string.Join("；", problems) + "。",
                    "提高导出/放置分辨率或改用矢量 PDF。");
            if (warns.Count > 0)
                return Check(rule, "warn", text + "；" + string.Join("；", warns) + "。",
                    "正式出版建议 ≥ 300 dpi。");
            return Check(rule, "pass", text + "。", "保持导出质量。");
        }

        private static JsonObject Qa24(JsonObject spec, JsonObject layout, JsonObject? profile)
        {
            var rule = QaRules[23];
            var export = Get(spec, "export") as JsonObject ?? new JsonObject();
            var fmt = GetWithDefault(export, "format", Get(spec, "export_format"));
            if (!NonEmptyText(fmt))
                return Check(rule, "unknown", "未提供导出格式，无法核对 PDF 字体。",
                    "传入 export.format。");
            if (PyStr(fmt).ToLowerInvariant() != "pdf")
                return Check(rule, "not_applicable", "非 PDF 导出，本规则不适用。", "无需处理。");
            var pdf = Get(export, "pdf") as JsonObject ?? new JsonObject();
            var embedded = GetWithDefault(pdf, "fonts_embedded", Get(export, "pdf_fonts_embedded"));
            var type3 = GetWithDefault(pdf, "has_type3", Get(export, "pdf_has_type3"));
            if (embedded == null && type3 == null)
                return Check(rule, "unknown", "未提供 PDF 字体检查结果。",
                    "导出后检查 PDF 字体嵌入与 Type3。");
            if (PyTruthy(type3))
                return Check(rule, "fail", "PDF 含 Type3 字体（文字被位图化）。",
                    "导出时嵌入 TrueType 字体，避免 Type3。");
            if (IsFalseNode(embedded))
                return Check(rule, "fail", "PDF 未嵌入字体。", "导出勾选嵌入字体或改用 TrueType 字体。");
            return Check(rule, "pass", "PDF 已嵌入字体且无 Type3。", "保持。");
        }

        // -----------------------------------------------------------------
        // series consistency
        // -----------------------------------------------------------------

        private sealed class SeriesValue
        {
            public string Kind = "";
            public double[]? Numbers;
            public int[][]? ColorRows;

            public JsonArray ToJsonArray()
            {
                var arr = new JsonArray();
                if (ColorRows != null)
                {
                    foreach (var row in ColorRows)
                    {
                        var inner = new JsonArray();
                        foreach (var c in row) inner.Add(c);
                        arr.Add(inner);
                    }
                }
                else if (Numbers != null)
                {
                    foreach (var n in Numbers) arr.Add(n);
                }
                return arr;
            }
        }

        private static double[]? ExtractExtent(JsonNode? value)
        {
            if (value is JsonArray arr && arr.Count == 4 && arr.All(IsNumber))
            {
                var result = new double[4];
                for (int i = 0; i < 4; i++)
                {
                    TryNumber(arr[i], out var d);
                    result[i] = d;
                }
                return result;
            }
            if (value is JsonObject obj)
            {
                var keySets = new[]
                {
                    new[] { "x_min", "y_min", "x_max", "y_max" },
                    new[] { "xmin", "ymin", "xmax", "ymax" },
                    new[] { "minx", "miny", "maxx", "maxy" },
                };
                foreach (var names in keySets)
                {
                    var vals = new JsonNode?[4];
                    bool ok = true;
                    for (int i = 0; i < 4; i++)
                    {
                        vals[i] = Get(obj, names[i]);
                        if (!IsNumber(vals[i])) { ok = false; break; }
                    }
                    if (ok)
                    {
                        var result = new double[4];
                        for (int i = 0; i < 4; i++)
                        {
                            TryNumber(vals[i], out var d);
                            result[i] = d;
                        }
                        return result;
                    }
                }
            }
            return null;
        }

        private static SeriesValue? SeriesFieldValue(JsonObject? item, string field)
        {
            if (item == null) return null;
            if (field == "extent")
            {
                var extentNode = PyTruthy(Get(item, "extent")) ? Get(item, "extent") : Get(item, "extents");
                var extent = ExtractExtent(extentNode);
                return extent == null ? null : new SeriesValue { Kind = "extent", Numbers = extent };
            }
            if (field == "page_mm")
            {
                var pageNode = PyTruthy(Get(item, "page_mm")) ? Get(item, "page_mm") : Get(item, "page");
                if (pageNode == null) return null;
                var page = ParsePage(pageNode);
                return page == null ? null : new SeriesValue { Kind = "page_mm", Numbers = page };
            }
            if (field == "breaks")
            {
                var b = Get(item, "breaks");
                if (b is JsonArray ba && ba.Count > 0 && ba.All(IsNumber))
                {
                    var nums = new double[ba.Count];
                    for (int i = 0; i < ba.Count; i++)
                    {
                        TryNumber(ba[i], out var d);
                        nums[i] = d;
                    }
                    return new SeriesValue { Kind = "breaks", Numbers = nums };
                }
                return null;
            }
            if (field == "colors")
            {
                var c = Get(item, "colors");
                if (c is JsonArray ca && ca.Count > 0)
                {
                    var rows = new List<int[]>();
                    foreach (var element in ca)
                    {
                        var rgb = ValidRgb(element);
                        if (rgb == null) return null;
                        rows.Add(rgb);
                    }
                    return new SeriesValue { Kind = "colors", ColorRows = rows.ToArray() };
                }
                return null;
            }
            return null;
        }

        private static bool SeriesValueEqual(string field, SeriesValue left, SeriesValue right)
        {
            if (field == "colors")
            {
                if (left.ColorRows == null || right.ColorRows == null) return false;
                if (left.ColorRows.Length != right.ColorRows.Length) return false;
                for (int i = 0; i < left.ColorRows.Length; i++)
                {
                    var a = left.ColorRows[i];
                    var b = right.ColorRows[i];
                    if (a.Length != b.Length) return false;
                    for (int j = 0; j < a.Length; j++)
                        if (a[j] != b[j]) return false;
                }
                return true;
            }
            if (field == "page_mm")
            {
                if (left.Numbers == null || right.Numbers == null) return false;
                return left.Numbers.Zip(right.Numbers, (a, b) => Math.Abs(a - b) <= 0.5).All(x => x);
            }
            if (field == "extent")
            {
                if (left.Numbers == null || right.Numbers == null) return false;
                return left.Numbers.Zip(right.Numbers, (a, b) =>
                    Math.Abs(a - b) <= 1e-6 * Math.Max(1.0, Math.Max(Math.Abs(a), Math.Abs(b)))).All(x => x);
            }
            if (field == "breaks")
            {
                if (left.Numbers == null || right.Numbers == null) return false;
                if (left.Numbers.Length != right.Numbers.Length) return false;
                return left.Numbers.Zip(right.Numbers, (a, b) =>
                    Math.Abs(a - b) <= 1e-6 * Math.Max(1.0, Math.Max(Math.Abs(a), Math.Abs(b)))).All(x => x);
            }
            return false;
        }

        private static JsonObject ComputeSeriesConsistency(JsonArray figures, IReadOnlyList<string> selected)
        {
            var differences = new JsonArray();
            var missingFields = new JsonArray();
            var compared = new JsonObject();
            foreach (var field in selected)
            {
                var values = new List<(string Name, SeriesValue Value)>();
                var lacking = new List<string>();
                for (int index = 0; index < figures.Count; index++)
                {
                    var item = figures[index];
                    string name;
                    if (item is JsonObject io)
                    {
                        var nn = Get(io, "name");
                        name = PyTruthy(nn) ? PyStr(nn)
                            : "figure_" + (index + 1).ToString(CultureInfo.InvariantCulture);
                    }
                    else
                    {
                        name = "figure_" + (index + 1).ToString(CultureInfo.InvariantCulture);
                    }
                    var value = SeriesFieldValue(item as JsonObject, field);
                    if (value == null) lacking.Add(name);
                    else values.Add((name, value));
                }
                if (values.Count == 0) continue;
                if (lacking.Count > 0)
                {
                    var lackingArr = new JsonArray();
                    foreach (var l in lacking) lackingArr.Add(l);
                    missingFields.Add(new JsonObject
                    {
                        ["field"] = field,
                        ["figures"] = lackingArr,
                    });
                }
                if (values.Count < 2) continue;
                compared[field] = values.Count;
                var baseName = values[0].Name;
                var baseValue = values[0].Value;
                for (int k = 1; k < values.Count; k++)
                {
                    var name = values[k].Name;
                    var value = values[k].Value;
                    if (!SeriesValueEqual(field, baseValue, value))
                    {
                        differences.Add(new JsonObject
                        {
                            ["field"] = field,
                            ["baseline_figure"] = baseName,
                            ["baseline"] = baseValue.ToJsonArray(),
                            ["figure"] = name,
                            ["value"] = value.ToJsonArray(),
                        });
                    }
                }
            }
            return new JsonObject
            {
                ["ok"] = differences.Count == 0,
                ["complete"] = missingFields.Count == 0,
                ["differences"] = differences,
                ["missing_fields"] = missingFields,
                ["compared"] = compared,
            };
        }

        public static JsonObject CheckSeriesConsistency(JsonArray figures, JsonArray fields)
        {
            if (figures == null || figures.Count < 2)
                throw new ArgumentException("figures must be a list of at least two dicts");
            var selected = new List<string>();
            if (fields != null && fields.Count > 0)
            {
                foreach (var item in fields)
                    selected.Add(AsString(item) ?? PyStr(item));
            }
            else
            {
                selected.Add("page_mm");
                selected.Add("extent");
                selected.Add("breaks");
                selected.Add("colors");
            }
            return ComputeSeriesConsistency(figures, selected);
        }

        // -----------------------------------------------------------------
        // report assembly
        // -----------------------------------------------------------------

        public static JsonObject RunMapQa(JsonNode spec, JsonNode layoutMeta, JsonNode profile)
        {
            if (spec is not JsonObject specObj)
                throw new ArgumentException("spec must be a dict");
            JsonObject layoutObj;
            if (IsNullNode(layoutMeta)) layoutObj = new JsonObject();
            else if (layoutMeta is JsonObject lo) layoutObj = lo;
            else throw new ArgumentException("layout_meta must be a dict or None");
            JsonObject? profileObj = null;
            if (!IsNullNode(profile))
            {
                if (profile is JsonObject po) profileObj = po;
                else throw new ArgumentException("profile must be a dict or None");
            }
            var funcs = new Func<JsonObject, JsonObject, JsonObject?, JsonObject>[]
            {
                Qa01, Qa02, Qa03, Qa04, Qa05, Qa06, Qa07, Qa08, Qa09, Qa10, Qa11, Qa12,
                Qa13, Qa14, Qa15, Qa16, Qa17, Qa18, Qa19, Qa20, Qa21, Qa22, Qa23, Qa24,
            };
            var checks = new JsonArray();
            foreach (var func in funcs)
                checks.Add(func(specObj, layoutObj, profileObj));
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var status in Statuses) counts[status] = 0;
            var failed = new JsonArray();
            var missing = new JsonArray();
            var manual = new JsonArray();
            foreach (var node in checks)
            {
                var check = (JsonObject)node!;
                string status = AsString(Get(check, "status")) ?? "";
                if (counts.ContainsKey(status)) counts[status]++;
                else counts["fail"]++;
                string id = AsString(Get(check, "id")) ?? "";
                if (status == "fail") failed.Add(id);
                else if (status == "unknown") missing.Add(id);
                else if (status == "manual") manual.Add(id);
            }
            return new JsonObject
            {
                ["passed"] = counts["fail"] == 0,
                ["complete"] = counts["unknown"] == 0 && counts["manual"] == 0,
                ["pass_count"] = counts["pass"],
                ["warn_count"] = counts["warn"],
                ["fail_count"] = counts["fail"],
                ["unknown_count"] = counts["unknown"],
                ["not_applicable_count"] = counts["not_applicable"],
                ["manual_count"] = counts["manual"],
                ["failed"] = failed,
                ["missing"] = missing,
                ["manual"] = manual,
                ["checks"] = checks,
            };
        }

        private static string EscapeCell(string value)
        {
            return value.Replace("\r", " ").Replace("\n", "<br>").Replace("|", "\\|");
        }

        private static string Cell(JsonObject check, string key)
        {
            if (check.TryGetPropertyValue(key, out var node))
                return EscapeCell(IsNullNode(node) ? "None" : PyStr(node));
            return EscapeCell("");
        }

        private static string IntText(JsonObject report, string key)
        {
            if (report.TryGetPropertyValue(key, out var node) && !IsNullNode(node) && node is JsonValue v)
            {
                if (v.TryGetValue<long>(out var l)) return l.ToString(CultureInfo.InvariantCulture);
                if (v.TryGetValue<int>(out var i)) return i.ToString(CultureInfo.InvariantCulture);
                if (TryNumber(node, out var d))
                    return ((long)Math.Truncate(d)).ToString(CultureInfo.InvariantCulture);
            }
            return "0";
        }

        public static string FormatQaMarkdown(JsonObject report)
        {
            if (report == null || !HasKey(report, "checks"))
                throw new ArgumentException("report must be a dict returned by run_map_qa");
            var statusText = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["pass"] = "通过",
                ["warn"] = "警告",
                ["fail"] = "未通过",
                ["unknown"] = "未检查",
                ["not_applicable"] = "不适用",
                ["manual"] = "人工复核",
            };
            var severityText = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["error"] = "错误",
                ["warning"] = "警告",
            };
            string overall;
            if (PyTruthy(Get(report, "passed")))
                overall = PyTruthy(Get(report, "complete")) ? "通过" : "通过（仍有未检查/人工复核项）";
            else
                overall = "未通过";
            var lines = new List<string>
            {
                "# 学术制图规范 QA 报告",
                "",
                "- 总体结果：" + overall,
                "- 统计：通过 " + IntText(report, "pass_count") + "，警告 " + IntText(report, "warn_count")
                    + "，未通过 " + IntText(report, "fail_count") + "，未检查 " + IntText(report, "unknown_count")
                    + "，不适用 " + IntText(report, "not_applicable_count")
                    + "，人工复核 " + IntText(report, "manual_count"),
            };
            if (PyTruthy(Get(report, "failed")))
                lines.Add("- 未通过：" + JoinIterable(Get(report, "failed"), ", "));
            if (PyTruthy(Get(report, "missing")))
                lines.Add("- 缺数据（未检查）：" + JoinIterable(Get(report, "missing"), ", "));
            if (PyTruthy(Get(report, "manual")))
                lines.Add("- 需人工复核：" + JoinIterable(Get(report, "manual"), ", "));
            lines.Add("");
            lines.Add("| 规则ID | 规则名称 | 严重级别 | 状态 | 说明 | 建议 |");
            lines.Add("| --- | --- | --- | --- | --- | --- |");
            foreach (var node in EnumerateIterable(Get(report, "checks")))
            {
                if (node is not JsonObject check) continue;
                var statusNode = Get(check, "status");
                string statusRaw;
                if (PyTruthy(statusNode)) statusRaw = PyStr(statusNode);
                else statusRaw = PyTruthy(Get(check, "passed")) ? "pass" : "fail";
                string statusDisplay = statusText.TryGetValue(statusRaw, out var st) ? st : statusRaw;
                string severityDisplay;
                if (check.TryGetPropertyValue("severity", out var sevNode))
                {
                    string sevRaw = IsNullNode(sevNode) ? "None" : PyStr(sevNode);
                    severityDisplay = severityText.TryGetValue(sevRaw, out var sv) ? sv : sevRaw;
                }
                else
                {
                    severityDisplay = "";
                }
                lines.Add("| " + Cell(check, "id") + " | " + Cell(check, "name") + " | "
                    + EscapeCell(severityDisplay) + " | " + EscapeCell(statusDisplay) + " | "
                    + Cell(check, "message") + " | " + Cell(check, "suggestion") + " |");
            }
            return string.Join("\n", lines) + "\n";
        }

        // -----------------------------------------------------------------
        // export inspection (export_check.py)
        // -----------------------------------------------------------------

        private static JsonObject InspectPdf(byte[] data)
        {
            var text = Encoding.Latin1.GetString(data);
            var fontSet = new SortedSet<string>(StringComparer.Ordinal);
            foreach (Match match in BaseFontRegex.Matches(text))
                fontSet.Add(match.Groups[1].Value);
            var fonts = new JsonArray();
            foreach (var font in fontSet)
                fonts.Add(font);
            bool hasType3 = Type3Regex.IsMatch(text);
            bool embedded = text.Contains("/FontFile", StringComparison.Ordinal)
                || text.Contains("/FontFile2", StringComparison.Ordinal)
                || text.Contains("/FontFile3", StringComparison.Ordinal);
            JsonNode? pageMm = null;
            var box = MediaBoxRegex.Match(text);
            if (box.Success)
            {
                var tokens = SplitPyWhitespace(box.Groups[1].Value);
                var numbers = new List<double>();
                bool parseOk = true;
                foreach (var token in tokens.Take(4))
                {
                    if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
                        numbers.Add(num);
                    else
                    {
                        parseOk = false;
                        break;
                    }
                }
                if (parseOk && numbers.Count == 4)
                {
                    double widthMm = Math.Round(Math.Abs(numbers[2] - numbers[0]) * 25.4 / 72.0,
                        1, MidpointRounding.ToEven);
                    double heightMm = Math.Round(Math.Abs(numbers[3] - numbers[1]) * 25.4 / 72.0,
                        1, MidpointRounding.ToEven);
                    var arr = new JsonArray();
                    arr.Add(widthMm);
                    arr.Add(heightMm);
                    pageMm = arr;
                }
            }
            return new JsonObject
            {
                ["format"] = "pdf",
                ["fonts"] = fonts,
                ["fonts_embedded"] = embedded,
                ["has_type3"] = hasType3,
                ["page_mm"] = pageMm,
            };
        }

        private static List<string> SplitPyWhitespace(string s)
        {
            var tokens = new List<string>();
            int i = 0;
            while (i < s.Length)
            {
                while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
                if (i >= s.Length) break;
                int start = i;
                while (i < s.Length && !char.IsWhiteSpace(s[i])) i++;
                tokens.Add(s.Substring(start, i - start));
            }
            return tokens;
        }

        private static long ReadUInt32BE(byte[] data, long pos)
        {
            return ((long)data[pos] << 24) | ((long)data[pos + 1] << 16)
                | ((long)data[pos + 2] << 8) | data[pos + 3];
        }

        private static JsonObject InspectPng(byte[] data, double? placedWidthMm)
        {
            bool sigOk = data.Length >= 8;
            if (sigOk)
            {
                int[] sig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
                for (int i = 0; i < 8; i++)
                {
                    if (data[i] != sig[i]) { sigOk = false; break; }
                }
            }
            if (!sigOk)
                throw new ExportCheckException("Not a PNG file (bad signature).");
            long? width = null;
            long? height = null;
            double? physDpi = null;
            long offset = 8;
            while (offset + 8 <= data.Length)
            {
                long length = ReadUInt32BE(data, offset);
                string chunkType = Encoding.ASCII.GetString(data, (int)(offset + 4), 4);
                long chunkStart = offset + 8;
                long available = data.Length - chunkStart;
                int chunkLen = available > 0 ? (int)Math.Min(length, available) : 0;
                offset += 12 + length;
                if (chunkType == "IHDR" && chunkLen >= 8)
                {
                    width = ReadUInt32BE(data, chunkStart);
                    height = ReadUInt32BE(data, chunkStart + 4);
                }
                else if (chunkType == "pHYs" && chunkLen >= 9)
                {
                    long pxPerUnit = ReadUInt32BE(data, chunkStart);
                    int unit = data[chunkStart + 8];
                    if (unit == 1)
                        physDpi = Math.Round(pxPerUnit * 0.0254, 2, MidpointRounding.ToEven);
                }
                else if (chunkType == "IEND")
                {
                    break;
                }
            }
            if (width == null || height == null)
                throw new ExportCheckException("PNG has no IHDR dimensions.");
            double? effective = null;
            if (placedWidthMm.HasValue && placedWidthMm.Value > 0)
                effective = Math.Round((double)width.Value / (placedWidthMm.Value / 25.4),
                    1, MidpointRounding.ToEven);
            var pixelSize = new JsonArray();
            pixelSize.Add(JsonValue.Create(width.Value));
            pixelSize.Add(JsonValue.Create(height.Value));
            return new JsonObject
            {
                ["format"] = "png",
                ["pixel_size"] = pixelSize,
                ["dpi"] = physDpi.HasValue ? JsonValue.Create(physDpi.Value) : null,
                ["effective_dpi"] = effective.HasValue ? JsonValue.Create(effective.Value) : null,
            };
        }

        public static JsonObject InspectExport(string path, double? placedWidthMm)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                throw new ExportCheckException("Export file not found: " + path);
            byte[] data = File.ReadAllBytes(path);
            string suffix = Path.GetExtension(path).ToLowerInvariant();
            if (suffix == ".pdf") return InspectPdf(data);
            if (suffix == ".png") return InspectPng(data, placedWidthMm);
            return new JsonObject
            {
                ["format"] = suffix.TrimStart('.'),
                ["note"] = "only PDF and PNG are parsed",
            };
        }

        public static JsonObject ExportQaSpec(JsonObject info, double? placedWidthMm)
        {
            var infoObj = info ?? new JsonObject();
            var export = new JsonObject();
            export["format"] = Get(infoObj, "format")?.DeepClone();
            var effectiveDpi = Get(infoObj, "effective_dpi");
            if (effectiveDpi != null)
            {
                export["effective_dpi"] = effectiveDpi.DeepClone();
                export["dpi"] = effectiveDpi.DeepClone();
            }
            var pixelSize = Get(infoObj, "pixel_size");
            if (pixelSize != null)
                export["pixel_size"] = pixelSize.DeepClone();
            if (placedWidthMm.HasValue)
                export["placed_width_mm"] = placedWidthMm.Value;
            if (AsString(Get(infoObj, "format")) == "pdf")
            {
                var pdf = new JsonObject();
                JsonNode? fontsNode;
                if (infoObj.TryGetPropertyValue("fonts", out var fv))
                    fontsNode = IsNullNode(fv) ? null : fv?.DeepClone();
                else
                    fontsNode = new JsonArray();
                pdf["fonts"] = fontsNode;
                var fe = Get(infoObj, "fonts_embedded");
                pdf["fonts_embedded"] = fe?.DeepClone();
                var t3 = Get(infoObj, "has_type3");
                pdf["has_type3"] = t3?.DeepClone();
                export["pdf"] = pdf;
            }
            return export;
        }

    }
}

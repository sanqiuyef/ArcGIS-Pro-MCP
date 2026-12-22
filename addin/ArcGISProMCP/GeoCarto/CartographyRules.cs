using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ArcGISProMCP.GeoCarto
{
    /// <summary>
    /// Raised on invalid rule queries or malformed layout/symbology parameters.
    /// Mirrors the Python <c>CartographyRulesError</c>.
    /// </summary>
    internal sealed class CartographyRulesException : Exception
    {
        public CartographyRulesException(string message) : base(message) { }
    }

    /// <summary>
    /// Pure-C# port of <c>geocarto_pro.cartography_rules</c>: cartographic ruleset loader,
    /// layout family recommendation, publication profiles, multi-panel layout planners and
    /// spatial-statistics / thematic symbology builders.
    /// </summary>
    internal static class CartographyRules
    {
        private const string RulesAsset = "cartography-rules.json";
        private const string ProfilesAsset = "publication-profiles.json";
        private const double Tiny = 1e-15;
        private const string Dash = "\u2013";
        private static readonly char[] Letters = "abcdefghijklmnopqrstuvwxyz".ToCharArray();
        private static readonly Regex PrefixRegex = new Regex(@"^\s*[(（][a-zA-Z][)）]\s*");
        private static readonly double[] NiceSteps = { 1.0, 2.0, 2.5, 5.0, 10.0 };

        // ------------------------------------------------------------------
        // asset loading
        // ------------------------------------------------------------------

        /// <summary>Load a fresh copy of the cartographic ruleset asset.</summary>
        public static JsonNode LoadRules()
        {
            var raw = GeoCartoAssets.LoadObject(RulesAsset);
            if (raw["spatial_statistics_palettes"] is not JsonObject)
                throw new CartographyRulesException("Malformed cartography ruleset: " + RulesAsset);
            return raw;
        }

        /// <summary>Load a fresh copy of the publication profiles asset.</summary>
        public static JsonNode LoadPublicationProfiles()
        {
            var raw = GeoCartoAssets.LoadObject(ProfilesAsset);
            if (raw["profiles"] is not JsonObject profiles)
                throw new CartographyRulesException("Malformed publication profiles: " + ProfilesAsset);
            return raw;
        }

        /// <summary>Return one publication profile by name, with <c>page_mm</c> validated.</summary>
        public static JsonNode GetPublicationProfile(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new CartographyRulesException("profile name must be a non-empty string");
            var rules = LoadPublicationProfiles();
            var profiles = rules["profiles"] as JsonObject
                ?? throw new CartographyRulesException("Malformed publication profiles: " + ProfilesAsset);
            var key = name.Trim();
            if (!profiles.TryGetPropertyValue(key, out var profileNode))
            {
                var available = string.Join(", ", profiles.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal));
                throw new CartographyRulesException(
                    string.Format("Unknown publication profile '{0}'; available: {1}", key, available));
            }
            if (profileNode is not JsonObject profile)
                throw new CartographyRulesException(string.Format("Profile '{0}' is malformed", key));

            var page = profile["page_mm"] as JsonArray;
            bool valid = page != null && page.Count == 2;
            if (valid)
            {
                foreach (var item in page)
                {
                    if (!TryAsFiniteNumber(item, out var v) || v <= 0)
                    {
                        valid = false;
                        break;
                    }
                }
            }
            if (!valid)
                throw new CartographyRulesException(
                    string.Format("Profile '{0}' has an invalid page_mm: {1}", key, JsonText(profile["page_mm"])));
            return profile.DeepClone();
        }

        // ------------------------------------------------------------------
        // layout recommendation & panel headings
        // ------------------------------------------------------------------

        /// <summary>
        /// Recommend the academic layout family for a cartographic request.
        /// </summary>
        public static JsonNode RecommendLayoutFamily(
            string taskKind = "thematic",
            int panelCount = 1,
            bool hasLandcover = false,
            bool preferPair = false)
        {
            if (string.IsNullOrWhiteSpace(taskKind))
                throw new CartographyRulesException("task_kind must be a non-empty string");
            if (panelCount < 1)
                throw new CartographyRulesException("panel_count must be an integer >= 1");
            var kind = taskKind.Trim().ToLowerInvariant();
            string family;
            string reason;
            if (kind == "study_area" || kind == "study" || kind == "research_area" || kind == "overview")
            {
                if (hasLandcover)
                {
                    family = "study_triple";
                    reason = "研究区图同时具备高程与土地利用数据时，自动推荐经典三联图（区位 + 高程 + 土地利用）。";
                }
                else if (preferPair)
                {
                    family = "study_pair";
                    reason = "研究区图采用左右双联引线布局（区位图经折线引出至主图）。";
                }
                else
                {
                    family = "study_inset";
                    reason = "单专题研究区图采用大主图 + 最空角落嵌套区位图布局。";
                }
            }
            else if (panelCount >= 2 || kind == "time_series" || kind == "multi_period"
                     || kind == "factors" || kind == "comparison")
            {
                family = "small_multiples";
                reason = string.Format(
                    CultureInfo.InvariantCulture,
                    "多期/多因子数据（{0} 组）采用等大网格小倍图，共享范围、比例尺与统一图例。",
                    panelCount);
            }
            else
            {
                family = "study_inset";
                reason = "单幅专题或空间统计图采用期刊单主图精装布局（含智能防碰撞图例、比例尺与可选区位图）。";
            }

            var rules = LoadRules();
            var families = rules["layout_families"] as JsonObject;
            if (families == null || families[family] is not JsonObject meta)
                throw new CartographyRulesException("Malformed cartography ruleset: missing layout family " + family);
            return new JsonObject
            {
                ["family"] = family,
                ["title_zh"] = S(Str(meta["title_zh"])),
                ["title_en"] = S(Str(meta["title_en"])),
                ["reason"] = reason,
                ["panel_count"] = panelCount,
            };
        }

        /// <summary>
        /// Format panel headings: single panel gets no letter; multi-panel gets
        /// <c>(a) ...</c>, <c>(b) ...</c>.
        /// </summary>
        public static JsonNode PanelHeadings(JsonArray titles)
        {
            if (titles == null || titles.Count == 0)
                throw new CartographyRulesException("titles must be a non-empty list of strings");
            var raw = new List<string>(titles.Count);
            foreach (var node in titles)
                raw.Add(StrLike(node));
            var formatted = FormatPanelHeadings(raw);
            var result = new JsonArray();
            foreach (var text in formatted)
                result.Add(text);
            return result;
        }

        // ------------------------------------------------------------------
        // spatial statistics & thematic vector symbology builders
        // ------------------------------------------------------------------

        /// <summary>Build a <c>POST /layer/style</c> payload for 7-class Getis-Ord Gi* hot/cold spots.</summary>
        public static JsonNode GiBinSymbology(
            string field = "Gi_Bin",
            bool english = false,
            int[] outlineRgb = null,
            double outlineWidthPt = 0.45)
        {
            if (string.IsNullOrWhiteSpace(field))
                throw new CartographyRulesException("field must be a non-empty string");
            var rules = LoadRules();
            var rows = PaletteRows(rules, "gi_bin");
            var uniqueValues = new JsonArray();
            foreach (var row in rows)
            {
                var arr = row as JsonArray;
                if (arr == null || arr.Count < 4)
                    throw new CartographyRulesException("Malformed cartography ruleset: gi_bin class row");
                var item = new JsonArray
                {
                    CloneNode(arr[0]),
                    S(english ? Str(arr[2]) : Str(arr[1])),
                    IntArray(arr[3]),
                };
                uniqueValues.Add(item);
            }
            return new JsonObject
            {
                ["style_kind"] = "polygon_unique",
                ["field"] = field.Trim(),
                ["unique_values"] = uniqueValues,
                ["outline_rgb"] = IntArray(outlineRgb ?? new[] { 110, 110, 110 }),
                ["outline_width_pt"] = outlineWidthPt,
                ["legend_title"] = english ? "Hot Spot Analysis (Gi*)" : "冷热点分析（Gi*）",
            };
        }

        /// <summary>Build a <c>POST /layer/style</c> payload for 5-class Anselin Local Moran's I (LISA).</summary>
        public static JsonNode LisaCotypeSymbology(
            string field = "COType",
            bool english = false,
            int[] outlineRgb = null,
            double outlineWidthPt = 0.45)
        {
            if (string.IsNullOrWhiteSpace(field))
                throw new CartographyRulesException("field must be a non-empty string");
            var rules = LoadRules();
            var rows = PaletteRows(rules, "lisa_cotype");
            var uniqueValues = new JsonArray();
            foreach (var row in rows)
            {
                var arr = row as JsonArray;
                if (arr == null || arr.Count < 4)
                    throw new CartographyRulesException("Malformed cartography ruleset: lisa_cotype class row");
                var item = new JsonArray
                {
                    CloneNode(arr[0]),
                    S(english ? Str(arr[2]) : Str(arr[1])),
                    IntArray(arr[3]),
                };
                uniqueValues.Add(item);
            }
            return new JsonObject
            {
                ["style_kind"] = "polygon_unique",
                ["field"] = field.Trim(),
                ["unique_values"] = uniqueValues,
                ["outline_rgb"] = IntArray(outlineRgb ?? new[] { 110, 110, 110 }),
                ["outline_width_pt"] = outlineWidthPt,
                ["legend_title"] = english ? "LISA Cluster Type" : "空间自相关聚类（LISA）",
            };
        }

        /// <summary>
        /// Build a zero-split diverging <c>polygon_graduated</c> payload (for GWR coefficients / changes).
        /// </summary>
        public static JsonNode SignedDivergingSymbology(
            JsonArray values,
            string field,
            int classes = 7,
            bool english = false,
            int[] outlineRgb = null,
            double outlineWidthPt = 0.45)
        {
            if (string.IsNullOrWhiteSpace(field))
                throw new CartographyRulesException("field must be a non-empty string");
            if (classes < 2)
                throw new CartographyRulesException("classes must be an integer >= 2");

            var numbers = new List<double>();
            CollectNumbers(values, numbers);
            var classified = ClassifyAuto(numbers, classes);

            var rules = LoadRules();
            var palette = rules["spatial_statistics_palettes"] as JsonObject;
            var signed = palette?["signed_diverging"] as JsonObject;
            var rampNode = signed?["cold_to_warm_rgb"] as JsonArray;
            if (rampNode == null)
                throw new CartographyRulesException("Malformed cartography ruleset: signed_diverging ramp");
            var ramp = new List<int[]>();
            foreach (var item in rampNode)
                ramp.Add(IntList(item));

            int nClasses = classified.Breaks.Length - 1;
            var colors = InterpolateRamp(ramp, nClasses);

            var breaksArray = new JsonArray();
            foreach (var b in classified.Breaks)
                breaksArray.Add(JsonValue.Create(b));
            var labelsArray = new JsonArray();
            foreach (var l in classified.Labels)
                labelsArray.Add(l);
            var colorsArray = new JsonArray();
            foreach (var rgb in colors)
                colorsArray.Add(IntArray(rgb));

            return new JsonObject
            {
                ["style_kind"] = "polygon_graduated",
                ["field"] = field.Trim(),
                ["breaks"] = breaksArray,
                ["labels"] = labelsArray,
                ["colors"] = colorsArray,
                ["method_used"] = classified.MethodUsed,
                ["outline_rgb"] = IntArray(outlineRgb ?? new[] { 115, 115, 115 }),
                ["outline_width_pt"] = outlineWidthPt,
                ["legend_title"] = english ? "Regression Coefficient" : "回归系数 / 变化量",
            };
        }

        /// <summary>Build a graded <c>line_symbol</c> payload for Strahler/hierarchical river networks.</summary>
        public static JsonNode RiverOrderSymbology(string field = "ORDER", bool english = false)
        {
            if (string.IsNullOrWhiteSpace(field))
                throw new CartographyRulesException("field must be a non-empty string");
            var rules = LoadRules();
            var hydrology = rules["hydrology_and_admin_symbols"] as JsonObject;
            var riverOrders = hydrology?["river_orders"] as JsonObject;
            var classes = riverOrders?["classes"] as JsonArray;
            if (classes == null)
                throw new CartographyRulesException("Malformed cartography ruleset: river_orders");

            var rows = new List<(int order, string labelZh, string labelEn, int[] rgb, double widthPt)>();
            foreach (var node in classes)
            {
                if (node is not JsonObject row)
                    throw new CartographyRulesException("Malformed cartography ruleset: river order row");
                rows.Add((
                    NumInt(row["order"]),
                    Str(row["label_zh"]),
                    Str(row["label_en"]),
                    IntList(row["rgb"]),
                    Num(row["width_pt"])));
            }
            var items = rows.OrderBy(r => r.order).ToList();

            var breaks = new JsonArray { JsonValue.Create(0.5) };
            foreach (var row in items)
                breaks.Add(JsonValue.Create(row.order + 0.5));
            var labels = new JsonArray();
            var colors = new JsonArray();
            var widths = new JsonArray();
            foreach (var row in items)
            {
                labels.Add(english ? row.labelEn : row.labelZh);
                colors.Add(IntArray(row.rgb));
                widths.Add(JsonValue.Create(row.widthPt));
            }
            return new JsonObject
            {
                ["style_kind"] = "line_symbol",
                ["field"] = field.Trim(),
                ["breaks"] = breaks,
                ["labels"] = labels,
                ["colors"] = colors,
                ["line_widths"] = widths,
            };
        }

        /// <summary>Build a <c>point_symbol</c> payload for prefecture (double-ring) or county (dot) seats.</summary>
        public static JsonNode AdminSeatSymbology(
            string level = "city",
            bool english = false,
            string labelField = null)
        {
            var lvl = (level ?? string.Empty).Trim().ToLowerInvariant();
            var key = (lvl == "city" || lvl == "prefecture" || lvl == "city_seat") ? "city_seat" : "county_seat";
            var rules = LoadRules();
            var hydrology = rules["hydrology_and_admin_symbols"] as JsonObject;
            var adminSeats = hydrology?["admin_seats"] as JsonObject;
            var cfg = adminSeats?[key] as JsonObject;
            if (cfg == null)
                throw new CartographyRulesException("Malformed cartography ruleset: admin_seats." + key);

            var payload = new JsonObject
            {
                ["style_kind"] = "point_symbol",
                ["marker_style"] = S(Str(cfg["marker_style"])),
                ["fill_rgb"] = IntArray(cfg["fill_rgb"]),
                ["outline_rgb"] = IntArray(cfg["outline_rgb"]),
                ["size_pt"] = Num(cfg["size_pt"]),
                ["legend_label"] = english ? Str(cfg["label_en"]) : Str(cfg["label_zh"]),
            };
            if (!string.IsNullOrEmpty(labelField))
                payload["label_field"] = labelField.Trim();
            return payload;
        }

        /// <summary>Build a dashed <c>line_symbol</c> payload for the standard China ten-dash maritime line.</summary>
        public static JsonNode TenDashLineSymbology(bool english = false)
        {
            var rules = LoadRules();
            var hydrology = rules["hydrology_and_admin_symbols"] as JsonObject;
            var cfg = hydrology?["ten_dash_line"] as JsonObject;
            if (cfg == null)
                throw new CartographyRulesException("Malformed cartography ruleset: ten_dash_line");

            return new JsonObject
            {
                ["style_kind"] = "line_symbol",
                ["outline_rgb"] = IntArray(cfg["outline_rgb"]),
                ["outline_width_pt"] = Num(cfg["outline_width_pt"]),
                ["dash_pattern"] = NumArray(cfg["dash_pattern"]),
                ["legend_label"] = english ? Str(cfg["label_en"]) : Str(cfg["label_zh"]),
            };
        }

        // ------------------------------------------------------------------
        // multi-panel layout geometry planners (pure mm math)
        // ------------------------------------------------------------------

        /// <summary>Plan deterministic geometry for classic study-area layouts (triple / pair / inset).</summary>
        public static JsonNode PlanStudyAreaLayout(
            string family = "triple",
            double[] pageMm = null,
            bool english = false,
            bool includeSouthSea = true)
        {
            var fam = (family ?? string.Empty).Trim().ToLowerInvariant();
            if (fam.StartsWith("study_", StringComparison.Ordinal))
                fam = fam.Substring("study_".Length);
            if (fam != "triple" && fam != "pair" && fam != "inset")
                throw new CartographyRulesException("family must be 'triple', 'pair', or 'inset'");

            double pw, ph;
            if (pageMm == null)
            {
                pw = 420.0;
                ph = 297.0;
            }
            else
            {
                if (pageMm.Length < 2)
                    throw new CartographyRulesException("page_mm must be a two-element array");
                pw = pageMm[0];
                ph = pageMm[1];
            }
            if (pw < 70.0 || ph < 50.0)
                throw new CartographyRulesException("page_mm must be at least [70, 50] mm");

            double sx = pw / 420.0;
            double sy = ph / 297.0;

            double[] Rect(double x, double y, double w, double h)
            {
                return new[]
                {
                    Round2(x * sx), Round2(y * sy),
                    Round2(w * sx), Round2(h * sy),
                };
            }

            var panels = new JsonArray();
            var legends = new JsonArray();
            var scalebars = new JsonArray();
            var northArrows = new JsonArray();
            var connectors = new JsonArray();

            if (fam == "triple")
            {
                panels.Add(new JsonObject
                {
                    ["name"] = "locator_frame",
                    ["role"] = "locator",
                    ["heading"] = S(english ? "(a) Location" : "(a) 研究区区位"),
                    ["rect"] = NumArray(Rect(10.0, 176.0, 118.0, 92.0)),
                    ["graticule"] = false,
                    ["is_inset"] = false,
                });
                if (includeSouthSea)
                {
                    panels.Add(new JsonObject
                    {
                        ["name"] = "south_sea_frame",
                        ["role"] = "south_sea",
                        ["heading"] = S(english ? "South China Sea" : "南海诸岛"),
                        ["rect"] = NumArray(Rect(104.0, 178.0, 22.0, 27.0)),
                        ["graticule"] = false,
                        ["is_inset"] = true,
                    });
                }
                panels.Add(new JsonObject
                {
                    ["name"] = "elevation_frame",
                    ["role"] = "elevation",
                    ["heading"] = S(english ? "(b) Elevation" : "(b) 高程"),
                    ["rect"] = NumArray(Rect(142.0, 26.0, 128.0, 242.0)),
                    ["graticule"] = true,
                    ["graticule_edges"] = StrArray("left", "bottom", "top"),
                    ["is_inset"] = false,
                });
                panels.Add(new JsonObject
                {
                    ["name"] = "landcover_frame",
                    ["role"] = "landcover",
                    ["heading"] = S(english ? "(c) Land cover" : "(c) 土地利用"),
                    ["rect"] = NumArray(Rect(282.0, 26.0, 128.0, 242.0)),
                    ["graticule"] = true,
                    ["graticule_edges"] = StrArray("right", "bottom", "top"),
                    ["is_inset"] = false,
                });
                legends.Add(new JsonObject
                {
                    ["name"] = "elevation_legend",
                    ["map_frame_name"] = "elevation_frame",
                    ["title"] = S(english ? "Elevation (m)" : "高程 (m)"),
                    ["rect"] = NumArray(Rect(10.0, 102.0, 118.0, 62.0)),
                    ["columns"] = 2,
                    ["draw_card"] = true,
                });
                legends.Add(new JsonObject
                {
                    ["name"] = "landcover_legend",
                    ["map_frame_name"] = "landcover_frame",
                    ["title"] = S(english ? "Land cover" : "土地利用"),
                    ["rect"] = NumArray(Rect(10.0, 26.0, 118.0, 70.0)),
                    ["columns"] = 2,
                    ["draw_card"] = true,
                });
                scalebars.Add(new JsonObject
                {
                    ["name"] = "shared_scalebar",
                    ["map_frame_name"] = "elevation_frame",
                    ["rect"] = NumArray(Rect(148.0, 32.0, 62.0, 14.0)),
                    ["draw_card"] = true,
                });
                northArrows.Add(new JsonObject
                {
                    ["name"] = "shared_north_arrow",
                    ["map_frame_name"] = "elevation_frame",
                    ["rect"] = NumArray(Rect(148.0, 240.0, 14.0, 22.0)),
                    ["style"] = "default",
                    ["draw_card"] = false,
                });
            }
            else if (fam == "pair")
            {
                var locRect = Rect(12.0, 126.0, 150.0, 140.0);
                var mainRect = Rect(184.0, 26.0, 224.0, 240.0);
                panels.Add(new JsonObject
                {
                    ["name"] = "locator_frame",
                    ["role"] = "locator",
                    ["heading"] = S(english ? "(a) Location" : "(a) 研究区区位"),
                    ["rect"] = NumArray(locRect),
                    ["graticule"] = false,
                    ["is_inset"] = false,
                });
                if (includeSouthSea)
                {
                    panels.Add(new JsonObject
                    {
                        ["name"] = "south_sea_frame",
                        ["role"] = "south_sea",
                        ["heading"] = S(english ? "South China Sea" : "南海诸岛"),
                        ["rect"] = NumArray(Rect(136.0, 128.0, 24.0, 29.0)),
                        ["graticule"] = false,
                        ["is_inset"] = true,
                    });
                }
                panels.Add(new JsonObject
                {
                    ["name"] = "main_frame",
                    ["role"] = "main",
                    ["heading"] = S(english ? "(b) Study Area" : "(b) 研究区高程与地形"),
                    ["rect"] = NumArray(mainRect),
                    ["graticule"] = true,
                    ["graticule_edges"] = StrArray("left", "bottom", "right", "top"),
                    ["is_inset"] = false,
                });
                connectors = new JsonArray
                {
                    new JsonArray
                    {
                        NumArray(new[]
                        {
                            Round2(locRect[0] + locRect[2]),
                            Round2(locRect[1] + locRect[3] * 0.65),
                        }),
                        NumArray(new[]
                        {
                            mainRect[0],
                            Round2(mainRect[1] + mainRect[3]),
                        }),
                    },
                    new JsonArray
                    {
                        NumArray(new[]
                        {
                            Round2(locRect[0] + locRect[2]),
                            Round2(locRect[1] + locRect[3] * 0.35),
                        }),
                        NumArray(new[]
                        {
                            mainRect[0],
                            mainRect[1],
                        }),
                    },
                };
                legends.Add(new JsonObject
                {
                    ["name"] = "main_legend",
                    ["map_frame_name"] = "main_frame",
                    ["title"] = S(english ? "Legend" : "图 例"),
                    ["rect"] = NumArray(Rect(12.0, 26.0, 150.0, 92.0)),
                    ["columns"] = 2,
                    ["draw_card"] = true,
                });
                scalebars.Add(new JsonObject
                {
                    ["name"] = "main_scalebar",
                    ["map_frame_name"] = "main_frame",
                    ["rect"] = NumArray(Rect(192.0, 32.0, 72.0, 15.0)),
                    ["draw_card"] = true,
                });
                northArrows.Add(new JsonObject
                {
                    ["name"] = "main_north_arrow",
                    ["map_frame_name"] = "main_frame",
                    ["rect"] = NumArray(Rect(192.0, 238.0, 14.0, 22.0)),
                    ["style"] = "default",
                    ["draw_card"] = false,
                });
            }
            else
            {
                panels.Add(new JsonObject
                {
                    ["name"] = "main_frame",
                    ["role"] = "main",
                    ["heading"] = null,
                    ["rect"] = NumArray(Rect(24.0, 22.0, 372.0, 244.0)),
                    ["graticule"] = true,
                    ["graticule_edges"] = StrArray("left", "bottom", "right", "top"),
                    ["is_inset"] = false,
                });
                panels.Add(new JsonObject
                {
                    ["name"] = "locator_frame",
                    ["role"] = "locator",
                    ["heading"] = S(english ? "Location" : "区位示意图"),
                    ["rect"] = NumArray(Rect(310.0, 198.0, 78.0, 60.0)),
                    ["graticule"] = false,
                    ["is_inset"] = true,
                });
                if (includeSouthSea)
                {
                    panels.Add(new JsonObject
                    {
                        ["name"] = "south_sea_frame",
                        ["role"] = "south_sea",
                        ["heading"] = null,
                        ["rect"] = NumArray(Rect(368.0, 200.0, 18.0, 22.0)),
                        ["graticule"] = false,
                        ["is_inset"] = true,
                    });
                }
                legends.Add(new JsonObject
                {
                    ["name"] = "main_legend",
                    ["map_frame_name"] = "main_frame",
                    ["title"] = S(english ? "Legend" : "图 例"),
                    ["rect"] = NumArray(Rect(322.0, 30.0, 66.0, 94.0)),
                    ["columns"] = 1,
                    ["draw_card"] = true,
                });
                scalebars.Add(new JsonObject
                {
                    ["name"] = "main_scalebar",
                    ["map_frame_name"] = "main_frame",
                    ["rect"] = NumArray(Rect(32.0, 30.0, 76.0, 16.0)),
                    ["draw_card"] = true,
                });
                northArrows.Add(new JsonObject
                {
                    ["name"] = "main_north_arrow",
                    ["map_frame_name"] = "main_frame",
                    ["rect"] = NumArray(Rect(32.0, 234.0, 15.0, 23.0)),
                    ["style"] = "default",
                    ["draw_card"] = false,
                });
            }

            bool isInset = fam == "inset";
            return new JsonObject
            {
                ["family"] = "study_" + fam,
                ["page_mm"] = NumArray(new[] { Round2(pw), Round2(ph) }),
                ["double_neatline"] = isInset,
                ["outer_neatline_rect"] = isInset ? NumArray(Rect(24.0, 22.0, 372.0, 244.0)) : null,
                ["panels"] = panels,
                ["legends"] = legends,
                ["scalebars"] = scalebars,
                ["north_arrows"] = northArrows,
                ["connector_lines"] = connectors,
            };
        }

        /// <summary>
        /// Plan optimal equal-size multi-panel grid (1x2, 1x3, 2x2, 2x3, 3x3, ...) maximizing panel area.
        /// </summary>
        public static JsonNode PlanSmallMultiples(
            int nPanels,
            double regionAspect = 1.0,
            JsonArray titles = null,
            int? columns = null,
            double[] pageMm = null,
            bool english = false,
            bool sharedLegend = true,
            double[] legendSize = null)
        {
            if (nPanels < 2 || nPanels > 16)
                throw new CartographyRulesException("n_panels must be an integer in 2..16");
            double aspect = regionAspect;
            if (!double.IsFinite(aspect) || aspect <= 0)
                throw new CartographyRulesException("region_aspect must be a positive finite number");
            if (columns.HasValue && (columns.Value < 1 || columns.Value > nPanels))
                throw new CartographyRulesException("columns must be an integer in 1..n_panels");

            if (pageMm != null && pageMm.Length < 2)
                throw new CartographyRulesException("page_mm must be a two-element array");
            double pw = pageMm == null ? 420.0 : pageMm[0];
            double ph = pageMm == null ? 297.0 : pageMm[1];
            if (pw <= 0 || ph <= 0)
                throw new CartographyRulesException("page_mm must be positive");

            double scale = Math.Max(0.15, Math.Min(1.0, Math.Min(pw / 420.0, ph / 297.0)));
            double legW, legH;
            if (legendSize == null)
            {
                legW = 70.0 * scale;
                legH = 64.0 * scale;
            }
            else
            {
                if (legendSize.Length < 2)
                    throw new CartographyRulesException("legend_size must be a two-element array");
                legW = legendSize[0];
                legH = legendSize[1];
            }
            double margin = 10.0 * scale;
            double titleBand = 18.0 * scale;
            double footerBand = 12.0 * scale;
            double gutterX = 12.0 * scale;
            double headingH = 8.0 * scale;
            double gapY = 10.0 * scale;

            bool hasBest = false;
            double bestArea = 0.0;
            int bestCols = 0, bestRows = 0;
            double bestW = 0.0, bestH = 0.0;
            string bestMode = null;
            double bestExtraRight = 0.0, bestExtraBelow = 0.0;

            var colCandidates = columns.HasValue
                ? new List<int> { columns.Value }
                : Enumerable.Range(1, nPanels).ToList();
            foreach (var cols in colCandidates)
            {
                int rows = (int)Math.Ceiling(nPanels / (double)cols);
                int spare = rows * cols - nPanels;
                if (spare > 1 && !columns.HasValue)
                    continue;
                List<string> modes;
                if (sharedLegend && spare >= 1)
                    modes = new List<string> { "cell" };
                else if (sharedLegend)
                    modes = new List<string> { "right", "below" };
                else
                    modes = new List<string> { "none" };
                foreach (var mode in modes)
                {
                    double extraRight = mode == "right" ? legW + 8.0 * scale : 0.0;
                    double extraBelow = mode == "below" ? legH + 6.0 * scale : 0.0;
                    double availW = pw - 2 * margin - extraRight - (cols - 1) * gutterX - 10.0 * scale;
                    double availH = ph - titleBand - footerBand - extraBelow - rows * headingH
                                    - (rows - 1) * gapY - 6.0 * scale;
                    if (availW <= Math.Max(6.0, 20.0 * scale) || availH <= Math.Max(6.0, 20.0 * scale))
                        continue;
                    double cellW = availW / cols;
                    double cellH = availH / rows;
                    double w, h;
                    if (cellW / cellH <= aspect)
                    {
                        w = cellW;
                        h = cellW / aspect;
                    }
                    else
                    {
                        w = cellH * aspect;
                        h = cellH;
                    }
                    if (mode == "cell" && (w < legW * 0.72 || h < legH * 0.55))
                        continue;
                    double area = w * h;
                    if (!hasBest || area > bestArea + 1e-6)
                    {
                        hasBest = true;
                        bestArea = area;
                        bestCols = cols;
                        bestRows = rows;
                        bestW = w;
                        bestH = h;
                        bestMode = mode;
                        bestExtraRight = extraRight;
                        bestExtraBelow = extraBelow;
                    }
                }
            }

            if (!hasBest)
            {
                throw new CartographyRulesException(string.Format(
                    CultureInfo.InvariantCulture,
                    "Could not fit {0} panels onto page [{1}]",
                    nPanels,
                    pageMm == null
                        ? "420.0, 297.0"
                        : string.Join(", ", pageMm.Select(v => v.ToString("R", CultureInfo.InvariantCulture)))));
            }

            int finalCols = bestCols;
            int finalRows = bestRows;
            double panelW = bestW;
            double panelH = bestH;
            string legendMode = bestMode;
            double extraR = bestExtraRight;
            double extraB = bestExtraBelow;

            double blockW = finalCols * panelW + (finalCols - 1) * gutterX;
            double blockH = finalRows * (panelH + headingH) + (finalRows - 1) * gapY;
            double x0 = margin + 5.0 * scale
                        + Math.Max(0.0, (pw - 2 * margin - 10.0 * scale - blockW - extraR) / 2.0);
            double yTop = ph - titleBand
                          - Math.Max(0.0, (ph - titleBand - footerBand - extraB - blockH) / 2.0);

            List<string> rawTitles;
            if (titles != null && titles.Count > 0)
            {
                rawTitles = new List<string>(titles.Count);
                foreach (var node in titles)
                    rawTitles.Add(StrLike(node));
            }
            else
            {
                rawTitles = new List<string>();
                for (int i = 0; i < nPanels; i++)
                    rawTitles.Add("Panel " + (i + 1).ToString(CultureInfo.InvariantCulture));
            }
            if (rawTitles.Count != nPanels)
                throw new CartographyRulesException(string.Format(
                    CultureInfo.InvariantCulture,
                    "titles length ({0}) must equal n_panels ({1})",
                    rawTitles.Count, nPanels));
            var formattedHeadings = FormatPanelHeadings(rawTitles);

            var panels = new JsonArray();
            for (int idx = 0; idx < nPanels; idx++)
            {
                int row = idx / finalCols;
                int col = idx % finalCols;
                double px = x0 + col * (panelW + gutterX);
                double py = yTop - (row + 1) * panelH - row * (headingH + gapY) - headingH;
                var edges = new List<string>();
                if (col == 0) edges.Add("left");
                if (col == finalCols - 1 || idx == nPanels - 1) edges.Add("right");
                if (row == 0) edges.Add("top");
                if (row == finalRows - 1 || (idx + finalCols >= nPanels)) edges.Add("bottom");
                var edgeArray = new JsonArray();
                foreach (var e in edges) edgeArray.Add(e);
                panels.Add(new JsonObject
                {
                    ["name"] = "panel_" + (idx + 1).ToString(CultureInfo.InvariantCulture),
                    ["row"] = row,
                    ["col"] = col,
                    ["heading"] = S(formattedHeadings[idx]),
                    ["rect"] = NumArray(new[] { Round2(px), Round2(py), Round2(panelW), Round2(panelH) }),
                    ["graticule"] = true,
                    ["graticule_edges"] = edgeArray,
                    ["is_inset"] = false,
                });
            }

            var legends = new JsonArray();
            var scalebars = new JsonArray();
            var northArrows = new JsonArray();
            if (sharedLegend)
            {
                JsonArray legRect, sbRect, naRect;
                if (legendMode == "cell")
                {
                    int row = nPanels / finalCols;
                    int col = nPanels % finalCols;
                    double lx = x0 + col * (panelW + gutterX);
                    double ly = yTop - (row + 1) * panelH - row * (headingH + gapY) - headingH;
                    legRect = NumArray(new[]
                    {
                        Round2(lx), Round2(ly + 18.0 * scale), Round2(panelW),
                        Round2(Math.Max(24.0 * scale, panelH - 18.0 * scale)),
                    });
                    sbRect = NumArray(new[]
                    {
                        Round2(lx), Round2(ly),
                        Round2(Math.Min(panelW * 0.72, 68.0 * scale)), 14.0 * scale,
                    });
                    naRect = NumArray(new[]
                    {
                        Round2(lx + panelW - 16.0 * scale), Round2(ly),
                        14.0 * scale, 18.0 * scale,
                    });
                }
                else if (legendMode == "right")
                {
                    double lx = x0 + blockW + 8.0 * scale;
                    double ly = yTop - blockH;
                    legRect = NumArray(new[]
                    {
                        Round2(lx), Round2(ly + 24.0 * scale), Round2(legW),
                        Round2(Math.Max(0.0, Math.Min(blockH - 24.0 * scale, 130.0 * scale))),
                    });
                    sbRect = NumArray(new[]
                    {
                        Round2(lx), Round2(ly), Round2(legW), 15.0 * scale,
                    });
                    naRect = NumArray(new[]
                    {
                        Round2(lx + legW / 2.0 - 7.5 * scale), Round2(yTop - 28.0 * scale),
                        15.0 * scale, 22.0 * scale,
                    });
                }
                else
                {
                    double ly = footerBand + 2.0 * scale;
                    legRect = NumArray(new[]
                    {
                        Round2(x0), Round2(ly),
                        Round2(Math.Min(blockW * 0.65, 220.0 * scale)), Round2(legH),
                    });
                    sbRect = NumArray(new[]
                    {
                        Round2(x0 + blockW - 76.0 * scale), Round2(ly + 4.0 * scale),
                        74.0 * scale, 15.0 * scale,
                    });
                    naRect = NumArray(new[]
                    {
                        Round2(x0 + blockW - 20.0 * scale), Round2(ly + 24.0 * scale),
                        15.0 * scale, 22.0 * scale,
                    });
                }
                legends.Add(new JsonObject
                {
                    ["name"] = "shared_legend",
                    ["map_frame_name"] = "panel_1",
                    ["title"] = S(english ? "Legend" : "图 例"),
                    ["rect"] = legRect,
                    ["columns"] = legendMode == "below" ? 2 : 1,
                    ["draw_card"] = true,
                });
                scalebars.Add(new JsonObject
                {
                    ["name"] = "shared_scalebar",
                    ["map_frame_name"] = "panel_1",
                    ["rect"] = sbRect,
                    ["draw_card"] = true,
                });
                northArrows.Add(new JsonObject
                {
                    ["name"] = "shared_north_arrow",
                    ["map_frame_name"] = "panel_1",
                    ["rect"] = naRect,
                    ["style"] = "default",
                    ["draw_card"] = false,
                });
            }

            return new JsonObject
            {
                ["family"] = "small_multiples",
                ["page_mm"] = NumArray(new[] { Round2(pw), Round2(ph) }),
                ["grid"] = new JsonObject
                {
                    ["rows"] = finalRows,
                    ["cols"] = finalCols,
                    ["panel_width_mm"] = Round2(panelW),
                    ["panel_height_mm"] = Round2(panelH),
                },
                ["legend_mode"] = legendMode,
                ["double_neatline"] = false,
                ["outer_neatline_rect"] = null,
                ["panels"] = panels,
                ["legends"] = legends,
                ["scalebars"] = scalebars,
                ["north_arrows"] = northArrows,
                ["connector_lines"] = new JsonArray(),
            };
        }

        // ------------------------------------------------------------------
        // helpers for JSON asset access
        // ------------------------------------------------------------------

        private static JsonArray PaletteRows(JsonNode rules, string paletteKey)
        {
            var palettes = rules["spatial_statistics_palettes"] as JsonObject;
            var palette = palettes?[paletteKey] as JsonObject;
            var classes = palette?["classes"] as JsonArray;
            if (classes == null)
                throw new CartographyRulesException("Malformed cartography ruleset: " + paletteKey);
            return classes;
        }

        private static JsonNode S(string value)
        {
            return value == null ? null : JsonValue.Create(value);
        }

        private static JsonNode CloneNode(JsonNode node)
        {
            return node == null ? null : node.DeepClone();
        }

        private static string Str(JsonNode node)
        {
            if (node == null) return null;
            if (node is JsonValue v && v.TryGetValue<string>(out var s)) return s;
            return null;
        }

        private static string StrLike(JsonNode node)
        {
            if (node == null) return "None";
            if (node is JsonValue v)
            {
                if (v.TryGetValue<string>(out var s)) return s;
                if (v.TryGetValue<bool>(out var b)) return b ? "True" : "False";
            }
            return node.ToString();
        }

        private static double Num(JsonNode node)
        {
            if (!TryAsFiniteNumber(node, out var value))
                throw new CartographyRulesException("Expected a numeric value in JSON asset");
            return value;
        }

        private static int NumInt(JsonNode node)
        {
            if (node is JsonValue v && v.TryGetValue<int>(out var i)) return i;
            return (int)Num(node);
        }

        private static bool TryAsFiniteNumber(JsonNode node, out double value)
        {
            value = 0.0;
            if (node is JsonValue v)
            {
                if (v.TryGetValue<double>(out var d))
                {
                    if (double.IsFinite(d)) { value = d; return true; }
                    return false;
                }
                if (v.TryGetValue<int>(out var i)) { value = i; return true; }
                if (v.TryGetValue<long>(out var l)) { value = l; return true; }
                if (v.TryGetValue<JsonElement>(out var el))
                {
                    if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var ed))
                    {
                        value = ed;
                        return double.IsFinite(ed);
                    }
                }
            }
            return false;
        }

        private static int[] IntList(JsonNode node)
        {
            if (node is not JsonArray arr)
                throw new CartographyRulesException("Expected an array in JSON asset");
            var list = new int[arr.Count];
            for (int i = 0; i < arr.Count; i++)
                list[i] = NumInt(arr[i]);
            return list;
        }

        private static JsonArray IntArray(JsonNode node)
        {
            var values = IntList(node);
            var arr = new JsonArray();
            foreach (var v in values) arr.Add(JsonValue.Create(v));
            return arr;
        }

        private static JsonArray IntArray(int[] values)
        {
            var arr = new JsonArray();
            foreach (var v in values) arr.Add(JsonValue.Create(v));
            return arr;
        }

        private static JsonArray NumArray(JsonNode node)
        {
            if (node is not JsonArray arr)
                throw new CartographyRulesException("Expected an array in JSON asset");
            var result = new JsonArray();
            foreach (var item in arr)
                result.Add(JsonValue.Create(Num(item)));
            return result;
        }

        private static JsonArray NumArray(IEnumerable<double> values)
        {
            var arr = new JsonArray();
            foreach (var v in values) arr.Add(JsonValue.Create(v));
            return arr;
        }

        private static JsonArray StrArray(params string[] values)
        {
            var arr = new JsonArray();
            foreach (var v in values) arr.Add(v);
            return arr;
        }

        private static double Round2(double value)
        {
            return Math.Round(value, 2);
        }

        private static string JsonText(JsonNode node)
        {
            if (node == null) return "None";
            return node.ToJsonString();
        }

        private static List<string> FormatPanelHeadings(List<string> titles)
        {
            var cleaned = titles.Select(t => PrefixRegex.Replace((t ?? string.Empty).Trim(), string.Empty)).ToList();
            if (cleaned.Count == 1)
                return cleaned;
            if (cleaned.Count > Letters.Length)
                throw new CartographyRulesException("At most " + Letters.Length + " panels are supported");
            var result = new List<string>(cleaned.Count);
            for (int i = 0; i < cleaned.Count; i++)
                result.Add("(" + Letters[i] + ") " + cleaned[i]);
            return result;
        }

        private static void CollectNumbers(JsonNode node, List<double> output)
        {
            if (node == null) return;
            if (node is JsonArray arr)
            {
                foreach (var item in arr) CollectNumbers(item, output);
                return;
            }
            if (node is JsonValue v)
            {
                if (TryAsFiniteNumber(node, out var d))
                {
                    output.Add(d);
                    return;
                }
                if (v.TryGetValue<bool>(out var b))
                {
                    output.Add(b ? 1.0 : 0.0);
                    return;
                }
                if (v.TryGetValue<string>(out var s))
                {
                    if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                        && double.IsFinite(parsed))
                        output.Add(parsed);
                }
            }
        }

        // ------------------------------------------------------------------
        // pure C# port of classify_engine.auto_breaks (method='auto')
        // ------------------------------------------------------------------

        private sealed class ClassifyResult
        {
            public double[] Breaks;
            public string[] Labels;
            public string MethodUsed;
            public double Skewness;
            public bool Capped;
        }

        private static List<int[]> InterpolateRamp(List<int[]> ramp, int n)
        {
            if (n < 1)
                throw new CartographyRulesException("n must be >= 1");
            if (n == 1)
            {
                var mid = ramp[ramp.Count / 2];
                return new List<int[]> { new[] { mid[0], mid[1], mid[2] } };
            }
            var output = new List<int[]>(n);
            for (int i = 0; i < n; i++)
            {
                double t = i * (ramp.Count - 1) / (double)(n - 1);
                int lo = (int)Math.Floor(t);
                int hi = Math.Min(ramp.Count - 1, lo + 1);
                double frac = t - lo;
                var rgb = new int[3];
                for (int c = 0; c < 3; c++)
                {
                    double value = ramp[lo][c] + (ramp[hi][c] - ramp[lo][c]) * frac;
                    rgb[c] = (int)Math.Round(value);
                }
                output.Add(rgb);
            }
            return output;
        }

        private static ClassifyResult ClassifyAuto(List<double> numbers, int classes)
        {
            if (numbers == null || numbers.Count == 0)
                throw new CartographyRulesException("auto_breaks needs at least one finite numeric value");
            var data = numbers.ToArray();
            Array.Sort(data);
            double lower = data[0];
            double upper = data[data.Length - 1];
            if (lower == upper)
                return ConstantResult(lower);

            var sample = SampleSorted(data);
            double skewness = Skewness(sample);
            if (classes <= 1)
                return SingleResult(lower, upper, "auto", skewness);
            if (CrossesZero(lower, upper))
                return ZeroCenteredResult(sample, lower, upper, classes, skewness);
            if (IsExtremeRight(sample, lower, upper, skewness))
                return LogResult(sample, lower, upper, classes, skewness);
            return JenksResult(sample, lower, upper, classes, skewness);
        }

        private static ClassifyResult ConstantResult(double value)
        {
            return new ClassifyResult
            {
                Breaks = new[] { Clean(value), Clean(value) },
                Labels = new[]
                {
                    "= " + FormatNumber(value, DecimalPlaces(new[] { value })),
                },
                MethodUsed = "constant",
                Skewness = 0.0,
                Capped = false,
            };
        }

        private static ClassifyResult SingleResult(double lower, double upper, string method, double skewness)
        {
            return BuildResult(new[] { lower, upper }, method, skewness, false, null, false);
        }

        private static ClassifyResult BuildResult(
            double[] breaks,
            string method,
            double skewness,
            bool capped = false,
            int? decimals = null,
            bool openLow = false)
        {
            var labels = BuildLabels(breaks, capped, decimals, openLow);
            var cleaned = breaks.Select(Clean).ToArray();
            return new ClassifyResult
            {
                Breaks = cleaned,
                Labels = labels,
                MethodUsed = method,
                Skewness = Math.Round(skewness, 6),
                Capped = capped,
            };
        }

        private static double[] SampleSorted(double[] sorted, int limit = 1200)
        {
            if (sorted.Length <= limit)
                return sorted;
            double step = (sorted.Length - 1) / (double)(limit - 1);
            var result = new double[limit];
            for (int i = 0; i < limit; i++)
                result[i] = sorted[(int)Math.Round(i * step)];
            return result;
        }

        private static double Quantile(double[] sortedValues, double q)
        {
            if (sortedValues.Length == 0)
                throw new CartographyRulesException("quantile of empty data");
            if (q <= 0) return sortedValues[0];
            if (q >= 1) return sortedValues[sortedValues.Length - 1];
            double position = (sortedValues.Length - 1) * q;
            int low = (int)Math.Floor(position);
            int high = (int)Math.Ceiling(position);
            double fraction = position - low;
            return sortedValues[low] * (1.0 - fraction) + sortedValues[high] * fraction;
        }

        private static double Skewness(double[] values)
        {
            int count = values.Length;
            if (count < 2) return 0.0;
            double mean = values.Sum() / count;
            double second = values.Sum(v => (v - mean) * (v - mean)) / count;
            if (second <= 0.0) return 0.0;
            double deviation = Math.Sqrt(second);
            double third = 0.0;
            foreach (var v in values)
            {
                double z = (v - mean) / deviation;
                third += z * z * z;
            }
            return third / count;
        }

        private static double Clean(double value)
        {
            if (Math.Abs(value) < Tiny) return 0.0;
            if (Math.Abs(value - Math.Round(value)) < Math.Max(Tiny, 1e-12 * Math.Abs(value)))
                return Math.Round(value);
            return Math.Round(value, 12);
        }

        private static double NiceStep(double value)
        {
            if (!double.IsFinite(value) || value <= 0) return 1.0;
            int exponent = (int)Math.Floor(Math.Log10(value));
            double baseValue = Math.Pow(10.0, exponent);
            double tolerance = 1e-9 * Math.Max(baseValue, Math.Abs(value));
            foreach (var multiple in NiceSteps)
            {
                if (multiple * baseValue >= value - tolerance)
                    return Clean(multiple * baseValue);
            }
            return Clean(10.0 * baseValue);
        }

        private static double NiceCeil(double value)
        {
            if (!double.IsFinite(value) || value <= 0) return 0.0;
            int exponent = (int)Math.Floor(Math.Log10(value));
            double baseValue = Math.Pow(10.0, exponent);
            double tolerance = 1e-9 * Math.Max(baseValue, Math.Abs(value));
            foreach (var multiple in NiceSteps)
            {
                if (multiple * baseValue >= value - tolerance)
                    return Clean(multiple * baseValue);
            }
            return Clean(10.0 * baseValue);
        }

        private static double NiceFloor(double value)
        {
            if (!double.IsFinite(value) || value <= 0) return 0.0;
            int exponent = (int)Math.Floor(Math.Log10(value));
            double baseValue = Math.Pow(10.0, exponent);
            double tolerance = 1e-9 * Math.Max(baseValue, Math.Abs(value));
            for (int i = NiceSteps.Length - 1; i >= 0; i--)
            {
                double multiple = NiceSteps[i];
                if (multiple * baseValue <= value + tolerance)
                    return Clean(multiple * baseValue);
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
            foreach (var value in values)
            {
                if (!double.IsFinite(value) || Math.Abs(value) < Tiny)
                    continue;
                bool matched = false;
                for (int place = 0; place <= 6; place++)
                {
                    if (Math.Abs(value - Math.Round(value, place)) <= Math.Max(Tiny, 1e-9 * Math.Abs(value)))
                    {
                        decimals = Math.Max(decimals, place);
                        matched = true;
                        break;
                    }
                }
                if (!matched)
                    decimals = Math.Max(decimals, 4);
            }
            return decimals;
        }

        private static string FormatNumber(double value, int decimals)
        {
            value = Math.Abs(value) < Tiny ? 0.0 : value;
            string sign = value < 0 ? "-" : string.Empty;
            string text = Math.Abs(value).ToString("N" + decimals.ToString(CultureInfo.InvariantCulture),
                CultureInfo.InvariantCulture);
            if (text.Contains('.'))
                text = text.TrimEnd('0').TrimEnd('.');
            return sign + text.Replace(",", " ");
        }

        private static string[] BuildLabels(double[] breaks, bool capped, int? decimals, bool openLow)
        {
            int classes = breaks.Length - 1;
            bool useOpenLow = openLow && classes >= 2
                              && breaks[0] >= 0 && 0 < breaks[1]
                              && breaks[0] < breaks[1] * 0.25;
            int dec;
            if (decimals.HasValue)
            {
                dec = decimals.Value;
            }
            else
            {
                int start = useOpenLow ? 1 : 0;
                int end = (capped && classes >= 2) ? breaks.Length - 1 : breaks.Length;
                IEnumerable<double> shown;
                if (end > start)
                    shown = breaks.Skip(start).Take(end - start);
                else
                    shown = breaks;
                dec = DecimalPlaces(shown);
            }
            string Fmt(double v) => FormatNumber(v, dec);
            var labels = new List<string>(classes);
            for (int index = 0; index < classes; index++)
            {
                double lower = breaks[index];
                double upper = breaks[index + 1];
                if (capped && index == classes - 1)
                {
                    labels.Add("> " + Fmt(breaks[breaks.Length - 2]));
                }
                else if (index == 0 && (lower <= 0 && 0 < upper || useOpenLow))
                {
                    labels.Add("< " + Fmt(upper));
                }
                else
                {
                    string separator = (lower < 0 || upper < 0) ? " " + Dash + " " : Dash;
                    labels.Add(Fmt(lower) + separator + Fmt(upper));
                }
            }
            return labels.ToArray();
        }

        // Jenks natural breaks (Fisher's dynamic programme)
        private static double[] JenksUpper(double[] values, int classes)
        {
            var data = (double[])values.Clone();
            Array.Sort(data);
            var sample = SampleSorted(data);
            if (sample.Length > 1200)
            {
                double step = (sample.Length - 1) / 1199.0;
                var resampled = new double[1200];
                for (int i = 0; i < 1200; i++)
                    resampled[i] = sample[(int)Math.Round(i * step)];
                sample = resampled;
            }
            int n = sample.Length;
            int unique = sample.Distinct().Count();
            int k = Math.Max(1, Math.Min(classes, unique));
            if (k <= 1)
                return new[] { sample[n - 1] };

            var lower = new int[n + 1, k + 1];
            var cost = new double[n + 1, k + 1];
            for (int j = 1; j <= k; j++)
            {
                lower[1, j] = 1;
                for (int i = 2; i <= n; i++)
                    cost[i, j] = double.PositiveInfinity;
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
                            double candidate = variance + cost[previous, j - 1];
                            if (cost[length, j] >= candidate)
                            {
                                lower[length, j] = index;
                                cost[length, j] = candidate;
                            }
                        }
                    }
                }
                lower[length, 1] = 1;
                cost[length, 1] = variance;
            }

            var bounds = new double[k];
            bounds[k - 1] = sample[n - 1];
            int idx = n;
            for (int j = k; j >= 2; j--)
            {
                int cut = lower[idx, j] - 2;
                bounds[j - 2] = sample[cut];
                idx = lower[idx, j] - 1;
            }
            return bounds;
        }

        private static ClassifyResult JenksResult(double[] values, double lower, double upper,
            int classes, double skewness)
        {
            if (classes <= 1)
                return SingleResult(lower, upper, "jenks", skewness);
            double span = upper - lower;
            int decimals = SpanDecimals(span);
            double step = Math.Pow(10.0, -decimals);
            double start = Clean(Math.Floor(lower / step) * step);
            var rawUpper = JenksUpper(values, classes);
            var raw = rawUpper.Select(v => Clean(Math.Round(v, decimals))).ToArray();
            var bounds = new List<double>();
            for (int index = 0; index < raw.Length; index++)
            {
                double value = raw[index];
                double floor = bounds.Count == 0 ? start : bounds[bounds.Count - 1];
                if (value <= floor)
                {
                    if (index == 0 && raw.Length > 1)
                        value = Clean(Math.Round(start + (raw[1] - start) / 2.0, decimals));
                    if (value <= floor)
                        value = Clean(floor + step);
                }
                bounds.Add(value);
            }
            if (bounds[bounds.Count - 1] < upper)
            {
                double target = Clean(Math.Ceiling(upper / step - 1e-9) * step);
                if (bounds.Count > 1 && target <= bounds[bounds.Count - 2])
                    target = Clean(bounds[bounds.Count - 2] + step);
                bounds[bounds.Count - 1] = target;
            }
            var breaks = new List<double> { start };
            breaks.AddRange(bounds);
            return BuildResult(breaks.ToArray(), "jenks", skewness, false, decimals);
        }

        private static ClassifyResult NiceResult(double lower, double upper, int classes, double skewness)
        {
            if (classes <= 1)
                return SingleResult(lower, upper, "nice", skewness);
            double span = upper - lower;
            double step = NiceStep(span / classes);
            if (step <= 0)
                step = span / classes;
            double start = Clean(Math.Floor(lower / step) * step);
            var bounds = new List<double>();
            for (int index = 1; index <= classes; index++)
            {
                double value = Clean(start + index * step);
                if (bounds.Count > 0 && value <= bounds[bounds.Count - 1])
                    value = Clean(bounds[bounds.Count - 1] + step);
                bounds.Add(value);
            }
            if (bounds[bounds.Count - 1] < upper)
            {
                double target = Clean(Math.Ceiling(upper / step - 1e-9) * step);
                if (bounds.Count > 1 && target <= bounds[bounds.Count - 2])
                    target = Clean(bounds[bounds.Count - 2] + step);
                bounds[bounds.Count - 1] = target;
            }
            int decimals = DecimalPlaces(new[] { start, step });
            var breaks = new List<double> { start };
            breaks.AddRange(bounds);
            return BuildResult(breaks.ToArray(), "nice", skewness, false, decimals);
        }

        private static double LogAnchor(double[] values, double lower, double upper)
        {
            double anchor = 0.0;
            foreach (var q in new[] { 0.05, 0.10, 0.25, 0.50, 0.75, 0.90, 0.99 })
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
                foreach (var value in values)
                {
                    if (value > lower)
                    {
                        positive = value;
                        break;
                    }
                }
                anchor = positive;
            }
            if (anchor >= upper * 0.75)
                anchor = Math.Max(lower, NiceCeil(upper / 100.0));
            if (upper > 0)
                anchor = Math.Max(anchor, upper * 1e-9);
            return Math.Min(Math.Max(anchor, lower), upper);
        }

        private static List<double> LadderCandidates(double[] values, double lower, double upper, double anchor)
        {
            var sorted = new List<double>();
            if (upper <= anchor)
                return sorted;
            int lowExponent = anchor > 0
                ? (int)Math.Floor(Math.Log10(anchor))
                : (int)Math.Floor(Math.Log10(upper));
            int highExponent = (int)Math.Floor(Math.Log10(upper));
            var set = new HashSet<double>();
            for (int exponent = highExponent; exponent >= lowExponent; exponent--)
            {
                double baseValue = Math.Pow(10.0, exponent);
                foreach (var multiple in new[] { 1.0, 2.0, 2.5, 5.0 })
                {
                    double value = Clean(multiple * baseValue);
                    if (lower < value && value >= anchor && value < upper)
                        set.Add(value);
                }
            }
            sorted = set.ToList();
            sorted.Sort();
            return sorted;
        }

        private static List<double> LadderThresholds(double[] values, double lower, double upper, int count)
        {
            if (count <= 0 || upper <= lower)
                return new List<double>();
            double anchor = LogAnchor(values, lower, upper);
            var candidates = LadderCandidates(values, lower, upper, anchor);
            if (candidates.Count == 0)
                return new List<double>();
            List<double> chosen;
            if (candidates.Count > count)
            {
                if (count == 1)
                {
                    chosen = new List<double> { candidates[candidates.Count / 2] };
                }
                else
                {
                    var indices = new HashSet<int>();
                    for (int i = 0; i < count; i++)
                    {
                        double pos = i * (candidates.Count - 1) / (double)(count - 1);
                        indices.Add((int)Math.Round(pos));
                    }
                    var ordered = indices.ToList();
                    ordered.Sort();
                    chosen = ordered.Select(i => candidates[i]).ToList();
                }
            }
            else
            {
                chosen = new List<double>(candidates);
            }
            return chosen.Take(count).Select(Clean).ToList();
        }

        private static (double cap, bool capped) ChooseCap(double[] values, double lower, double upper, int classes)
        {
            if (classes < 2 || upper <= 0 || lower >= upper)
                return (upper, false);
            double minimum = NiceFloor(lower + (upper - lower) / 1000.0);
            foreach (var q in new[] { 0.995, 0.99, 0.975, 0.95, 0.90, 0.75 })
            {
                double value = Quantile(values, q);
                if (value <= lower) continue;
                double cap = Math.Max(NiceCeil(value), minimum);
                if (lower < cap && cap <= upper * 0.75)
                    return (cap, true);
            }
            double fallback = Math.Max(NiceCeil(upper / 10.0), minimum);
            if (lower < fallback && fallback <= upper * 0.75)
                return (fallback, true);
            return (upper, false);
        }

        private static ClassifyResult LogResult(double[] values, double lower, double upper,
            int classes, double skewness)
        {
            if (lower < 0)
                throw new CartographyRulesException("method=\"log\" requires non-negative values");
            if (classes <= 1)
                return SingleResult(lower, upper, "log_ladder", skewness);
            var (cap, capped) = ChooseCap(values, lower, upper, classes);
            int internalCount = capped ? classes - 2 : classes - 1;
            var internals = LadderThresholds(values, lower, capped ? cap : upper, internalCount);
            var uppersList = new List<double>(internals);
            if (capped) uppersList.Add(cap);
            uppersList.Add(upper);
            var uppers = uppersList
                .Where(v => lower < v && v <= upper)
                .Select(Clean)
                .Distinct()
                .OrderBy(v => v)
                .ToList();
            string method = capped ? "log_ladder_capped" : "log_ladder";
            var breaks = new List<double> { lower };
            breaks.AddRange(uppers);
            return BuildResult(breaks.ToArray(), method, skewness, capped, null, true);
        }

        private static bool CrossesZero(double lower, double upper)
        {
            return lower < 0 && 0 < upper;
        }

        private static ClassifyResult ZeroCenteredResult(double[] values, double lower, double upper,
            int classes, double skewness)
        {
            if (classes <= 1)
                return SingleResult(lower, upper, "zero_centered", skewness);
            double amplitude = Math.Max(Math.Abs(lower), Math.Abs(upper));
            double raw = 2.0 * amplitude / classes;
            double step = NiceStep(raw);
            if (step <= 0)
                step = raw > 0 ? raw : Math.Max(amplitude, 1.0);
            int negativeIndex = (int)Math.Floor(lower / step);
            int positiveIndex = (int)Math.Ceiling(upper / step);
            while (positiveIndex - negativeIndex > classes * 2)
            {
                double bigger = NiceStep(step * 1.01);
                if (bigger <= step) step *= 2.0;
                else step = bigger;
                negativeIndex = (int)Math.Floor(lower / step);
                positiveIndex = (int)Math.Ceiling(upper / step);
            }
            var rawBreaks = new List<double>();
            for (int index = negativeIndex; index <= positiveIndex; index++)
                rawBreaks.Add(Clean(index * step));
            var breaks = new List<double>();
            for (int i = 0; i < rawBreaks.Count; i++)
            {
                if (i == 0 || rawBreaks[i] > rawBreaks[i - 1])
                    breaks.Add(rawBreaks[i]);
            }
            if (breaks[0] > lower)
                breaks.Insert(0, Clean(breaks[0] - step));
            if (breaks[breaks.Count - 1] < upper)
                breaks.Add(Clean(breaks[breaks.Count - 1] + step));
            if (!breaks.Contains(0.0))
            {
                breaks.Add(0.0);
                breaks = breaks.Distinct().OrderBy(v => v).ToList();
            }
            return BuildResult(breaks.ToArray(), "zero_centered", skewness, false);
        }

        private static bool IsExtremeRight(double[] values, double lower, double upper, double skewness)
        {
            if (lower < 0 || upper <= 0)
                return false;
            double p99 = Quantile(values, 0.99);
            double ratio = upper != 0.0 ? p99 / upper : 1.0;
            double mean = values.Sum() / values.Length;
            double median = Quantile(values, 0.5);
            double medianRatio = mean > 0 ? median / mean : 1.0;
            return ((ratio <= 0.35 && (skewness >= 2.5 || medianRatio <= 0.5))
                    || ratio <= 0.05
                    || (medianRatio <= 0.1 && skewness >= 1.0));
        }
    }
}

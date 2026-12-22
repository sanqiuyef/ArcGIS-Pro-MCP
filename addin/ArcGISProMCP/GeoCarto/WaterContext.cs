using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ArcGISProMCP.GeoCarto
{
    /// <summary>
    /// Pure C# port of geocarto_pro/water_context.py. Quantifies ocean/lake coverage in a
    /// WGS84 bounding box using the embedded simplified index and recommends a basemap stack.
    /// The raster land-cover branch requires GDAL in Python; without GDAL the raster water
    /// fraction falls back to 0.0 exactly like the Python implementation when osgeo.gdal
    /// is not importable.
    /// </summary>
    internal static class WaterContext
    {
        private const string IndexAssetName = "china-water-context.json";

        private const string WorldOceanBaseUrl =
            "https://services.arcgisonline.com/arcgis/rest/services/Ocean/World_Ocean_Base/MapServer";
        private const string WorldHillshadeUrl =
            "https://services.arcgisonline.com/arcgis/rest/services/Elevation/World_Hillshade/MapServer";
        private const string WorldTopoUrl =
            "https://services.arcgisonline.com/arcgis/rest/services/World_Topo_Map/MapServer";

        private const double OceanThreshold = 0.015;
        private const double InlandWaterThreshold = 0.05;

        public static JsonObject AnalyzeWaterContext(
            double[] bboxWgs84,
            string rasterPath = null,
            string landcoverSystem = null,
            int gridSize = 64)
        {
            double[] bbox = ValidateBbox(bboxWgs84);
            if (gridSize < 16)
                throw new ArgumentException("grid_size must be an integer >= 16", nameof(gridSize));

            JsonObject doc = LoadWaterIndex();

            double[] coverage = new[] { 70.0, 14.0, 140.0, 56.0 };
            if (doc["coverage_bbox"] is JsonArray coverageArray
                && TryReadNumberArray(coverageArray, 4, out double[] parsedCoverage))
            {
                coverage = parsedCoverage;
            }

            double bboxArea = (bbox[2] - bbox[0]) * (bbox[3] - bbox[1]);
            bool inCoverage = BboxIntersectionArea(bbox, coverage) > 0.0;

            double landRatio;
            double oceanRatio;
            if (inCoverage)
            {
                bool[,] landMask = RasterizeRings(doc["land_rings"] as JsonArray, bbox, gridSize);
                landRatio = CountTrue(landMask) / ((double)gridSize * gridSize);
                oceanRatio = Math.Max(0.0, Math.Min(1.0, 1.0 - landRatio));
            }
            else
            {
                landRatio = 1.0;
                oceanRatio = 0.0;
            }

            var seaHits = new List<SeaHit>();
            if (oceanRatio >= OceanThreshold && doc["seas"] is JsonArray seas)
            {
                foreach (JsonNode seaNode in seas)
                {
                    if (seaNode is not JsonObject sea)
                        continue;
                    if (!TryReadBbox(sea["bbox"], out double[] seaBbox))
                        continue;
                    double area = BboxIntersectionArea(bbox, seaBbox);
                    if (area > 0.0)
                    {
                        seaHits.Add(new SeaHit(
                            area,
                            ReadString(sea["name_zh"]),
                            ReadString(sea["name_en"])));
                    }
                }
            }

            List<SeaHit> orderedSeaHits = seaHits.OrderByDescending(hit => hit.Area).ToList();
            List<string> seaNames = orderedSeaHits
                .Where(hit => !string.IsNullOrEmpty(hit.NameZh))
                .Select(hit => hit.NameZh)
                .ToList();
            List<string> seaNamesEn = orderedSeaHits
                .Where(hit => !string.IsNullOrEmpty(hit.NameEn))
                .Select(hit => hit.NameEn)
                .ToList();

            double lakeArea = 0.0;
            var lakeNames = new List<string>();
            if (doc["major_lakes"] is JsonArray lakes)
            {
                foreach (JsonNode lakeNode in lakes)
                {
                    if (lakeNode is not JsonObject lake)
                        continue;
                    if (!TryReadBbox(lake["bbox"], out double[] lakeBbox))
                        continue;
                    double area = BboxIntersectionArea(bbox, lakeBbox);
                    if (area > 0.0)
                    {
                        lakeArea += area;
                        lakeNames.Add(ReadString(lake["name_zh"]));
                    }
                }
            }

            double lakeRatio = bboxArea > 0.0 ? Math.Min(1.0, lakeArea / bboxArea) : 0.0;
            double rasterRatio = RasterWaterRatio(rasterPath, landcoverSystem);
            double inlandWaterRatio = Math.Round(Math.Max(lakeRatio, rasterRatio), 4);

            string sceneType;
            bool isCoastal;
            string summary;
            if (oceanRatio >= OceanThreshold)
            {
                sceneType = "coastal_ocean";
                isCoastal = true;
                string seaText = seaNames.Count > 0
                    ? string.Format(
                        CultureInfo.InvariantCulture,
                        "（邻近{0}）",
                        string.Join("、", seaNames.Take(2)))
                    : string.Empty;
                summary = string.Format(
                    CultureInfo.InvariantCulture,
                    "检测到沿海/海域占视口 {0:F1}%{1}，自动切换海陆双层浮雕底图（World Ocean Base + Hillshade）。",
                    oceanRatio * 100.0,
                    seaText);
            }
            else if (inlandWaterRatio >= InlandWaterThreshold)
            {
                sceneType = "inland_water_rich";
                isCoastal = false;
                string lakeText = lakeNames.Count > 0
                    ? string.Format(
                        CultureInfo.InvariantCulture,
                        "（含{0}）",
                        string.Join("、", lakeNames.Take(2)))
                    : string.Empty;
                summary = string.Format(
                    CultureInfo.InvariantCulture,
                    "检测到大型内陆水体占 {0:F1}%{1}，自动启用水系凸显 + 山体阴影底图栈。",
                    inlandWaterRatio * 100.0,
                    lakeText);
            }
            else
            {
                sceneType = "inland_terrestrial";
                isCoastal = false;
                summary = string.Format(
                    CultureInfo.InvariantCulture,
                    "判定为内陆陆地场景（海域占比 {0:F1}%），自动使用清爽浅灰山体阴影底图。",
                    oceanRatio * 100.0);
            }

            JsonArray basemaps = RecommendBasemaps(sceneType);
            var legendExcludeLayers = new JsonArray();
            foreach (JsonNode basemapNode in basemaps)
            {
                if (basemapNode is JsonObject basemap)
                    legendExcludeLayers.Add(JsonValue.Create(ReadString(basemap["name"])));
            }

            var result = new JsonObject
            {
                ["bbox_wgs84"] = ToJsonArray(bbox),
                ["in_coverage"] = JsonValue.Create(inCoverage),
                ["scene_type"] = JsonValue.Create(sceneType),
                ["is_coastal"] = JsonValue.Create(isCoastal),
                ["ocean_ratio"] = JsonValue.Create(Math.Round(oceanRatio, 4)),
                ["land_ratio"] = JsonValue.Create(Math.Round(landRatio, 4)),
                ["inland_water_ratio"] = JsonValue.Create(inlandWaterRatio),
                ["sea_names"] = ToJsonArray(seaNames),
                ["sea_names_en"] = ToJsonArray(seaNamesEn),
                ["lake_names"] = ToJsonArray(lakeNames),
                ["recommended_basemaps"] = basemaps,
                ["legend_exclude_layers"] = legendExcludeLayers,
                ["summary"] = JsonValue.Create(summary),
            };
            return result;
        }

        private static JsonObject LoadWaterIndex()
        {
            JsonObject doc;
            try
            {
                doc = GeoCartoAssets.LoadObject(IndexAssetName);
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is JsonException)
            {
                throw new InvalidOperationException(
                    "water context index could not be loaded: " + ex.Message, ex);
            }

            if (doc["land_rings"] is not JsonArray)
            {
                throw new InvalidOperationException(
                    "water context index must be a JSON object with land_rings");
            }
            return doc;
        }

        private static double[] ValidateBbox(double[] bbox)
        {
            if (bbox == null || bbox.Length != 4 || bbox.Any(v => !double.IsFinite(v)))
            {
                throw new ArgumentException(
                    "bbox_wgs84 must be four finite numbers [min_lon, min_lat, max_lon, max_lat]",
                    nameof(bbox));
            }

            double minLon = bbox[0];
            double minLat = bbox[1];
            double maxLon = bbox[2];
            double maxLat = bbox[3];
            if (!(-180.0 <= minLon && minLon < maxLon && maxLon <= 180.0
                  && -90.0 <= minLat && minLat < maxLat && maxLat <= 90.0))
            {
                throw new ArgumentException(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "bbox_wgs84 must be ordered inside lon -180..180, lat -90..90, got [{0}, {1}, {2}, {3}]",
                        minLon, minLat, maxLon, maxLat),
                    nameof(bbox));
            }

            return new[] { minLon, minLat, maxLon, maxLat };
        }

        private static double BboxIntersectionArea(double[] a, double[] b)
        {
            double ix0 = Math.Max(a[0], b[0]);
            double iy0 = Math.Max(a[1], b[1]);
            double ix1 = Math.Min(a[2], b[2]);
            double iy1 = Math.Min(a[3], b[3]);
            if (ix1 <= ix0 || iy1 <= iy0)
                return 0.0;
            return (ix1 - ix0) * (iy1 - iy0);
        }

        private static bool[,] RasterizeRings(JsonArray rings, double[] bbox, int gridSize)
        {
            double minLon = bbox[0];
            double minLat = bbox[1];
            double maxLon = bbox[2];
            double maxLat = bbox[3];

            var xs = new double[gridSize];
            var ys = new double[gridSize];
            double stepX = (maxLon - minLon) / gridSize;
            double stepY = (maxLat - minLat) / gridSize;
            for (int i = 0; i < gridSize; i++)
            {
                xs[i] = minLon + stepX * i + stepX / 2.0;
                ys[i] = minLat + stepY * i + stepY / 2.0;
            }

            var mask = new bool[gridSize, gridSize];
            if (rings == null)
                return mask;

            foreach (JsonNode ringNode in rings)
            {
                if (ringNode is not JsonArray ring || ring.Count < 4)
                    continue;

                int pointCount = ring.Count;
                var rx = new double[pointCount];
                var ry = new double[pointCount];
                bool validRing = true;
                for (int i = 0; i < pointCount; i++)
                {
                    if (ring[i] is not JsonArray point || point.Count < 2
                        || !TryGetNumber(point[0], out rx[i])
                        || !TryGetNumber(point[1], out ry[i]))
                    {
                        validRing = false;
                        break;
                    }
                }
                if (!validRing)
                    continue;

                double rxMin = rx[0], rxMax = rx[0];
                double ryMin = ry[0], ryMax = ry[0];
                for (int i = 1; i < pointCount; i++)
                {
                    if (rx[i] < rxMin) rxMin = rx[i];
                    if (rx[i] > rxMax) rxMax = rx[i];
                    if (ry[i] < ryMin) ryMin = ry[i];
                    if (ry[i] > ryMax) ryMax = ry[i];
                }
                if (rxMax < minLon || rxMin > maxLon || ryMax < minLat || ryMin > maxLat)
                    continue;

                var crossings = new List<double>(pointCount);
                for (int row = 0; row < gridSize; row++)
                {
                    double y = ys[row];
                    crossings.Clear();
                    for (int edge = 0; edge < pointCount - 1; edge++)
                    {
                        double y0 = ry[edge];
                        double y1 = ry[edge + 1];
                        bool straddles = (y0 <= y && y1 > y) || (y1 <= y && y0 > y);
                        if (!straddles)
                            continue;
                        double x0 = rx[edge];
                        double x1 = rx[edge + 1];
                        crossings.Add(x0 + (y - y0) * (x1 - x0) / (y1 - y0));
                    }
                    if (crossings.Count < 2)
                        continue;

                    crossings.Sort();
                    for (int col = 0; col < gridSize; col++)
                    {
                        int count = UpperBound(crossings, xs[col]);
                        if ((count & 1) == 1)
                            mask[row, col] = true;
                    }
                }
            }

            return mask;
        }

        private static int UpperBound(List<double> sorted, double value)
        {
            int lo = 0;
            int hi = sorted.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (sorted[mid] <= value)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            return lo;
        }

        private static int CountTrue(bool[,] mask)
        {
            int count = 0;
            int rows = mask.GetLength(0);
            int cols = mask.GetLength(1);
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    if (mask[r, c])
                        count++;
                }
            }
            return count;
        }

        private static double RasterWaterRatio(string rasterPath, string landcoverSystem)
        {
            if (string.IsNullOrEmpty(rasterPath) || string.IsNullOrEmpty(landcoverSystem))
                return 0.0;
            if (!File.Exists(rasterPath))
                return 0.0;

            // The Python implementation measures the water-class share with osgeo.gdal. This
            // pure-C# port has no GDAL/raster reader and mirrors Python's "GDAL unavailable"
            // branch by returning 0.0; lake/ocean coverage is still computed from the index.
            return 0.0;
        }

        private static JsonArray RecommendBasemaps(string sceneType)
        {
            var arr = new JsonArray();
            if (sceneType == "coastal_ocean")
            {
                arr.Add(Basemap("World Ocean Base", "ocean_bathymetry", WorldOceanBaseUrl, 0.0, "normal"));
                arr.Add(Basemap("World Hillshade", "land_relief", WorldHillshadeUrl, 48.0, "multiply"));
                return arr;
            }
            if (sceneType == "inland_water_rich")
            {
                arr.Add(Basemap("World Topographic Map", "inland_hydro", WorldTopoUrl, 28.0, "normal"));
                arr.Add(Basemap("World Hillshade", "land_relief", WorldHillshadeUrl, 35.0, "multiply"));
                return arr;
            }
            arr.Add(Basemap("World Hillshade", "land_relief", WorldHillshadeUrl, 15.0, "normal"));
            return arr;
        }

        private static JsonObject Basemap(
            string name,
            string role,
            string url,
            double transparency,
            string blendMode)
        {
            return new JsonObject
            {
                ["name"] = JsonValue.Create(name),
                ["role"] = JsonValue.Create(role),
                ["url"] = JsonValue.Create(url),
                ["transparency"] = JsonValue.Create(transparency),
                ["blend_mode"] = JsonValue.Create(blendMode),
            };
        }

        private static bool TryReadBbox(JsonNode node, out double[] bbox)
        {
            if (node is JsonArray arr && TryReadNumberArray(arr, 4, out bbox))
                return true;
            bbox = null;
            return false;
        }

        private static bool TryReadNumberArray(JsonArray arr, int length, out double[] values)
        {
            values = null;
            if (arr == null || arr.Count != length)
                return false;
            var parsed = new double[length];
            for (int i = 0; i < length; i++)
            {
                if (!TryGetNumber(arr[i], out parsed[i]))
                    return false;
            }
            values = parsed;
            return true;
        }

        private static bool TryGetNumber(JsonNode node, out double value)
        {
            value = 0.0;
            if (node is JsonValue jsonValue)
            {
                if (jsonValue.TryGetValue<double>(out value))
                    return double.IsFinite(value);
                if (jsonValue.TryGetValue<long>(out long longValue))
                {
                    value = longValue;
                    return true;
                }
                if (jsonValue.TryGetValue<int>(out int intValue))
                {
                    value = intValue;
                    return true;
                }
                if (jsonValue.TryGetValue<decimal>(out decimal decimalValue))
                {
                    value = (double)decimalValue;
                    return double.IsFinite(value);
                }
            }
            return false;
        }

        private static string ReadString(JsonNode node)
        {
            if (node is JsonValue value && value.TryGetValue<string>(out string text))
                return text;
            return string.Empty;
        }

        private static JsonArray ToJsonArray(IEnumerable<double> values)
        {
            var arr = new JsonArray();
            foreach (double value in values)
                arr.Add(JsonValue.Create(value));
            return arr;
        }

        private static JsonArray ToJsonArray(IEnumerable<string> values)
        {
            var arr = new JsonArray();
            foreach (string value in values)
                arr.Add(JsonValue.Create(value));
            return arr;
        }

        private readonly struct SeaHit
        {
            public SeaHit(double area, string nameZh, string nameEn)
            {
                Area = area;
                NameZh = nameZh;
                NameEn = nameEn;
            }

            public double Area { get; }
            public string NameZh { get; }
            public string NameEn { get; }
        }
    }
}

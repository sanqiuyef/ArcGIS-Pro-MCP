using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ArcGISProMCP.GeoCarto
{
    /// <summary>
    /// Pure C# port of the offline/file-system helpers of geocarto_pro/cloud_data_engine.py:
    /// cache_stats(), discover_local_data_sources() and load_custom_cog_catalog().
    /// No network, STAC, GDAL or Python runtime is used.
    /// </summary>
    internal static class CloudDataEngine
    {
        private const string CacheTifSuffix = ".tif";
        private const string CacheMetaSuffix = ".meta.json";
        private const double Mb = 1024.0 * 1024.0;

        private static readonly Regex YearRe = new Regex(
            @"(?<!\d)(19\d{2}|20\d{2})(?!\d)",
            RegexOptions.CultureInvariant);

        private static readonly string[] AdminTokens =
        {
            "省", "市", "县", "区划", "国界", "十段线",
            "admin", "boundary", "province", "city", "county",
        };

        private static readonly string[] DemTokens =
        {
            "dem", "srtm", "aster", "cop_dem", "高程", "地形",
        };

        private static readonly string[] LandcoverTokens =
        {
            "clcd", "cnlucc", "lulc", "worldcover", "landcover", "土地利用",
        };

        private static readonly string[] PopulationTokens =
        {
            "ppp", "worldpop", "pop", "人口",
        };

        private static readonly string[] BucketOrder =
        {
            "dem", "landcover", "population", "admin", "other",
        };

        /// <summary>
        /// Snapshot of a cache directory: file_count, total_bytes/total_mb, budget use.
        /// The Python engine tracks hits/misses on its instance; this static port has no
        /// engine instance, so hits/misses/hit_rate are reported as 0.
        /// </summary>
        public static JsonObject CacheStats(string cacheDir, double maxCacheMb = 1024)
        {
            if (cacheDir == null)
                throw new ArgumentException(
                    "cache_dir must be a non-empty directory path", nameof(cacheDir));
            if (!double.IsFinite(maxCacheMb) || maxCacheMb <= 0)
                throw new ArgumentException(
                    "max_cache_mb must be a positive number", nameof(maxCacheMb));

            List<string> files = CacheFiles(cacheDir);
            long totalBytes = 0;
            foreach (string file in files)
            {
                try
                {
                    totalBytes += new FileInfo(file).Length;
                }
                catch (FileNotFoundException)
                {
                    // File vanished between enumeration and stat; ignore like a missing entry.
                }
            }

            int fileCount = files.Count;
            double budget = maxCacheMb * Mb;
            double totalMb = Math.Round(totalBytes / Mb, 3);
            double usageRatio = budget > 0.0 ? Math.Round(totalBytes / budget, 4) : 0.0;

            return new JsonObject
            {
                ["file_count"] = JsonValue.Create(fileCount),
                ["total_bytes"] = JsonValue.Create(totalBytes),
                ["total_mb"] = JsonValue.Create(totalMb),
                ["hits"] = JsonValue.Create(0),
                ["misses"] = JsonValue.Create(0),
                ["hit_rate"] = JsonValue.Create(0.0),
                ["max_cache_mb"] = JsonValue.Create(maxCacheMb),
                ["usage_ratio"] = JsonValue.Create(usageRatio),
            };
        }

        /// <summary>
        /// Scan a local data directory for offline GIS datasets and classify
        /// .tif/.tiff/.shp files into dem/landcover/population/admin/other buckets.
        /// </summary>
        public static JsonNode DiscoverLocalDataSources(string root)
        {
            if (root == null || !Directory.Exists(root))
            {
                throw new ArgumentException(
                    "data_root is not an existing directory: " + (root ?? string.Empty),
                    nameof(root));
            }

            string rootPath = Path.GetFullPath(root);

            var paths = new List<string>();
            foreach (string path in Directory.EnumerateFiles(rootPath, "*", SearchOption.AllDirectories))
            {
                string suffix = Path.GetExtension(path).ToLowerInvariant();
                if (suffix == ".tif" || suffix == ".tiff" || suffix == ".shp")
                    paths.Add(path);
            }
            paths.Sort(StringComparer.OrdinalIgnoreCase);

            var buckets = new Dictionary<string, List<JsonObject>>(StringComparer.Ordinal);
            foreach (string name in BucketOrder)
                buckets[name] = new List<JsonObject>();

            foreach (string path in paths)
            {
                string suffix = Path.GetExtension(path).ToLowerInvariant();
                string relative = Path.GetRelativePath(rootPath, path).ToLowerInvariant();
                string stem = Path.GetFileNameWithoutExtension(path);
                MatchCollection matches = YearRe.Matches(stem);
                int? year = null;
                if (matches.Count > 0)
                {
                    year = int.Parse(
                        matches[matches.Count - 1].Groups[1].Value,
                        NumberStyles.None,
                        CultureInfo.InvariantCulture);
                }

                var entry = new JsonObject
                {
                    ["path"] = JsonValue.Create(path),
                    ["name"] = JsonValue.Create(Path.GetFileName(path)),
                    ["size_bytes"] = JsonValue.Create(new FileInfo(path).Length),
                    ["year"] = year.HasValue ? JsonValue.Create(year.Value) : null,
                };

                string bucket;
                if (suffix == ".shp")
                {
                    bucket = ContainsAny(relative, AdminTokens) ? "admin" : "other";
                }
                else if (ContainsAny(relative, DemTokens))
                {
                    bucket = "dem";
                }
                else if (ContainsAny(relative, LandcoverTokens))
                {
                    bucket = "landcover";
                }
                else if (ContainsAny(relative, PopulationTokens))
                {
                    bucket = "population";
                }
                else
                {
                    bucket = "other";
                }
                buckets[bucket].Add(entry);
            }

            var counts = new JsonObject();
            foreach (string name in BucketOrder)
                counts[name] = JsonValue.Create(buckets[name].Count);

            var result = new JsonObject
            {
                ["data_root"] = JsonValue.Create(rootPath),
                ["counts"] = counts,
            };
            foreach (string name in BucketOrder)
            {
                var arr = new JsonArray();
                foreach (JsonObject entry in buckets[name])
                    arr.Add(entry);
                result[name] = arr;
            }
            return result;
        }

        /// <summary>
        /// Load a custom/domestic COG catalog JSON file mapping dataset_kind -> URL(s).
        /// Keys are trimmed and lower-cased, values are preserved as parsed JSON.
        /// </summary>
        public static JsonObject LoadCustomCogCatalog(string source)
        {
            if (source == null)
            {
                throw new ArgumentException(
                    "custom_cog_catalog must be a dict or JSON file path", nameof(source));
            }
            if (!File.Exists(source))
            {
                throw new ArgumentException(
                    "custom_cog_catalog file does not exist: " + source, nameof(source));
            }

            string text = File.ReadAllText(source, Encoding.UTF8);
            JsonNode parsed = JsonNode.Parse(text);
            if (parsed is not JsonObject catalog)
            {
                throw new ArgumentException(
                    "custom_cog_catalog JSON must be an object", nameof(source));
            }

            var result = new JsonObject();
            foreach (KeyValuePair<string, JsonNode> pair in catalog)
            {
                string key = pair.Key.Trim().ToLowerInvariant();
                result[key] = CloneNode(pair.Value);
            }
            return result;
        }

        private static List<string> CacheFiles(string cacheDir)
        {
            var files = new List<string>();
            if (string.IsNullOrEmpty(cacheDir) || !Directory.Exists(cacheDir))
                return files;

            foreach (string path in Directory.EnumerateFiles(cacheDir, "*", SearchOption.TopDirectoryOnly))
            {
                string name = Path.GetFileName(path);
                if (name.StartsWith(".", StringComparison.Ordinal))
                    continue;
                if (!string.Equals(
                        Path.GetExtension(name), CacheTifSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                files.Add(path);
            }

            files.Sort((left, right) =>
                string.CompareOrdinal(Path.GetFileName(left), Path.GetFileName(right)));
            return files;
        }

        private static bool ContainsAny(string text, string[] tokens)
        {
            foreach (string token in tokens)
            {
                if (text.Contains(token, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private static JsonNode CloneNode(JsonNode node)
        {
            return node == null ? null : JsonNode.Parse(node.ToJsonString());
        }
    }
}

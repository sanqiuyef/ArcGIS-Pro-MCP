// Pure C# port of geocarto_pro/admin_boundary_engine.py (main fetch_admin_boundary path).
// No Python, GDAL/OGR or pyproj dependency: GeoJSON + EPSG:4326 works end-to-end offline/online,
// EPSG:4490 (CGCS2000) keeps the Python fallback behaviour (warning, crs_applied=false).
// Shapefile/GeoPackage output, local .shp/.gpkg conversion and projected CRS reprojection are
// intentionally rejected with a clear "limitation" error in this port.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;

namespace ArcGISProMCP.GeoCarto
{
    /// <summary>Base error of the administrative boundary engine.</summary>
    internal class AdminBoundaryException : Exception
    {
        public AdminBoundaryException(string message) : base(message) { }
        public AdminBoundaryException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>A region name is unknown or matches several adcodes; carries the candidate list.</summary>
    internal sealed class RegionResolutionException : AdminBoundaryException
    {
        public IReadOnlyList<string> Candidates { get; }

        public RegionResolutionException(string message, IReadOnlyList<string> candidates)
            : base(message)
        {
            Candidates = candidates ?? Array.Empty<string>();
        }
    }

    internal static class AdminBoundaryEngine
    {
        private const string DATA_VALID_BOUND_URL =
            "https://geo.datav.aliyun.com/areas_v3/bound/{adcode}{suffix}.json";

        // China Albers equal-area conic and ESRI WKID 102012 (Asia LCC) as PROJ4 strings.
        private const string CHINA_ALBERS_PROJ =
            "+proj=aea +lat_1=25 +lat_2=47 +lat_0=0 +lon_0=105 +x_0=0 +y_0=0 +datum=WGS84 +units=m +no_defs";
        private const string ASIA_LCC_PROJ =
            "+proj=lcc +lat_1=15 +lat_2=65 +lat_0=30 +lon_0=95 +x_0=0 +y_0=0 +datum=WGS84 +units=m +no_defs";

        private const string WGS84 = "EPSG:4326";
        private const string CGCS2000 = "EPSG:4490";
        private const string ALBERS_LABEL = "ALBERS_CHINA";
        private const string LCC_LABEL = "ESRI:102012";

        private const string NAME_INDEX_FILENAME = "_name_index.json";
        private const int CACHE_VERSION = 1;
        private const double HTTP_TIMEOUT = 15.0;
        private const int HTTP_MAX_RETRIES = 2;
        private const double HTTP_BACKOFF_SECONDS = 0.4;
        private const string USER_AGENT = "GeoCarto-Pro/0.4 admin-boundary-engine";

        private static readonly string[] OutputFormats = { "geojson", "shapefile", "gpkg" };
        private static readonly string[] SupportedLocalSuffixes = { ".geojson", ".json", ".shp", ".gpkg" };

        private static readonly Dictionary<string, string> FormatAliases =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["geojson"] = "geojson",
                ["json"] = "geojson",
                ["shp"] = "shapefile",
                ["shape"] = "shapefile",
                ["shapefile"] = "shapefile",
                ["esri shapefile"] = "shapefile",
                ["gpkg"] = "gpkg",
                ["geopackage"] = "gpkg",
            };

        private static readonly Dictionary<string, string> OutputSuffixes =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["geojson"] = ".geojson",
                ["shapefile"] = ".shp",
                ["gpkg"] = ".gpkg",
            };

        private static readonly Dictionary<string, string> CrsAliases =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["wgs84"] = WGS84,
                ["wgs 84"] = WGS84,
                ["wgs-84"] = WGS84,
                ["4326"] = WGS84,
                ["epsg:4326"] = WGS84,
                ["cgcs2000"] = CGCS2000,
                ["cgcs 2000"] = CGCS2000,
                ["cgcs-2000"] = CGCS2000,
                ["4490"] = CGCS2000,
                ["epsg:4490"] = CGCS2000,
                ["china_geodetic_2000"] = CGCS2000,
                ["albers"] = ALBERS_LABEL,
                ["albers_china"] = ALBERS_LABEL,
                ["china_albers"] = ALBERS_LABEL,
                ["china albers"] = ALBERS_LABEL,
                ["aea"] = ALBERS_LABEL,
                ["lcc"] = LCC_LABEL,
                ["asia_lcc"] = LCC_LABEL,
                ["asia lcc"] = LCC_LABEL,
                ["102012"] = LCC_LABEL,
                ["epsg:102012"] = LCC_LABEL,
                ["esri:102012"] = LCC_LABEL,
                ["asia_lcc_102012"] = LCC_LABEL,
            };

        private static readonly Regex WhitespaceRegex =
            new Regex(@"\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex SuffixRegex =
            new Regex(@"(特别行政区|维吾尔自治区|壮族自治区|回族自治区|自治区|自治州|地区|盟|省|市|县|区)$",
                RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex AdcodeRegex =
            new Regex(@"^\d{6}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex StemAdcodeRegex =
            new Regex(@"(\d{6})", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex CrsPrefixRegex =
            new Regex(@"^(epsg|esri)[:\s]*(\d{1,6})$",
                RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex CrsSlugRegex =
            new Regex(@"^epsg:(\d+)$",
                RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly JsonSerializerOptions CompactJsonOptions = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false,
        };

        private static readonly JsonSerializerOptions PrettyJsonOptions = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = true,
        };

        private static readonly Dictionary<string, string> AdcodeToName =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> NameToAdcode =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly List<RegionRecord> StaticRegions = new List<RegionRecord>();
        private static readonly List<NameEntry> StaticEntries = new List<NameEntry>();

        static AdminBoundaryEngine()
        {
            BuildRegistry();
        }

        private sealed class RegionRecord
        {
            public string Adcode { get; }
            public string Name { get; }
            public string[] Aliases { get; }

            public RegionRecord(string adcode, string name, string[] aliases)
            {
                Adcode = adcode;
                Name = name;
                Aliases = aliases;
            }
        }

        private sealed class NameEntry
        {
            public string Raw { get; }
            public string Normalized { get; }
            public string Adcode { get; }
            public string Canonical { get; }

            public NameEntry(string raw, string normalized, string adcode, string canonical)
            {
                Raw = raw;
                Normalized = normalized;
                Adcode = adcode;
                Canonical = canonical;
            }
        }

        private sealed class RegionResult
        {
            public string Adcode { get; set; }
            public string Name { get; set; }
            public string Level { get; set; }
            public string MatchedBy { get; set; }
        }

        private sealed class DeliverResult
        {
            public string GeoJsonPath { get; set; }
            public string Target { get; set; }
            public bool CrsApplied { get; set; }
        }

        private readonly struct NameScore : IComparable<NameScore>, IEquatable<NameScore>
        {
            public readonly int Length;
            public readonly int Position;

            public NameScore(int length, int position)
            {
                Length = length;
                Position = position;
            }

            public int CompareTo(NameScore other)
            {
                int byLength = Length.CompareTo(other.Length);
                return byLength != 0 ? byLength : Position.CompareTo(other.Position);
            }

            public bool Equals(NameScore other)
            {
                return Length == other.Length && Position == other.Position;
            }

            public override bool Equals(object obj)
            {
                return obj is NameScore other && Equals(other);
            }

            public override int GetHashCode()
            {
                return HashCode.Combine(Length, Position);
            }
        }

        private readonly struct ScoredMatch
        {
            public readonly NameScore Score;
            public readonly string Adcode;
            public readonly string Canonical;

            public ScoredMatch(NameScore score, string adcode, string canonical)
            {
                Score = score;
                Adcode = adcode;
                Canonical = canonical;
            }
        }

        private static void BuildRegistry()
        {
            JsonNode regionsNode = null;
            JsonNode namesNode = null;
            JsonObject asset = GeoCartoAssets.LoadObject("admin-boundary-regions.json");
            asset.TryGetPropertyValue("static_regions", out regionsNode);
            asset.TryGetPropertyValue("adcode_names", out namesNode);

            if (regionsNode is JsonArray regionsArray)
            {
                foreach (var item in regionsArray)
                {
                    if (item is not JsonArray triple || triple.Count < 2)
                        continue;
                    string adcode = AsAdcodeNode(triple[0]);
                    string name = GetNodeString(triple[1]);
                    if (adcode == null || name == null)
                        continue;
                    var aliases = new List<string>();
                    if (triple.Count > 2 && triple[2] is JsonArray aliasArray)
                    {
                        foreach (var aliasNode in aliasArray)
                        {
                            string alias = GetNodeString(aliasNode);
                            if (alias != null)
                                aliases.Add(alias);
                        }
                    }

                    StaticRegions.Add(new RegionRecord(adcode, name, aliases.ToArray()));
                    AdcodeToName[adcode] = name;
                    NameToAdcode[name] = adcode;
                    foreach (var alias in aliases)
                    {
                        if (!NameToAdcode.ContainsKey(alias))
                            NameToAdcode[alias] = adcode;
                    }

                    StaticEntries.Add(new NameEntry(name, NormalizeRegionName(name), adcode, name));
                    foreach (var alias in aliases)
                        StaticEntries.Add(new NameEntry(alias, NormalizeRegionName(alias), adcode, name));
                }
            }

            // The asset's adcode_names map is generated from STATIC_REGIONS; only supplement gaps.
            if (namesNode is JsonObject namesObj)
            {
                foreach (var kv in namesObj)
                {
                    string adcode = AsAdcodeString(kv.Key);
                    string name = GetNodeString(kv.Value);
                    if (adcode == null || name == null)
                        continue;
                    if (!AdcodeToName.ContainsKey(adcode))
                        AdcodeToName[adcode] = name;
                }
            }
        }

        // ----------------------------------------------------------------------------------
        // Public entry point
        // ----------------------------------------------------------------------------------
        /// <summary>
        /// Fetch one Chinese administrative boundary with the explicit-local -> cache -> DataV
        /// chain. Mirrors <c>fetch_admin_boundary</c> from the Python engine for GeoJSON output.
        /// </summary>
        public static JsonObject FetchAdminBoundary(
            string query, bool includeSubDistricts = false, string outputFormat = "geojson",
            string targetCrs = "EPSG:4326", string outputPath = null, string localPath = null,
            string cacheDir = null)
        {
            var stopwatch = Stopwatch.StartNew();
            string normalizedFormat = NormalizeOutputFormat(outputFormat);
            string crsToken = NormalizeTargetCrs(targetCrs);
            string cacheRoot = CacheRoot(cacheDir);
            var warnings = new List<string>();

            if (localPath != null && (query == null || query.Trim().Length == 0))
                query = null;
            if (localPath == null && query == null)
                throw new AdminBoundaryException("query is required when local_path is not provided");

            // Validate local_path existence/suffix before unsupported-format checks, matching the
            // Python local branch which reads the file before reaching the OGR export.
            string localSource = null;
            string localSuffix = null;
            if (localPath != null)
            {
                localSource = ExpandUser(localPath);
                if (!File.Exists(localSource))
                    throw new AdminBoundaryException("local_path does not exist or is not a file: " + localSource);
                localSuffix = PythonSuffix(localSource).ToLowerInvariant();
                if (!SupportedLocalSuffixes.Contains(localSuffix))
                    throw new AdminBoundaryException(
                        $"unsupported local boundary '{PythonSuffix(localSource)}' (expected {string.Join(", ", SupportedLocalSuffixes)})");
                if (localSuffix == ".shp" || localSuffix == ".gpkg")
                    throw new AdminBoundaryException(
                        $"local boundary '{localSuffix}' requires GDAL/OGR conversion, which is not available in this pure C# port (limitation: use a .geojson or .json local_path)");
            }

            // Pure C# limitations: fail fast with a clear message instead of encountering a missing
            // GDAL binding after resolution/network work.
            if (normalizedFormat != "geojson")
                throw new AdminBoundaryException(
                    $"output_format '{normalizedFormat}' is not available in this pure C# port (limitation: Shapefile/GeoPackage writing requires GDAL/OGR; use output_format='geojson')");
            if (crsToken != WGS84 && crsToken != CGCS2000)
                throw new AdminBoundaryException(
                    $"target_crs '{crsToken}' requires GDAL/PROJ reprojection, which is not available in this pure C# port (limitation: only target_crs='EPSG:4326' and the EPSG:4490 fallback are supported)");

            string geojsonPath = null;
            string status;
            string source;
            string adcode = null;
            string name = null;
            string level = null;
            RegionResult region = null;
            string cacheFile = null;
            JsonObject payload;

            if (localPath != null)
            {
                geojsonPath = localSource;
                payload = LoadGeoJsonFile(localSource, null);
                status = "local_explicit";
                source = localSource;

                if (query != null)
                {
                    try
                    {
                        region = ResolveRegion(query, cacheRoot);
                    }
                    catch (AdminBoundaryException)
                    {
                        region = null;
                    }
                }

                JsonObject properties = FeatureProperties(payload, region?.Adcode);
                adcode = AsAdcodeNode(GetProperty(properties, "adcode")) ?? region?.Adcode;
                if (adcode == null)
                {
                    Match match = StemAdcodeRegex.Match(PythonStem(localSource));
                    if (match.Success)
                        adcode = match.Groups[1].Value;
                }
                SetIdentity(RegionIdentity(payload, adcode, region), out name, out level);
            }
            else
            {
                region = ResolveRegion(query, cacheRoot);
                adcode = region.Adcode;
                cacheFile = CacheFile(cacheRoot, adcode, includeSubDistricts);
                payload = null;

                if (File.Exists(cacheFile))
                {
                    try
                    {
                        payload = LoadGeoJsonFile(cacheFile, null);
                    }
                    catch (AdminBoundaryException)
                    {
                        payload = null; // corrupted cache: overwrite with a fresh download
                    }
                }

                if (payload != null)
                {
                    status = "cache_hit";
                    source = cacheFile;
                }
                else
                {
                    string url = BuildBoundaryUrl(adcode, includeSubDistricts);
                    payload = FetchJson(url);
                    SetIdentity(RegionIdentity(payload, adcode, region), out name, out level);
                    string text = Dumps(payload);
                    double[] fetchedBbox = GeoJsonBbox(payload);
                    AtomicWriteText(cacheFile, text);
                    WriteMeta(cacheFile, adcode, name, level, includeSubDistricts, url, text, payload, fetchedBbox);
                    HarvestNameIndex(cacheRoot, payload);
                    status = "remote_fetched";
                    source = url;
                }

                geojsonPath = cacheFile;
                SetIdentity(RegionIdentity(payload, adcode, region), out name, out level);
            }

            double[] bbox = GeoJsonBbox(payload);
            JsonArray subDistricts = includeSubDistricts ? SubDistricts(payload, adcode) : new JsonArray();
            DeliverResult delivered = Deliver(payload, normalizedFormat, crsToken, outputPath,
                geojsonPath, cacheRoot, adcode, includeSubDistricts, localSource, warnings);

            var result = new JsonObject();
            result["ok"] = JsonValue.Create(true);
            SetString(result, "status", status);
            SetString(result, "source", source);
            if (adcode != null)
                result["adcode"] = JsonValue.Create(int.Parse(adcode, CultureInfo.InvariantCulture));
            else
                result["adcode"] = null;
            SetString(result, "name", name);
            SetString(result, "level", level);
            result["include_sub_districts"] = JsonValue.Create(includeSubDistricts);
            result["feature_count"] = JsonValue.Create(CountFeatures(payload));
            result["bbox_wgs84"] = bbox != null ? BboxToJsonArray(bbox) : null;
            SetString(result, "crs", crsToken);
            result["crs_applied"] = JsonValue.Create(delivered.CrsApplied);
            SetString(result, "crs_definition", CrsDefinition(crsToken));
            SetString(result, "output_format", normalizedFormat);
            SetString(result, "geojson_path", delivered.GeoJsonPath);
            SetString(result, "output_path", delivered.Target);
            result["sub_districts"] = subDistricts;
            SetString(result, "cache_dir", cacheRoot);
            SetString(result, "cache_file", cacheFile);
            var warningsArray = new JsonArray();
            foreach (var warning in warnings)
                warningsArray.Add(JsonValue.Create(warning));
            result["warnings"] = warningsArray;
            int elapsedMs = (int)Math.Round(stopwatch.Elapsed.TotalMilliseconds, MidpointRounding.ToEven);
            result["elapsed_ms"] = JsonValue.Create(elapsedMs);
            return result;
        }

        private static void SetIdentity((string Name, string Level) identity, out string name, out string level)
        {
            name = identity.Name;
            level = identity.Level;
        }

        // ----------------------------------------------------------------------------------
        // Region registry helpers
        // ----------------------------------------------------------------------------------
        private static string NormalizeRegionName(string value)
        {
            string text = WhitespaceRegex.Replace(value ?? string.Empty, string.Empty);
            if (text.Length == 0)
                return string.Empty;
            string previous = null;
            while (!string.Equals(previous, text, StringComparison.Ordinal))
            {
                previous = text;
                text = SuffixRegex.Replace(text, string.Empty);
            }
            return text;
        }

        private static string InferLevel(string adcode)
        {
            if (adcode == null)
                return null;
            if (!int.TryParse(adcode, NumberStyles.Integer, CultureInfo.InvariantCulture, out int code))
                return null;
            if (code % 10000 == 0)
                return "province";
            if (code % 100 == 0)
                return "city";
            return "district";
        }

        private static string AsAdcodeString(string value)
        {
            if (value == null)
                return null;
            string text = value.Trim();
            if (!AdcodeRegex.IsMatch(text))
                return null;
            if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long code))
                return null;
            if (code <= 0 || code > 999999)
                return null;
            return code.ToString("D6", CultureInfo.InvariantCulture);
        }

        private static string AsAdcodeNode(JsonNode node)
        {
            if (node == null || node is not JsonValue value)
                return null;
            JsonValueKind kind = value.GetValueKind();
            if (kind == JsonValueKind.String)
            {
                if (value.TryGetValue<string>(out string text))
                    return AsAdcodeString(text);
                return null;
            }
            if (kind == JsonValueKind.Number)
            {
                if (value.TryGetValue<int>(out int intCode))
                {
                    if (intCode <= 0 || intCode > 999999)
                        return null;
                    return intCode.ToString("D6", CultureInfo.InvariantCulture);
                }
                if (value.TryGetValue<long>(out long longCode))
                {
                    if (longCode <= 0 || longCode > 999999)
                        return null;
                    return longCode.ToString("D6", CultureInfo.InvariantCulture);
                }
                if (value.TryGetValue<double>(out double dblCode))
                {
                    if (double.IsNaN(dblCode) || double.IsInfinity(dblCode) || Math.Floor(dblCode) != dblCode)
                        return null;
                    if (dblCode <= 0 || dblCode > 999999)
                        return null;
                    return ((long)dblCode).ToString("D6", CultureInfo.InvariantCulture);
                }
                return null;
            }
            return null;
        }

        private static string NormalizeOutputFormat(string outputFormat)
        {
            if (outputFormat == null || outputFormat.Trim().Length == 0)
                throw new AdminBoundaryException(
                    "output_format must be one of " + string.Join(", ", OutputFormats));
            string key = WhitespaceRegex.Replace(outputFormat.Trim().ToLowerInvariant(), " ");
            if (!FormatAliases.TryGetValue(key, out string canonical))
                throw new AdminBoundaryException(
                    $"unknown output_format '{outputFormat}' (choose from {string.Join(", ", OutputFormats)})");
            return canonical;
        }

        private static string NormalizeTargetCrs(string targetCrs)
        {
            if (targetCrs == null)
                throw new AdminBoundaryException("target_crs must be a CRS name, WKID, PROJ4 or WKT string");
            string text = targetCrs.Trim();
            if (text.Length == 0)
                throw new AdminBoundaryException("target_crs must not be empty");
            string key = WhitespaceRegex.Replace(text.ToLowerInvariant(), " ");
            if (CrsAliases.TryGetValue(key, out string aliasToken))
                return aliasToken;

            Match prefixMatch = CrsPrefixRegex.Match(text);
            if (prefixMatch.Success)
            {
                int code = int.Parse(prefixMatch.Groups[2].Value, CultureInfo.InvariantCulture);
                return prefixMatch.Groups[1].Value.ToUpperInvariant() + ":" +
                       code.ToString(CultureInfo.InvariantCulture);
            }

            if (TextIsAllDigits(text))
            {
                if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long numericCode))
                    throw new AdminBoundaryException(
                        $"unsupported target_crs '{targetCrs}' (use EPSG:4326, CGCS2000, Albers, LCC, an EPSG code, or a PROJ4/WKT string)");
                return numericCode == 102012
                    ? LCC_LABEL
                    : "EPSG:" + numericCode.ToString(CultureInfo.InvariantCulture);
            }
            if (text.StartsWith("+proj=", StringComparison.Ordinal))
                return WhitespaceRegex.Replace(text, " ");
            if (text.StartsWith("PROJCS[", StringComparison.Ordinal) ||
                text.StartsWith("GEOGCS[", StringComparison.Ordinal) ||
                text.StartsWith("COMPD_CS[", StringComparison.Ordinal))
                return text;

            throw new AdminBoundaryException(
                $"unsupported target_crs '{targetCrs}' (use EPSG:4326, CGCS2000, Albers, LCC, an EPSG code, or a PROJ4/WKT string)");
        }

        private static bool TextIsAllDigits(string text)
        {
            if (string.IsNullOrEmpty(text))
                return false;
            foreach (char ch in text)
            {
                if (!char.IsDigit(ch))
                    return false;
            }
            return true;
        }

        private static string CrsDefinition(string token)
        {
            if (token == ALBERS_LABEL)
                return CHINA_ALBERS_PROJ;
            if (token == LCC_LABEL)
                return ASIA_LCC_PROJ;
            return token;
        }

        private static string CrsSlug(string token)
        {
            if (token == WGS84)
                return "wgs84";
            if (token == CGCS2000)
                return "cgcs2000";
            if (token == ALBERS_LABEL)
                return "albers";
            if (token == LCC_LABEL)
                return "lcc";
            Match match = CrsSlugRegex.Match(token);
            if (match.Success)
                return "epsg" + match.Groups[1].Value;
            return "custom";
        }

        private static string BuildBoundaryUrl(string adcode, bool includeSubDistricts)
        {
            string normalized = int.Parse(adcode, CultureInfo.InvariantCulture)
                .ToString("D6", CultureInfo.InvariantCulture);
            string suffix = includeSubDistricts ? "_full" : string.Empty;
            return DATA_VALID_BOUND_URL.Replace("{adcode}", normalized).Replace("{suffix}", suffix);
        }

        private static string Label(string adcode)
        {
            string known = null;
            if (adcode != null)
                AdcodeToName.TryGetValue(adcode, out known);
            if (string.IsNullOrEmpty(known))
                known = "unknown";
            return known + " (" + adcode + ")";
        }

        // ----------------------------------------------------------------------------------
        // Query resolution
        // ----------------------------------------------------------------------------------
        private static RegionResult RegionResultFor(string adcode, string name, string matchedBy)
        {
            return new RegionResult
            {
                Adcode = adcode,
                Name = name,
                Level = InferLevel(adcode),
                MatchedBy = matchedBy,
            };
        }

        private static RegionResult ResolveRegion(string query, string cacheDirOrRoot = null)
        {
            if (query == null || query.Trim().Length == 0)
                throw new AdminBoundaryException("query must be a Chinese region name or a 6-digit adcode");
            string cacheRoot = cacheDirOrRoot ?? CacheRoot(null);
            string text = query.Trim();
            string adcode = AsAdcodeString(text);
            if (adcode != null)
            {
                AdcodeToName.TryGetValue(adcode, out string name);
                string matchedBy = "adcode";
                if (name == null)
                {
                    foreach (var entry in LoadNameIndex(cacheRoot))
                    {
                        if (entry.Value.ToString("D6", CultureInfo.InvariantCulture) == adcode)
                        {
                            name = entry.Key;
                            matchedBy = "cache_index";
                            break;
                        }
                    }
                }
                return RegionResultFor(adcode, name, matchedBy);
            }
            if (TextIsAllDigits(text))
                throw new AdminBoundaryException($"adcode must be exactly 6 digits, got '{text}'");
            return ResolveName(text, cacheRoot);
        }

        private static List<NameEntry> NameEntries(string cacheRoot)
        {
            var entries = new List<NameEntry>(StaticEntries);
            foreach (var entry in LoadNameIndex(cacheRoot))
            {
                if (string.IsNullOrWhiteSpace(entry.Key))
                    continue;
                string name = entry.Key;
                entries.Add(new NameEntry(name, NormalizeRegionName(name),
                    entry.Value.ToString("D6", CultureInfo.InvariantCulture), name));
            }
            return entries;
        }

        private static RegionResult ResolveName(string text, string cacheRoot)
        {
            string compact = WhitespaceRegex.Replace(text, string.Empty);
            string normalized = NormalizeRegionName(compact);
            if (normalized.Length == 0)
                throw new AdminBoundaryException("region name must contain Chinese characters or an adcode");
            List<NameEntry> entries = NameEntries(cacheRoot);

            // An exact canonical-name hit ("吉林市") wins over a suffix-stripped collision.
            var rawExact = new List<(string Adcode, string Canonical)>();
            foreach (var entry in entries)
            {
                if (string.Equals(entry.Canonical, compact, StringComparison.Ordinal))
                    rawExact.Add((entry.Adcode, entry.Canonical));
            }
            if (rawExact.Count > 0)
                return SelectExact(rawExact, text);

            var exact = new List<(string Adcode, string Canonical)>();
            foreach (var entry in entries)
            {
                if (string.Equals(entry.Normalized, normalized, StringComparison.Ordinal))
                    exact.Add((entry.Adcode, entry.Canonical));
            }
            if (exact.Count > 0)
            {
                var adcodes = new SortedSet<string>(StringComparer.Ordinal);
                foreach (var match in exact)
                    adcodes.Add(match.Adcode);
                var provinces = new List<string>();
                foreach (var code in adcodes)
                {
                    if (int.Parse(code, CultureInfo.InvariantCulture) % 10000 == 0)
                        provinces.Add(code);
                }
                if (adcodes.Count > 1 && provinces.Count == 1)
                {
                    string province = provinces[0];
                    AdcodeToName.TryGetValue(province, out string provinceName);
                    return RegionResultFor(province, provinceName, "name");
                }
                return SelectExact(exact, text);
            }

            var suffixMatches = new List<ScoredMatch>();
            foreach (var entry in entries)
            {
                if (entry.Raw.Length >= 2 && compact.EndsWith(entry.Raw, StringComparison.Ordinal))
                    suffixMatches.Add(new ScoredMatch(new NameScore(entry.Raw.Length, 0), entry.Adcode, entry.Canonical));
            }
            if (suffixMatches.Count > 0)
                return SelectBest(suffixMatches, text);

            var partial = new List<ScoredMatch>();
            foreach (var entry in entries)
            {
                if (entry.Raw.Length >= 2 && compact.Contains(entry.Raw, StringComparison.Ordinal))
                {
                    partial.Add(new ScoredMatch(
                        new NameScore(entry.Raw.Length, compact.LastIndexOf(entry.Raw, StringComparison.Ordinal)),
                        entry.Adcode, entry.Canonical));
                }
                else if (entry.Normalized.Length >= 2 && normalized.Length >= 2 &&
                         normalized.Contains(entry.Normalized, StringComparison.Ordinal))
                {
                    partial.Add(new ScoredMatch(
                        new NameScore(entry.Normalized.Length,
                            normalized.LastIndexOf(entry.Normalized, StringComparison.Ordinal)),
                        entry.Adcode, entry.Canonical));
                }
                else if (entry.Normalized.Length >= 2 && normalized.Length >= 2 &&
                         entry.Normalized.Contains(normalized, StringComparison.Ordinal))
                {
                    partial.Add(new ScoredMatch(new NameScore(entry.Normalized.Length, 0),
                        entry.Adcode, entry.Canonical));
                }
            }
            if (partial.Count > 0)
                return SelectBest(partial, text);

            throw new AdminBoundaryException(
                $"unknown region '{text}': the offline table covers 34 province-level units and all 333 " +
                "prefecture-level divisions; pass a 6-digit adcode (e.g. \"330106\") or first fetch the " +
                "parent with include_sub_districts=True so its district names land in " + NAME_INDEX_FILENAME);
        }

        private static RegionResult SelectExact(List<(string Adcode, string Canonical)> matches, string text)
        {
            var adcodes = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var match in matches)
                adcodes.Add(match.Adcode);
            if (adcodes.Count != 1)
            {
                string labels = string.Join(", ", adcodes.Select(Label));
                throw new RegionResolutionException(
                    $"region '{text}' matches several adcodes: {labels}", adcodes.ToList());
            }
            string chosen = adcodes.Min;
            foreach (var match in matches)
            {
                if (string.Equals(match.Adcode, chosen, StringComparison.Ordinal))
                    return RegionResultFor(chosen, match.Canonical, "name");
            }
            return RegionResultFor(chosen, null, "name");
        }

        private static RegionResult SelectBest(List<ScoredMatch> matches, string text)
        {
            NameScore best = matches[0].Score;
            foreach (var match in matches)
            {
                if (match.Score.CompareTo(best) > 0)
                    best = match.Score;
            }
            var adcodes = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var match in matches)
            {
                if (match.Score.Equals(best))
                    adcodes.Add(match.Adcode);
            }
            if (adcodes.Count != 1)
            {
                string labels = string.Join(", ", adcodes.Select(Label));
                throw new RegionResolutionException(
                    $"region '{text}' is ambiguous: {labels}", adcodes.ToList());
            }
            string chosen = adcodes.Min;
            foreach (var match in matches)
            {
                if (string.Equals(match.Adcode, chosen, StringComparison.Ordinal) && match.Score.Equals(best))
                    return RegionResultFor(chosen, match.Canonical, "name");
            }
            return RegionResultFor(chosen, null, "name");
        }

        // ----------------------------------------------------------------------------------
        // Cache, name index, atomic IO
        // ----------------------------------------------------------------------------------
        private static string CacheRoot(string cacheDir)
        {
            if (cacheDir != null)
            {
                string expanded = ExpandUser(cacheDir);
                return string.IsNullOrEmpty(expanded) ? "." : expanded;
            }
            return DefaultCacheDir();
        }

        private static string DefaultCacheDir()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home))
                home = Environment.GetEnvironmentVariable("USERPROFILE") ?? string.Empty;
            return Path.Combine(home, ".geocarto_pro", "cache", "admin_boundaries");
        }

        private static string CacheFilename(string adcode, bool includeSubDistricts)
        {
            return adcode + (includeSubDistricts ? "_full" : string.Empty) + ".json";
        }

        private static string CacheFile(string cacheRoot, string adcode, bool includeSubDistricts)
        {
            return JoinPythonPath(cacheRoot, CacheFilename(adcode, includeSubDistricts));
        }

        private static string MetaFile(string cacheFile)
        {
            return Path.ChangeExtension(cacheFile, ".meta.json");
        }

        private static string ExpandUser(string path)
        {
            if (path == null)
                return null;
            if (path.Length == 0)
                return ".";
            if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal) ||
                path.StartsWith("~\\", StringComparison.Ordinal))
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrEmpty(home))
                    home = Environment.GetEnvironmentVariable("USERPROFILE") ?? string.Empty;
                if (path.Length == 1)
                    return home;
                return JoinPythonPath(home, path.Substring(2));
            }
            return path;
        }

        private static string AtomicWriteText(string path, string text)
        {
            string target = path;
            string directory = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            string fileName = Path.GetFileName(target);
            string tempName = "." + fileName + "." + Environment.ProcessId + "." +
                              Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
            string temporary = JoinPythonPath(directory, tempName);
            try
            {
                byte[] bytes = new UTF8Encoding(false).GetBytes(text ?? string.Empty);
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                File.Move(temporary, target, true);
            }
            catch
            {
                try
                {
                    if (File.Exists(temporary))
                        File.Delete(temporary);
                }
                catch
                {
                    // best-effort temp cleanup, same as Python's _unlink()
                }
                throw;
            }
            return target;
        }

        private static string Dumps(JsonObject payload)
        {
            return payload.ToJsonString(CompactJsonOptions);
        }

        private static List<KeyValuePair<string, int>> LoadNameIndex(string cacheRoot)
        {
            var index = new List<KeyValuePair<string, int>>();
            string path = JoinPythonPath(cacheRoot, NAME_INDEX_FILENAME);
            if (!File.Exists(path))
                return index;
            string text;
            try
            {
                text = File.ReadAllText(path, new UTF8Encoding(false));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                       ex is SecurityException || ex is NotSupportedException)
            {
                return index;
            }
            JsonNode parsed;
            try
            {
                parsed = JsonNode.Parse(text);
            }
            catch (Exception ex) when (ex is JsonException || ex is ArgumentException)
            {
                return index;
            }
            if (parsed is not JsonObject obj)
                return index;
            foreach (var kv in obj)
            {
                string adcode = AsAdcodeNode(kv.Value);
                if (adcode == null)
                    continue;
                string name = kv.Key;
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                NameIndexSet(index, name.Trim(), int.Parse(adcode, CultureInfo.InvariantCulture));
            }
            return index;
        }

        private static void NameIndexSet(List<KeyValuePair<string, int>> index, string name, int adcode)
        {
            for (int i = 0; i < index.Count; i++)
            {
                if (string.Equals(index[i].Key, name, StringComparison.Ordinal))
                {
                    index[i] = new KeyValuePair<string, int>(name, adcode);
                    return;
                }
            }
            index.Add(new KeyValuePair<string, int>(name, adcode));
        }

        private static bool NameIndexEquals(List<KeyValuePair<string, int>> left,
            List<KeyValuePair<string, int>> right)
        {
            if (left.Count != right.Count)
                return false;
            foreach (var pair in right)
            {
                bool found = false;
                foreach (var other in left)
                {
                    if (string.Equals(pair.Key, other.Key, StringComparison.Ordinal))
                    {
                        if (pair.Value != other.Value)
                            return false;
                        found = true;
                        break;
                    }
                }
                if (!found)
                    return false;
            }
            return true;
        }

        private static string SerializeNameIndex(List<KeyValuePair<string, int>> index)
        {
            var sorted = index.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
            var builder = new StringBuilder();
            builder.Append('{');
            if (sorted.Count > 0)
            {
                builder.Append('\n');
                for (int i = 0; i < sorted.Count; i++)
                {
                    if (i > 0)
                        builder.Append(",\n");
                    builder.Append(JsonSerializer.Serialize(sorted[i].Key, CompactJsonOptions));
                    builder.Append(": ");
                    builder.Append(sorted[i].Value.ToString(CultureInfo.InvariantCulture));
                }
                builder.Append('\n');
            }
            builder.Append('}');
            return builder.ToString();
        }

        private static void HarvestNameIndex(string cacheRoot, JsonObject payload)
        {
            var harvested = new List<KeyValuePair<string, int>>();
            if (payload.TryGetPropertyValue("features", out var featuresNode) &&
                featuresNode is JsonArray features)
            {
                foreach (var featureNode in features)
                {
                    JsonObject properties = PropertiesOrEmpty(featureNode);
                    if (properties == null)
                        continue;
                    string adcode = AsAdcodeNode(GetProperty(properties, "adcode"));
                    JsonNode nameNode = GetProperty(properties, "name");
                    if (nameNode is not JsonValue nameValue || nameValue.GetValueKind() != JsonValueKind.String ||
                        !nameValue.TryGetValue<string>(out string rawName))
                        continue;
                    if (adcode == null || rawName == null)
                        continue;
                    string name = rawName.Trim();
                    if (name.Length == 0)
                        continue;
                    if (NameToAdcode.TryGetValue(name, out string staticAdcode) && staticAdcode == adcode)
                        continue; // already in the static table
                    NameIndexSet(harvested, name, int.Parse(adcode, CultureInfo.InvariantCulture));
                }
            }
            if (harvested.Count == 0)
                return;
            var existing = LoadNameIndex(cacheRoot);
            var merged = new List<KeyValuePair<string, int>>(existing);
            foreach (var pair in harvested)
                NameIndexSet(merged, pair.Key, pair.Value);
            if (NameIndexEquals(merged, existing))
                return;
            string text = SerializeNameIndex(merged);
            try
            {
                AtomicWriteText(JoinPythonPath(cacheRoot, NAME_INDEX_FILENAME), text);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                       ex is SecurityException || ex is NotSupportedException)
            {
                // the name index is an optimization; a read-only cache must not fail the fetch
            }
        }

        private static void WriteMeta(string cacheFile, string adcode, string name, string level,
            bool includeSubDistricts, string sourceUrl, string text, JsonObject payload, double[] bbox)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(text ?? string.Empty);
            string sha256 = Convert.ToHexString(SHA256.HashData(utf8)).ToLowerInvariant();
            var meta = new JsonObject();
            meta["adcode"] = JsonValue.Create(int.Parse(adcode, CultureInfo.InvariantCulture));
            meta["bbox_wgs84"] = bbox != null ? BboxToJsonArray(bbox) : null;
            SetString(meta, "crs", WGS84);
            SetString(meta, "engine", "geocarto-pro/admin_boundary_engine");
            meta["feature_count"] = JsonValue.Create(CountFeatures(payload));
            SetString(meta, "fetched_at",
                DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'+00:00'", CultureInfo.InvariantCulture));
            meta["include_sub_districts"] = JsonValue.Create(includeSubDistricts);
            SetString(meta, "level", level);
            SetString(meta, "name", name);
            SetString(meta, "sha256", sha256);
            meta["size_bytes"] = JsonValue.Create(utf8.Length);
            SetString(meta, "source_url", sourceUrl);
            meta["version"] = JsonValue.Create(CACHE_VERSION);
            string metaText = meta.ToJsonString(PrettyJsonOptions).Replace("\r\n", "\n");
            AtomicWriteText(MetaFile(cacheFile), metaText);
        }

        // ----------------------------------------------------------------------------------
        // HTTP fetch (HttpClient, system proxy explicitly bypassed)
        // ----------------------------------------------------------------------------------
        private static string DefaultFetcher(string url, double timeoutSeconds)
        {
            using (var handler = new HttpClientHandler { UseProxy = false })
            using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(timeoutSeconds) })
            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                request.Headers.TryAddWithoutValidation("User-Agent", USER_AGENT);
                using (var response = client.Send(request, HttpCompletionOption.ResponseContentRead))
                {
                    int code = (int)response.StatusCode;
                    if (code != 200)
                        throw new AdminBoundaryException($"HTTP {code} from {url}");
                    byte[] bytes = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                    return Encoding.UTF8.GetString(bytes);
                }
            }
        }

        private static JsonObject CoercePayload(string raw, string url)
        {
            JsonNode parsed;
            try
            {
                parsed = JsonNode.Parse(raw ?? string.Empty);
            }
            catch (Exception ex) when (ex is JsonException || ex is ArgumentException)
            {
                throw new AdminBoundaryException($"{url} returned invalid JSON: {ex.Message}", ex);
            }
            return ValidateFeatureCollection(parsed, url);
        }

        private static JsonObject FetchJson(string url)
        {
            int attempts = HTTP_MAX_RETRIES + 1;
            Exception lastError = null;
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                try
                {
                    string raw = DefaultFetcher(url, HTTP_TIMEOUT);
                    JsonObject payload = CoercePayload(raw, url);
                    ValidateFeatureCollection(payload, url);
                    return payload;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (attempt + 1 < attempts)
                    {
                        double delay = HTTP_BACKOFF_SECONDS * Math.Pow(2, attempt);
                        Thread.Sleep(TimeSpan.FromSeconds(delay));
                    }
                }
            }
            throw new AdminBoundaryException(
                $"failed to fetch {url} after {attempts} attempt(s): {lastError?.Message}", lastError);
        }

        // ----------------------------------------------------------------------------------
        // GeoJSON helpers
        // ----------------------------------------------------------------------------------
        private static JsonObject ValidateFeatureCollection(JsonNode payloadNode, string origin)
        {
            if (payloadNode is not JsonObject payload)
                throw new AdminBoundaryException($"{origin} did not return a JSON object");
            JsonNode typeNode = GetProperty(payload, "type");
            string type = GetNodeString(typeNode);
            if (!string.Equals(type, "FeatureCollection", StringComparison.Ordinal))
                throw new AdminBoundaryException(
                    $"{origin} is not a GeoJSON FeatureCollection (type={PythonRepr(typeNode)})");
            if (!payload.TryGetPropertyValue("features", out var featuresNode) ||
                featuresNode is not JsonArray features || features.Count == 0)
                throw new AdminBoundaryException($"{origin} contains no boundary features");
            return payload;
        }

        private static JsonObject LoadGeoJsonFile(string path, string origin)
        {
            string display = origin ?? path;
            string text;
            try
            {
                text = File.ReadAllText(path, Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                       ex is SecurityException || ex is NotSupportedException)
            {
                throw new AdminBoundaryException($"cannot read {display}: {ex.Message}", ex);
            }
            if (text.Length > 0 && text[0] == '\uFEFF')
                text = text.Substring(1); // match utf-8-sig
            JsonNode payload;
            try
            {
                payload = JsonNode.Parse(text);
            }
            catch (Exception ex) when (ex is JsonException || ex is ArgumentException)
            {
                throw new AdminBoundaryException($"{display} is not valid JSON: {ex.Message}", ex);
            }
            if (payload is JsonObject featureObject &&
                string.Equals(GetNodeString(GetProperty(featureObject, "type")), "Feature", StringComparison.Ordinal))
            {
                var wrapper = new JsonObject();
                wrapper["type"] = JsonValue.Create("FeatureCollection");
                var features = new JsonArray();
                features.Add(featureObject);
                wrapper["features"] = features;
                payload = wrapper;
            }
            return ValidateFeatureCollection(payload, display);
        }

        private static bool IsRealNumber(JsonNode node)
        {
            return node is JsonValue value && value.GetValueKind() == JsonValueKind.Number;
        }

        private static bool TryGetNumber(JsonNode node, out double result)
        {
            result = 0;
            if (node is not JsonValue value)
                return false;
            if (value.GetValueKind() != JsonValueKind.Number)
                return false;
            if (value.TryGetValue<double>(out result))
                return true;
            return false;
        }

        private static IEnumerable<JsonArray> IterPositions(JsonNode geometryNode)
        {
            if (geometryNode is not JsonObject geometry)
                yield break;
            if (string.Equals(GetNodeString(GetProperty(geometry, "type")), "GeometryCollection", StringComparison.Ordinal))
            {
                if (geometry.TryGetPropertyValue("geometries", out var geometriesNode) &&
                    geometriesNode is JsonArray children)
                {
                    foreach (var child in children)
                    {
                        foreach (var position in IterPositions(child))
                            yield return position;
                    }
                }
                yield break;
            }
            if (!geometry.TryGetPropertyValue("coordinates", out var coordinates) || coordinates == null)
                yield break;
            var stack = new Stack<JsonNode>();
            stack.Push(coordinates);
            while (stack.Count > 0)
            {
                JsonNode current = stack.Pop();
                if (current is not JsonArray array)
                    continue;
                bool isPosition = array.Count > 0;
                int limit = Math.Min(2, array.Count);
                for (int i = 0; i < limit; i++)
                {
                    if (!IsRealNumber(array[i]))
                    {
                        isPosition = false;
                        break;
                    }
                }
                if (isPosition)
                {
                    yield return array;
                }
                else
                {
                    for (int i = array.Count - 1; i >= 0; i--)
                        stack.Push(array[i]);
                }
            }
        }

        private static double[] GeoJsonBbox(JsonObject payload)
        {
            double minX = double.PositiveInfinity;
            double minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity;
            double maxY = double.NegativeInfinity;
            bool found = false;
            if (payload != null && payload.TryGetPropertyValue("features", out var featuresNode) &&
                featuresNode is JsonArray features)
            {
                foreach (var featureNode in features)
                {
                    if (featureNode is not JsonObject feature)
                        continue;
                    foreach (var position in IterPositions(GetProperty(feature, "geometry")))
                    {
                        if (position.Count < 2)
                            continue;
                        if (!TryGetNumber(position[0], out double x) || !TryGetNumber(position[1], out double y))
                            continue;
                        if (!(double.IsFinite(x) && double.IsFinite(y)))
                            continue;
                        found = true;
                        if (x < minX) minX = x;
                        if (y < minY) minY = y;
                        if (x > maxX) maxX = x;
                        if (y > maxY) maxY = y;
                    }
                }
            }
            if (!found)
                return null;
            return new[]
            {
                Math.Round(minX, 6, MidpointRounding.ToEven),
                Math.Round(minY, 6, MidpointRounding.ToEven),
                Math.Round(maxX, 6, MidpointRounding.ToEven),
                Math.Round(maxY, 6, MidpointRounding.ToEven),
            };
        }

        private static JsonArray BboxToJsonArray(double[] bbox)
        {
            if (bbox == null)
                return null;
            var array = new JsonArray();
            foreach (double value in bbox)
                array.Add(JsonValue.Create(value));
            return array;
        }

        private static JsonObject FeatureProperties(JsonObject payload, string adcode)
        {
            string wanted = AsAdcodeString(adcode);
            JsonObject fallback = null;
            if (payload != null && payload.TryGetPropertyValue("features", out var featuresNode) &&
                featuresNode is JsonArray features)
            {
                foreach (var featureNode in features)
                {
                    JsonObject properties = PropertiesOrEmpty(featureNode);
                    if (properties == null)
                        continue;
                    if (fallback == null)
                        fallback = properties;
                    if (wanted != null && AsAdcodeNode(GetProperty(properties, "adcode")) == wanted)
                        return properties;
                }
            }
            return fallback ?? new JsonObject();
        }

        private static JsonObject PropertiesOrEmpty(JsonNode featureNode)
        {
            if (featureNode == null)
                return new JsonObject();
            if (featureNode is not JsonObject feature)
                return IsTruthy(featureNode) ? null : new JsonObject();
            if (!feature.TryGetPropertyValue("properties", out var propertiesNode))
                return new JsonObject();
            if (propertiesNode == null)
                return new JsonObject();
            if (propertiesNode is JsonObject properties)
                return properties;
            if (!IsTruthy(propertiesNode))
                return new JsonObject();
            return null;
        }

        private static (string Name, string Level) RegionIdentity(JsonObject payload, string adcode,
            RegionResult region)
        {
            string wanted = AsAdcodeString(adcode);
            JsonObject properties = FeatureProperties(payload, wanted);
            string propAdcode = AsAdcodeNode(GetProperty(properties, "adcode"));
            bool propsMatchTarget = wanted == null || propAdcode == null || propAdcode == wanted;
            string propName = string.Empty;
            string propLevel = string.Empty;
            if (propsMatchTarget)
            {
                propName = PropText(properties, "name").Trim();
                propLevel = PropText(properties, "level").Trim();
            }

            string regionName = region?.Name;
            string staticName = null;
            if (wanted != null)
                AdcodeToName.TryGetValue(wanted, out staticName);
            string name = FirstNonEmpty(propName, regionName, staticName);
            string level = FirstNonEmpty(propLevel, region?.Level, InferLevel(wanted));
            return (name, level);
        }

        private static JsonArray SubDistricts(JsonObject payload, string adcode)
        {
            string wanted = AsAdcodeString(adcode);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var children = new List<(string Adcode, string Name, JsonNode Level)>();
            if (payload != null && payload.TryGetPropertyValue("features", out var featuresNode) &&
                featuresNode is JsonArray features)
            {
                foreach (var featureNode in features)
                {
                    JsonObject properties = PropertiesOrEmpty(featureNode);
                    if (properties == null)
                        continue;
                    string child = AsAdcodeNode(GetProperty(properties, "adcode"));
                    if (child == null || child == wanted || seen.Contains(child))
                        continue;
                    seen.Add(child);
                    string name = PropText(properties, "name").Trim();
                    if (name.Length == 0)
                        continue;
                    JsonNode levelNode = GetProperty(properties, "level");
                    JsonNode childLevel = IsTruthy(levelNode)
                        ? levelNode.DeepClone()
                        : JsonValue.Create(InferLevel(child));
                    children.Add((child, name, childLevel));
                }
            }
            children.Sort((left, right) =>
                int.Parse(left.Adcode, CultureInfo.InvariantCulture)
                    .CompareTo(int.Parse(right.Adcode, CultureInfo.InvariantCulture)));
            var result = new JsonArray();
            foreach (var child in children)
            {
                var item = new JsonObject();
                item["name"] = JsonValue.Create(child.Name);
                item["adcode"] = JsonValue.Create(int.Parse(child.Adcode, CultureInfo.InvariantCulture));
                item["level"] = child.Level;
                result.Add(item);
            }
            return result;
        }

        // ----------------------------------------------------------------------------------
        // Output delivery (GeoJSON only in this pure C# port)
        // ----------------------------------------------------------------------------------
        private static DeliverResult Deliver(JsonObject payload, string outputFormat, string crsToken,
            string outputPath, string geojsonPath, string cacheRoot, string adcode,
            bool includeSubDistricts, string localSource, List<string> warnings)
        {
            bool crsApplied = true;
            JsonObject finalPayload = payload;
            if (outputFormat == "geojson")
            {
                if (crsToken == CGCS2000)
                {
                    // Python tries GDAL and, on failure, keeps WGS84 coordinates with a warning.
                    crsApplied = false;
                    warnings.Add(
                        "CGCS2000 datum transformation skipped (limitation: GDAL/OGR reprojection is " +
                        "unavailable in the pure C# port); coordinates remain in the WGS84 degree frame " +
                        "(sub-metre difference for Chinese academic maps)");
                }
                else if (crsToken != WGS84)
                {
                    throw new AdminBoundaryException(
                        $"target_crs '{crsToken}' requires GDAL/PROJ reprojection, which is not available " +
                        "in this pure C# port (limitation: only target_crs='EPSG:4326' and the EPSG:4490 fallback are supported)");
                }
            }
            else
            {
                throw new AdminBoundaryException(
                    $"output_format '{outputFormat}' requires GDAL/OGR, which is not available in this pure C# " +
                    "port (limitation: use output_format='geojson')");
            }

            string target = ResolveOutputPath(outputPath, outputFormat, crsToken, geojsonPath,
                cacheRoot, adcode, includeSubDistricts, localSource);
            if (outputPath != null && localSource != null && SameFile(target, localSource))
                throw new AdminBoundaryException(
                    $"output_path must differ from the input local_path ({localSource})");
            if (outputFormat == "geojson")
            {
                if (!SameFile(target, geojsonPath))
                    AtomicWriteText(target, Dumps(finalPayload));
            }
            return new DeliverResult
            {
                GeoJsonPath = geojsonPath,
                Target = target,
                CrsApplied = crsApplied,
            };
        }

        private static string ResolveOutputPath(string outputPath, string outputFormat, string crsToken,
            string geojsonPath, string cacheRoot, string adcode, bool includeSubDistricts,
            string localSource)
        {
            string suffix = OutputSuffixes[outputFormat];
            string slug = CrsSlug(crsToken);
            string stem = OutputStem(adcode, includeSubDistricts, localSource);
            if (outputPath != null)
            {
                string target = ExpandUser(outputPath);
                if (Directory.Exists(target))
                {
                    if (outputFormat == "geojson" && crsToken == WGS84)
                        target = JoinPythonPath(target, stem + ".geojson");
                    else
                        target = JoinPythonPath(target, stem + "_" + slug + suffix);
                }
                string targetSuffix = PythonSuffix(target);
                if (targetSuffix.Length == 0)
                {
                    string newName = PythonName(target) + suffix;
                    string parent = PythonParentRaw(target);
                    target = string.IsNullOrEmpty(parent) ? newName : Path.Combine(parent, newName);
                }
                else
                {
                    string lowerSuffix = targetSuffix.ToLowerInvariant();
                    bool allowed = outputFormat == "geojson"
                        ? (lowerSuffix == ".geojson" || lowerSuffix == ".json")
                        : outputFormat == "shapefile"
                            ? lowerSuffix == ".shp"
                            : lowerSuffix == ".gpkg";
                    if (!allowed)
                        throw new AdminBoundaryException(
                            $"output_path '{target}' does not match output_format '{outputFormat}'");
                }
                return target;
            }
            if (outputFormat == "geojson" && crsToken == WGS84)
                return geojsonPath;
            string baseDir = localSource != null ? PythonParent(localSource) : cacheRoot;
            string fileName = outputFormat == "geojson"
                ? stem + "_" + slug + ".geojson"
                : stem + "_" + slug + suffix;
            return JoinPythonPath(baseDir, fileName);
        }

        private static string OutputStem(string adcode, bool includeSubDistricts, string localSource)
        {
            if (localSource != null)
                return PythonStem(localSource) + "_boundary";
            return (adcode ?? string.Empty) + (includeSubDistricts ? "_full" : string.Empty);
        }

        private static bool SameFile(string left, string right)
        {
            if (left == null || right == null)
                return false;
            try
            {
                string resolvedLeft = Path.GetFullPath(left);
                string resolvedRight = Path.GetFullPath(right);
                StringComparison comparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                return string.Equals(resolvedLeft, resolvedRight, comparison);
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException ||
                                       ex is NotSupportedException || ex is UnauthorizedAccessException ||
                                       ex is SecurityException)
            {
                return false;
            }
        }

        // ----------------------------------------------------------------------------------
        // Small JSON / pathlib-compatible helpers
        // ----------------------------------------------------------------------------------
        private static JsonNode GetProperty(JsonObject obj, string key)
        {
            if (obj == null)
                return null;
            return obj.TryGetPropertyValue(key, out var node) ? node : null;
        }

        private static string GetNodeString(JsonNode node)
        {
            if (node is JsonValue value && value.GetValueKind() == JsonValueKind.String &&
                value.TryGetValue<string>(out string text))
                return text;
            return null;
        }

        private static bool IsTruthy(JsonNode node)
        {
            if (node == null)
                return false;
            if (node is JsonObject obj)
                return obj.Count > 0;
            if (node is JsonArray array)
                return array.Count > 0;
            if (node is JsonValue value)
            {
                switch (value.GetValueKind())
                {
                    case JsonValueKind.Null:
                    case JsonValueKind.Undefined:
                    case JsonValueKind.False:
                        return false;
                    case JsonValueKind.True:
                        return true;
                    case JsonValueKind.String:
                        return value.TryGetValue<string>(out string text) && text.Length > 0;
                    case JsonValueKind.Number:
                        return !value.TryGetValue<double>(out double number) || number != 0.0;
                    default:
                        return false;
                }
            }
            return false;
        }

        private static string PropText(JsonObject properties, string key)
        {
            if (properties == null)
                return string.Empty;
            JsonNode node = GetProperty(properties, key);
            if (!IsTruthy(node))
                return string.Empty;
            if (node is JsonValue value)
            {
                switch (value.GetValueKind())
                {
                    case JsonValueKind.String:
                        return value.TryGetValue<string>(out string text) ? text : string.Empty;
                    case JsonValueKind.True:
                        return "True";
                    case JsonValueKind.False:
                        return "False";
                    default:
                        return node.ToJsonString(CompactJsonOptions);
                }
            }
            return node.ToJsonString(CompactJsonOptions);
        }

        private static string FirstNonEmpty(params string[] values)
        {
            foreach (string value in values)
            {
                if (!string.IsNullOrEmpty(value))
                    return value;
            }
            return null;
        }

        private static string PythonRepr(JsonNode node)
        {
            if (node == null)
                return "None";
            if (node is JsonValue value)
            {
                switch (value.GetValueKind())
                {
                    case JsonValueKind.String:
                        return "'" + (value.TryGetValue<string>(out string text) ? text : string.Empty) + "'";
                    case JsonValueKind.True:
                        return "True";
                    case JsonValueKind.False:
                        return "False";
                    case JsonValueKind.Null:
                        return "None";
                    default:
                        return node.ToJsonString(CompactJsonOptions);
                }
            }
            return node.ToJsonString(CompactJsonOptions);
        }

        private static int CountFeatures(JsonObject payload)
        {
            if (payload != null && payload.TryGetPropertyValue("features", out var featuresNode) &&
                featuresNode is JsonArray features)
                return features.Count;
            return 0;
        }

        private static void SetString(JsonObject obj, string key, string value)
        {
            if (value == null)
                obj[key] = null;
            else
                obj[key] = JsonValue.Create(value);
        }

        private static string JoinPythonPath(string baseDir, string name)
        {
            if (string.IsNullOrEmpty(baseDir) || baseDir == ".")
                return name;
            return Path.Combine(baseDir, name);
        }

        private static bool IsPathSeparator(char ch)
        {
            return ch == '/' || ch == '\\';
        }

        private static string TrimTrailingSeparators(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;
            int end = path.Length;
            while (end > 1 && IsPathSeparator(path[end - 1]))
            {
                bool isDriveRoot = end == 3 && path[1] == ':' && char.IsLetter(path[0]);
                if (isDriveRoot)
                    break;
                end--;
            }
            return path.Substring(0, end);
        }

        private static string PythonName(string path)
        {
            if (string.IsNullOrEmpty(path))
                return string.Empty;
            string trimmed = TrimTrailingSeparators(path);
            int index = trimmed.LastIndexOfAny(new[] { '/', '\\' });
            return index >= 0 ? trimmed.Substring(index + 1) : trimmed;
        }

        private static string PythonSuffix(string path)
        {
            string name = PythonName(path);
            int dot = name.LastIndexOf('.');
            if (dot <= 0 || dot == name.Length - 1)
                return string.Empty;
            return name.Substring(dot);
        }

        private static string PythonStem(string path)
        {
            string name = PythonName(path);
            string suffix = PythonSuffix(path);
            if (suffix.Length == 0)
                return name;
            return name.Substring(0, name.Length - suffix.Length);
        }

        private static string PythonParentRaw(string path)
        {
            if (string.IsNullOrEmpty(path))
                return string.Empty;
            string trimmed = TrimTrailingSeparators(path);
            string directory = Path.GetDirectoryName(trimmed);
            if (string.IsNullOrEmpty(directory) || directory == ".")
                return string.Empty;
            return directory;
        }

        private static string PythonParent(string path)
        {
            string parent = PythonParentRaw(path);
            return string.IsNullOrEmpty(parent) ? "." : parent;
        }
    }
}

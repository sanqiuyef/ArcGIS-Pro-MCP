// Ported from GeoCarto-Pro v0.8.1 spatial_evolution.py (MIT License).
// Pure C#/.NET port: no GDAL, no Python, no external NuGet packages.
// Core point-sample analysis (weighted centroids, migration track, SDE
// ellipses, convex hull area, 2-D separable Gaussian KDE) is fully
// implemented.  File-backed raster/vector snapshots and Shapefile/GeoTIFF
// writers are replaced by clear errors / GeoJSON+JSON exports.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ArcGISProMCP.GeoCarto
{
    /// <summary>Invalid snapshot input, unsupported geometry or missing backend.</summary>
    internal sealed class SpatialEvolutionException : Exception
    {
        public SpatialEvolutionException(string message) : base(message) { }
    }

    /// <summary>
    /// Long time-series spatiotemporal evolution analysis engine (T21).
    /// Mirrors geocarto_pro.spatial_evolution.analyze_spatiotemporal_evolution
    /// for in-memory point/weight snapshots.
    /// </summary>
    internal static class SpatialEvolution
    {
        private const int DefaultEllipseVertices = 72;
        private const int DefaultKdeGridSize = 128;
        private const int MaxKdeGridSize = 4096;
        private const int MaxEllipseVertices = 720;
        private const int MaxEmbeddedKdeCells = 2_000_000;
        private const double KdeSigmaTruncation = 3.0;
        private const double KmPerM = 1.0 / 1000.0;

        private static readonly JsonSerializerOptions PrettyJsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        // ----------------------------------------------------------------------------------------
        // Public entry point
        // ----------------------------------------------------------------------------------------
        public static JsonObject AnalyzeSpatiotemporalEvolution(JsonObject arguments)
        {
            if (arguments == null)
                throw new SpatialEvolutionException("arguments must be an object");

            JsonNode node = null;

            double? minimum = null;
            if (arguments.TryGetPropertyValue("min_value", out node) && !IsNullNode(node))
                minimum = FiniteNumber(node, "min_value");

            double scale = 1.0;
            if (arguments.TryGetPropertyValue("unit_scale", out node) && !IsNullNode(node))
                scale = FiniteNumber(node, "unit_scale");
            if (scale <= 0)
                throw new SpatialEvolutionException("unit_scale must be positive");

            string weightField = null;
            if (arguments.TryGetPropertyValue("weight_field", out node) && !IsNullNode(node))
                weightField = NonEmptyText(node, "weight_field");

            double? bandwidth = null;
            if (arguments.TryGetPropertyValue("kde_bandwidth_m", out node) && !IsNullNode(node))
            {
                bandwidth = FiniteNumber(node, "kde_bandwidth_m");
                if (bandwidth.Value <= 0)
                    throw new SpatialEvolutionException("kde_bandwidth_m must be positive");
            }

            long gridSizeLong = DefaultKdeGridSize;
            if (arguments.TryGetPropertyValue("kde_grid_size", out node))
                gridSizeLong = IntegerWithBounds(node, "kde_grid_size", null, null);
            if (gridSizeLong < 2)
                throw new SpatialEvolutionException("kde_grid_size must be >= 2");
            if (gridSizeLong > MaxKdeGridSize)
                throw new SpatialEvolutionException("kde_grid_size must be <= " + MaxKdeGridSize);
            int gridSize = (int)gridSizeLong;

            long verticesLong = DefaultEllipseVertices;
            if (arguments.TryGetPropertyValue("ellipse_vertices", out node))
                verticesLong = IntegerWithBounds(node, "ellipse_vertices", null, null);
            if (verticesLong < 4)
                throw new SpatialEvolutionException("ellipse_vertices must be >= 4");
            if (verticesLong > MaxEllipseVertices)
                throw new SpatialEvolutionException("ellipse_vertices must be <= " + MaxEllipseVertices);
            int vertices = (int)verticesLong;

            bool includeMatrix = true;
            if (arguments.TryGetPropertyValue("include_kde_matrix", out node))
                includeMatrix = PythonTruthy(node);

            string outputPath = null;
            if (arguments.TryGetPropertyValue("output_dir", out node) && !IsNullNode(node))
            {
                outputPath = NonEmptyText(PythonStringNode(node, "output_dir"), "output_dir");
                outputPath = ExpandUser(outputPath);
                Directory.CreateDirectory(outputPath);
            }

            string crsDefinition = null;
            if (arguments.TryGetPropertyValue("crs", out node) && !IsNullNode(node))
                crsDefinition = NonEmptyText(PythonStringNode(node, "crs"), "crs");

            JsonNode snapshotsNode;
            if (!arguments.TryGetPropertyValue("snapshots", out snapshotsNode))
                throw new SpatialEvolutionException("snapshots must be a non-empty array");

            var warnings = new List<string>();
            List<SnapshotInput> inputs = NormaliseSnapshots(snapshotsNode, weightField);

            var records = new List<SnapshotRecord>();
            foreach (SnapshotInput snapshot in inputs)
            {
                if (snapshot.Kind == "raster_path")
                {
                    throw new SpatialEvolutionException(
                        "raster_path snapshots are not supported by the pure C# GeoCarto engine: "
                        + "reading GDAL rasters requires osgeo.gdal, which is unavailable here. "
                        + "Use in-memory \"points\" snapshots instead: " + snapshot.RasterPath);
                }
                if (snapshot.Kind == "vector_path")
                {
                    throw new SpatialEvolutionException(
                        "vector_path snapshots are not supported by the pure C# GeoCarto engine: "
                        + "reading OGR vectors requires osgeo.ogr/osr, which is unavailable here. "
                        + "Use in-memory \"points\" snapshots instead: " + snapshot.VectorPath);
                }
                records.Add(AnalyzePointSnapshot(snapshot, minimum, scale));
            }

            double baseValue = records[0].TotalValue;
            double baseArea = records[0].TotalAreaKm2;
            var periods = new List<PeriodData>();
            for (int index = 0; index < records.Count; index++)
            {
                SnapshotRecord record = records[index];
                double totalValue = record.TotalValue;
                double totalArea = record.TotalAreaKm2;
                periods.Add(new PeriodData
                {
                    PeriodIndex = index,
                    Year = record.Year,
                    Mode = record.Mode,
                    Source = record.Source,
                    WeightField = record.WeightField,
                    ObservationCount = record.ObservationCount,
                    PointCount = record.PointCount,
                    BboxAreaKm2 = record.BboxAreaKm2,
                    TotalValue = totalValue,
                    TotalAreaKm2 = totalArea,
                    CoverageRatio = record.CoverageRatio,
                    ExpansionRatio = baseValue > 0 ? totalValue / baseValue : (double?)null,
                    AreaExpansionRatio = baseArea > 0 ? totalArea / baseArea : (double?)null,
                    Centroid = record.Centroid,
                });
            }

            var segments = new List<SegmentData>();
            for (int index = 0; index + 1 < periods.Count; index++)
            {
                PeriodData previous = periods[index];
                PeriodData current = periods[index + 1];
                long duration = current.Year - previous.Year;
                Point2? start = previous.Centroid;
                Point2? end = current.Centroid;
                if (start == null || end == null)
                {
                    segments.Add(new SegmentData
                    {
                        FromYear = previous.Year,
                        ToYear = current.Year,
                        FromCentroid = start,
                        ToCentroid = end,
                        DurationYears = duration,
                    });
                    continue;
                }
                double dx = end.Value.X - start.Value.X;
                double dy = end.Value.Y - start.Value.Y;
                double distance = Hypot(dx, dy);
                segments.Add(new SegmentData
                {
                    FromYear = previous.Year,
                    ToYear = current.Year,
                    FromCentroid = start,
                    ToCentroid = end,
                    Dx = dx,
                    Dy = dy,
                    DistanceM = distance,
                    DistanceKm = distance * KmPerM,
                    AzimuthDeg = MigrationAzimuth(dx, dy),
                    DurationYears = duration,
                    VelocityKmPerYear = duration > 0 ? distance * KmPerM / duration : (double?)null,
                });
            }

            var analysedSegments = new List<SegmentData>();
            double cumulative = 0.0;
            foreach (SegmentData segment in segments)
            {
                if (segment.DistanceM.HasValue)
                {
                    analysedSegments.Add(segment);
                    cumulative += segment.DistanceM.Value;
                }
            }

            NetMovementData net = null;
            if (periods.Count >= 2)
            {
                // First and last entries of centroid_track (only periods with a centroid).
                PeriodData first = null;
                PeriodData last = null;
                foreach (PeriodData period in periods)
                {
                    if (period.Centroid == null) continue;
                    if (first == null) first = period;
                    last = period;
                }
                if (first != null && last != null && !ReferenceEquals(first, last))
                {
                    double dx = last.Centroid.Value.X - first.Centroid.Value.X;
                    double dy = last.Centroid.Value.Y - first.Centroid.Value.Y;
                    double distance = Hypot(dx, dy);
                    long duration = last.Year - first.Year;
                    net = new NetMovementData
                    {
                        FromYear = first.Year,
                        ToYear = last.Year,
                        Dx = dx,
                        Dy = dy,
                        DistanceM = distance,
                        DistanceKm = distance * KmPerM,
                        AzimuthDeg = MigrationAzimuth(dx, dy),
                        DurationYears = duration,
                        VelocityKmPerYear = duration > 0 ? distance * KmPerM / duration : (double?)null,
                    };
                }
            }

            var migration = new MigrationData
            {
                Segments = segments,
                Net = net,
                CumulativeDistanceM = cumulative,
                CumulativeDistanceKm = cumulative * KmPerM,
                AnalysedSegmentCount = analysedSegments.Count,
            };

            var sdePeriods = new List<EllipseData>();
            foreach (SnapshotRecord record in records)
            {
                if (record.Moments == null || record.Moments.Count < 2) continue;
                EllipseData ellipse = BuildEllipse(record.Moments, vertices);
                ellipse.Year = record.Year;
                sdePeriods.Add(ellipse);
            }

            KdeData kde = null;
            if (bandwidth.HasValue)
            {
                var sampleRecords = new List<SnapshotRecord>();
                foreach (SnapshotRecord record in records)
                {
                    if (record.Xs != null && record.Xs.Length > 0)
                        sampleRecords.Add(record);
                }
                double[] commonBbox = sampleRecords.Count > 0
                    ? CommonKdeBbox(sampleRecords, bandwidth.Value)
                    : null;
                var kdePeriods = new List<KdePeriodData>();
                if (sampleRecords.Count > 0 && commonBbox != null)
                {
                    foreach (SnapshotRecord record in records)
                    {
                        if (record.Xs == null || record.Xs.Length == 0 || record.TotalValue <= 0)
                            continue;
                        KdePeriodData metadata = GaussianKdeGrid(
                            record.Xs, record.Ys, record.Ws,
                            bandwidth.Value, gridSize, commonBbox, includeMatrix);
                        metadata.Year = record.Year;
                        metadata.Geotiff = null;
                        kdePeriods.Add(metadata);
                    }
                }
                kdePeriods.Sort((left, right) => left.Year.CompareTo(right.Year));
                if (kdePeriods.Count > 0)
                {
                    kde = new KdeData
                    {
                        BandwidthM = bandwidth.Value,
                        GridSize = gridSize,
                        Periods = kdePeriods,
                    };
                }
            }

            bool anyPositive = false;
            foreach (PeriodData period in periods)
            {
                if (period.TotalValue > 0) { anyPositive = true; break; }
            }
            if (!anyPositive)
            {
                throw new SpatialEvolutionException(
                    "no period carries positive weight; check min_value/unit_scale or the input values");
            }

            string effectiveCrs = crsDefinition; // no raster/vector source SRS in pure C# mode
            var parameters = new ParametersData
            {
                MinValue = minimum,
                UnitScale = scale,
                WeightField = weightField,
                KdeBandwidthM = bandwidth,
                KdeGridSize = gridSize,
                IncludeKdeMatrix = includeMatrix,
                EllipseVertices = vertices,
                OutputDir = outputPath,
                Crs = crsDefinition,
            };

            var baseline = new BaselineData
            {
                Year = periods[0].Year,
                TotalValue = periods[0].TotalValue,
                TotalAreaKm2 = periods[0].TotalAreaKm2,
                ObservationCount = periods[0].ObservationCount,
            };

            JsonObject outputs = null;
            if (outputPath != null)
            {
                var kdeGridPaths = new List<string>();
                bool wroteKde = false;
                if (kde != null)
                {
                    foreach (KdePeriodData period in kde.Periods)
                    {
                        string path = Path.Combine(
                            outputPath,
                            "kde_" + period.Year.ToString(CultureInfo.InvariantCulture) + ".json");
                        try
                        {
                            JsonObject gridPayload = period.ToJsonObject(false, true, true);
                            WriteJsonFile(path, gridPayload);
                            kdeGridPaths.Add(path);
                            wroteKde = true;
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                        {
                            warnings.Add("cannot write KDE grid JSON " + path + ": " + ex.Message);
                        }
                    }
                }

                outputs = new JsonObject();
                var writtenVectorNames = new List<string>();

                string centroidsPath = ExportCentroids(outputPath, periods, effectiveCrs);
                outputs["centroids"] = centroidsPath == null ? null : JsonValue.Create(centroidsPath);
                if (centroidsPath != null) writtenVectorNames.Add("centroids.geojson");

                string trackPath = ExportCentroidTrack(outputPath, segments, effectiveCrs);
                outputs["centroid_track"] = trackPath == null ? null : JsonValue.Create(trackPath);
                if (trackPath != null) writtenVectorNames.Add("centroid_track.geojson");

                string sdePath = ExportSdeEllipses(outputPath, sdePeriods, effectiveCrs);
                outputs["sde_all_years"] = sdePath == null ? null : JsonValue.Create(sdePath);
                if (sdePath != null) writtenVectorNames.Add("sde_all_years.geojson");

                outputs["vector_warning"] = null;
                outputs["output_dir"] = JsonValue.Create(outputPath);
                outputs["evolution_summary"] = JsonValue.Create(
                    Path.Combine(outputPath, "evolution_summary.json"));

                // No GDAL => no GeoTIFF can be produced; fallback JSON grids are listed
                // under kde_grids instead.
                outputs["kde_geotiffs"] = new JsonArray();
                kdeGridPaths.Sort(StringComparer.Ordinal);
                var gridsArray = new JsonArray();
                foreach (string path in kdeGridPaths)
                    gridsArray.Add(JsonValue.Create(path));
                outputs["kde_grids"] = gridsArray;

                if (writtenVectorNames.Count > 0)
                {
                    warnings.Add(
                        "pure C# backend has no OGR/GDAL: " + string.Join(", ", writtenVectorNames)
                        + " written as GeoJSON instead of ESRI Shapefile");
                }
                if (wroteKde)
                {
                    warnings.Add(
                        "pure C# backend has no GDAL: KDE grids are written as JSON density grids "
                        + "(.json, listed in outputs.kde_grids) instead of GeoTIFF");
                }

                // Python writes evolution_summary.json while result['warnings'] is still empty.
                JsonObject summary = BuildResultJson(
                    parameters, baseline, periods, migration, sdePeriods, kde,
                    outputs, new List<string>(), true);
                WriteJsonFile(
                    Path.Combine(outputPath, "evolution_summary.json"), summary);
            }

            List<string> uniqueWarnings = Deduplicate(warnings);
            return BuildResultJson(
                parameters, baseline, periods, migration, sdePeriods, kde,
                outputs, uniqueWarnings, false);
        }

        // ----------------------------------------------------------------------------------------
        // Validation / parsing helpers
        // ----------------------------------------------------------------------------------------
        private static bool IsNullNode(JsonNode node)
        {
            return node == null || node.GetValueKind() == JsonValueKind.Null;
        }

        private static string Repr(JsonNode node)
        {
            if (node == null) return "None";
            try { return node.ToJsonString(); }
            catch { return Convert.ToString(node, CultureInfo.InvariantCulture); }
        }

        private static SpatialEvolutionException Error(string message)
        {
            return new SpatialEvolutionException(message);
        }

        private static bool TryParseDoubleNode(JsonNode node, out double value)
        {
            value = double.NaN;
            if (node == null) return false;
            if (node.GetValueKind() != JsonValueKind.Number) return false;
            if (node is JsonValue jsonValue)
            {
                try
                {
                    value = jsonValue.GetValue<double>();
                    return true;
                }
                catch (Exception)
                {
                    // Fall through to the textual JSON parse for CLR-backed numeric values.
                }
            }
            try
            {
                string text = node.ToJsonString();
                using (JsonDocument document = JsonDocument.Parse(text))
                {
                    if (document.RootElement.ValueKind != JsonValueKind.Number) return false;
                    value = document.RootElement.GetDouble();
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static double FiniteNumber(JsonNode node, string name)
        {
            if (node == null || node.GetValueKind() != JsonValueKind.Number
                || !TryParseDoubleNode(node, out double value)
                || !double.IsFinite(value))
            {
                throw Error(name + " must be a finite number, got " + Repr(node));
            }
            return value;
        }

        private static bool TryIntegerNode(JsonNode node, out long value)
        {
            value = 0;
            if (node == null || node.GetValueKind() != JsonValueKind.Number) return false;
            if (!TryParseDoubleNode(node, out double number)) return false;
            if (!double.IsFinite(number) || Math.Truncate(number) != number) return false;
            if (number < -9.2233720368547758E18 || number > 9.2233720368547758E18) return false;
            value = (long)number;
            return true;
        }

        private static long IntegerWithBounds(JsonNode node, string name, long? minimum, long? maximum)
        {
            if (!TryIntegerNode(node, out long value))
                throw Error(name + " must be an integer, got " + Repr(node));
            if (minimum.HasValue && value < minimum.Value)
                throw Error(name + " must be >= " + minimum.Value.ToString(CultureInfo.InvariantCulture));
            if (maximum.HasValue && value > maximum.Value)
                throw Error(name + " must be <= " + maximum.Value.ToString(CultureInfo.InvariantCulture));
            return value;
        }

        private static string StringNodeValue(JsonNode node, string name)
        {
            if (node == null || node.GetValueKind() != JsonValueKind.String)
                throw Error(name + " must be a non-empty string");
            if (node is JsonValue jsonValue)
            {
                try { return jsonValue.GetValue<string>(); }
                catch (Exception) { }
            }
            try
            {
                string text = node.ToJsonString();
                using (JsonDocument document = JsonDocument.Parse(text))
                {
                    if (document.RootElement.ValueKind == JsonValueKind.String)
                        return document.RootElement.GetString();
                }
            }
            catch (Exception) { }
            throw Error(name + " must be a non-empty string");
        }

        private static string NonEmptyText(JsonNode node, string name)
        {
            string text = StringNodeValue(node, name);
            string stripped = text.Trim();
            if (stripped.Length == 0)
                throw Error(name + " must be a non-empty string");
            return stripped;
        }

        private static string PythonStringNode(JsonNode node, string name)
        {
            if (node == null) return "None";
            JsonValueKind kind = node.GetValueKind();
            if (kind == JsonValueKind.String) return StringNodeValue(node, name);
            if (kind == JsonValueKind.True) return "True";
            if (kind == JsonValueKind.False) return "False";
            if (kind == JsonValueKind.Number) return node.ToJsonString();
            return node.ToJsonString();
        }

        private static bool PythonTruthy(JsonNode node)
        {
            if (node == null) return false;
            switch (node.GetValueKind())
            {
                case JsonValueKind.Null: return false;
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                case JsonValueKind.Number:
                    return TryParseDoubleNode(node, out double number) && number != 0.0;
                case JsonValueKind.String:
                    try { return StringNodeValue(node, "value").Length > 0; }
                    catch (Exception) { return false; }
                case JsonValueKind.Array:
                    return ((JsonArray)node).Count > 0;
                case JsonValueKind.Object:
                    return ((JsonObject)node).Count > 0;
                default:
                    return true;
            }
        }

        private static string ExpandUser(string path)
        {
            if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal)
                || path.StartsWith("~\\", StringComparison.Ordinal))
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(home))
                {
                    if (path.Length <= 1) return home;
                    return Path.Combine(home, path.Substring(2));
                }
            }
            return path;
        }

        private static double[] ParsePointSamples(JsonNode pointsNode, string name)
        {
            if (pointsNode == null || pointsNode.GetValueKind() != JsonValueKind.Array)
                throw Error(name + " must be a non-empty array of points");
            var points = (JsonArray)pointsNode;
            if (points.Count == 0)
                throw Error(name + " must be a non-empty array of points");

            var xs = new List<double>();
            var ys = new List<double>();
            var ws = new List<double>();
            for (int index = 0; index < points.Count; index++)
            {
                JsonNode item = points[index];
                string itemName = name + "[" + index.ToString(CultureInfo.InvariantCulture) + "]";
                JsonNode xNode;
                JsonNode yNode;
                JsonNode weightNode = null;
                bool hasWeight = false;

                if (item is JsonObject mapping)
                {
                    if (!mapping.TryGetPropertyValue("x", out xNode)
                        || !mapping.TryGetPropertyValue("y", out yNode))
                    {
                        throw Error(itemName + " must provide x and y");
                    }
                    if (mapping.TryGetPropertyValue("weight", out weightNode))
                        hasWeight = true;
                }
                else if (item is JsonArray pair)
                {
                    if (pair.Count != 2 && pair.Count != 3)
                        throw Error(itemName + " must be [x, y] or [x, y, weight]");
                    xNode = pair[0];
                    yNode = pair[1];
                    if (pair.Count == 3)
                    {
                        weightNode = pair[2];
                        hasWeight = true;
                    }
                }
                else
                {
                    throw Error(itemName + " must be a coordinate pair or a mapping");
                }

                double xValue = FiniteNumber(xNode, itemName + ".x");
                double yValue = FiniteNumber(yNode, itemName + ".y");
                double weightValue = hasWeight
                    ? FiniteNumber(weightNode, itemName + ".weight")
                    : 1.0;
                if (weightValue < 0)
                    throw Error(itemName + ".weight must be non-negative");

                xs.Add(xValue);
                ys.Add(yValue);
                ws.Add(weightValue);
            }

            // Pack into one flat double[] per snapshot record via a wrapper array:
            // callers expect separate xs/ys/ws arrays, so return a single array with
            // a temporary holder is not possible; use the tuple-free static holder.
            return PackSamples(xs.ToArray(), ys.ToArray(), ws.ToArray());
        }

        // ParsePointSamples needs to return three arrays while staying a pure helper;
        // use an out-free packing convention: every triple-length chunk is (xs,ys,ws)
        // stored by PackSamples as a flat concatenation, unpacked by UnpackSamples.
        private static double[] PackSamples(double[] xs, double[] ys, double[] ws)
        {
            double[] packed = new double[xs.Length + ys.Length + ws.Length];
            Array.Copy(xs, 0, packed, 0, xs.Length);
            Array.Copy(ys, 0, packed, xs.Length, ys.Length);
            Array.Copy(ws, 0, packed, xs.Length + ys.Length, ws.Length);
            return packed;
        }

        private static void UnpackSamples(double[] packed, out double[] xs, out double[] ys, out double[] ws)
        {
            int n = packed.Length / 3;
            xs = new double[n];
            ys = new double[n];
            ws = new double[n];
            Array.Copy(packed, 0, xs, 0, n);
            Array.Copy(packed, n, ys, 0, n);
            Array.Copy(packed, 2 * n, ws, 0, n);
        }

        private static List<SnapshotInput> NormaliseSnapshots(JsonNode snapshotsNode, string defaultWeightField)
        {
            if (snapshotsNode == null || snapshotsNode.GetValueKind() != JsonValueKind.Array)
                throw Error("snapshots must be a non-empty array");
            var snapshots = (JsonArray)snapshotsNode;
            if (snapshots.Count == 0)
                throw Error("snapshots must be a non-empty array");

            var normalised = new List<SnapshotInput>();
            for (int index = 0; index < snapshots.Count; index++)
            {
                string label = "snapshots[" + index.ToString(CultureInfo.InvariantCulture) + "]";
                JsonObject item = snapshots[index] as JsonObject;
                if (item == null)
                    throw Error(label + " must be an object");
                JsonNode yearNode;
                if (!item.TryGetPropertyValue("year", out yearNode))
                    throw Error(label + " is missing required field: year");
                long year = IntegerWithBounds(yearNode, label + ".year", null, null);

                string kind = null;
                int kindCount = 0;
                JsonNode kindNode = null;
                string[] keys = { "raster_path", "points", "vector_path" };
                foreach (string key in keys)
                {
                    if (item.TryGetPropertyValue(key, out JsonNode value) && !IsNullNode(value))
                    {
                        kindCount++;
                        if (kind == null)
                        {
                            kind = key;
                            kindNode = value;
                        }
                    }
                }
                if (kindCount != 1)
                    throw Error(label + " must provide exactly one of raster_path, points or vector_path");

                JsonNode weightFieldNode = null;
                if (item.TryGetPropertyValue("weight_field", out JsonNode wfNode) && PythonTruthy(wfNode))
                    weightFieldNode = wfNode;

                var record = new SnapshotInput
                {
                    Year = year,
                    Kind = kind,
                    WeightField = defaultWeightField,
                };

                if (kind == "raster_path" || kind == "vector_path")
                {
                    string text = NonEmptyText(kindNode, label + "." + kind);
                    string path = ExpandUser(text);
                    if (!File.Exists(path))
                        throw Error(label + "." + kind + " does not exist: " + path);
                    if (kind == "raster_path") record.RasterPath = path;
                    else record.VectorPath = path;
                }
                else
                {
                    record.PackedPoints = ParsePointSamples(kindNode, label + ".points");
                }

                if (weightFieldNode != null)
                    record.WeightField = NonEmptyText(weightFieldNode, label + ".weight_field");

                normalised.Add(record);
            }

            normalised.Sort((left, right) => left.Year.CompareTo(right.Year));
            for (int index = 1; index < normalised.Count; index++)
            {
                if (normalised[index - 1].Year == normalised[index].Year)
                {
                    throw Error(
                        "duplicate snapshot year " + normalised[index].Year.ToString(CultureInfo.InvariantCulture)
                        + "; each period must be unique");
                }
            }
            return normalised;
        }

        // ----------------------------------------------------------------------------------------
        // Snapshot analysis (points)
        // ----------------------------------------------------------------------------------------
        private static SnapshotRecord AnalyzePointSnapshot(
            SnapshotInput snapshot, double? minimum, double scale)
        {
            UnpackSamples(snapshot.PackedPoints, out double[] rawXs, out double[] rawYs, out double[] rawWs);
            int pointCount = rawXs.Length;

            var keptX = new List<double>();
            var keptY = new List<double>();
            var keptW = new List<double>();
            for (int index = 0; index < rawXs.Length; index++)
            {
                bool keep = rawWs[index] > 0.0;
                if (minimum.HasValue) keep = keep && rawWs[index] >= minimum.Value;
                if (!keep) continue;
                keptX.Add(rawXs[index]);
                keptY.Add(rawYs[index]);
                keptW.Add(rawWs[index] * scale);
            }
            double[] xs = keptX.ToArray();
            double[] ys = keptY.ToArray();
            double[] ws = keptW.ToArray();

            double totalValue = Sum(ws);
            Moments moments = totalValue > 0 ? MomentsFromSamples(xs, ys, ws) : null;
            Point2? centroid = null;
            if (moments != null)
                centroid = new Point2 { X = moments.MeanX, Y = moments.MeanY };

            double areaM2 = xs.Length >= 3 ? ConvexHullArea(xs, ys) : 0.0;
            double bboxArea = 0.0;
            if (xs.Length >= 2)
            {
                double minX = xs[0], maxX = xs[0];
                double minY = ys[0], maxY = ys[0];
                for (int index = 1; index < xs.Length; index++)
                {
                    if (xs[index] < minX) minX = xs[index];
                    if (xs[index] > maxX) maxX = xs[index];
                    if (ys[index] < minY) minY = ys[index];
                    if (ys[index] > maxY) maxY = ys[index];
                }
                bboxArea = (maxX - minX) * (maxY - minY);
            }

            return new SnapshotRecord
            {
                Year = snapshot.Year,
                Mode = "points",
                Source = null,
                WeightField = snapshot.WeightField,
                ObservationCount = xs.Length,
                PointCount = pointCount,
                BboxAreaKm2 = bboxArea * 1e-6,
                TotalValue = totalValue,
                TotalAreaKm2 = areaM2 * 1e-6,
                CoverageRatio = bboxArea > 0 ? areaM2 / bboxArea : 0.0,
                Centroid = centroid,
                Xs = xs,
                Ys = ys,
                Ws = ws,
                Moments = moments,
            };
        }

        // ----------------------------------------------------------------------------------------
        // Weighted moments / centroids / SDE
        // ----------------------------------------------------------------------------------------
        private static Moments MomentsFromSamples(double[] xs, double[] ys, double[] ws)
        {
            if (xs.Length != ys.Length || xs.Length != ws.Length)
                throw Error("xs, ys and weights must have equal length");
            double total = Sum(ws);
            if (total <= 0) return null;
            double sumX = 0.0, sumY = 0.0;
            for (int index = 0; index < ws.Length; index++)
            {
                sumX += xs[index] * ws[index];
                sumY += ys[index] * ws[index];
            }
            double meanX = sumX / total;
            double meanY = sumY / total;
            double cxx = 0.0, cyy = 0.0, cxy = 0.0;
            for (int index = 0; index < ws.Length; index++)
            {
                double dx = xs[index] - meanX;
                double dy = ys[index] - meanY;
                cxx += ws[index] * dx * dx;
                cyy += ws[index] * dy * dy;
                cxy += ws[index] * dx * dy;
            }
            cxx /= total;
            cyy /= total;
            cxy /= total;
            return new Moments
            {
                Count = ws.Length,
                TotalWeight = total,
                MeanX = meanX,
                MeanY = meanY,
                Cxx = Math.Max(cxx, 0.0),
                Cyy = Math.Max(cyy, 0.0),
                Cxy = cxy,
            };
        }

        private static double MigrationAzimuth(double dx, double dy)
        {
            // Validate finiteness like the Python helper.
            if (!double.IsFinite(dx))
                throw Error("dx must be a finite number, got " + dx.ToString(CultureInfo.InvariantCulture));
            if (!double.IsFinite(dy))
                throw Error("dy must be a finite number, got " + dy.ToString(CultureInfo.InvariantCulture));
            if (dx == 0.0 && dy == 0.0) return 0.0;
            return PositiveMod(Math.Atan2(dx, dy) * (180.0 / Math.PI), 360.0);
        }

        private static double PositiveMod(double value, double divisor)
        {
            double result = value % divisor;
            if (result < 0) result += divisor;
            return result;
        }

        private static double Hypot(double x, double y)
        {
            double ax = Math.Abs(x);
            double ay = Math.Abs(y);
            if (ax < ay)
            {
                double swap = ax;
                ax = ay;
                ay = swap;
            }
            if (ax == 0.0) return 0.0;
            double ratio = ay / ax;
            return ax * Math.Sqrt(1.0 + ratio * ratio);
        }

        private static double ConvexHullArea(double[] xs, double[] ys)
        {
            if (xs.Length != ys.Length)
                throw Error("xs and ys must be non-empty arrays of equal length");
            var unique = new SortedSet<(double X, double Y)>();
            for (int index = 0; index < xs.Length; index++)
                unique.Add((xs[index], ys[index]));
            if (unique.Count < 3) return 0.0;

            var points = new List<(double X, double Y)>(unique);
            Func<(double X, double Y), (double X, double Y), (double X, double Y), double> cross =
                (origin, first, second) =>
                    (first.X - origin.X) * (second.Y - origin.Y)
                    - (first.Y - origin.Y) * (second.X - origin.X);

            var lower = new List<(double X, double Y)>();
            foreach (var point in points)
            {
                while (lower.Count >= 2
                       && cross(lower[lower.Count - 2], lower[lower.Count - 1], point) <= 0)
                {
                    lower.RemoveAt(lower.Count - 1);
                }
                lower.Add(point);
            }
            var upper = new List<(double X, double Y)>();
            for (int index = points.Count - 1; index >= 0; index--)
            {
                var point = points[index];
                while (upper.Count >= 2
                       && cross(upper[upper.Count - 2], upper[upper.Count - 1], point) <= 0)
                {
                    upper.RemoveAt(upper.Count - 1);
                }
                upper.Add(point);
            }
            var hull = new List<(double X, double Y)>();
            for (int index = 0; index < lower.Count - 1; index++) hull.Add(lower[index]);
            for (int index = 0; index < upper.Count - 1; index++) hull.Add(upper[index]);
            if (hull.Count < 3) return 0.0;

            double area = 0.0;
            for (int index = 0; index < hull.Count; index++)
            {
                var first = hull[index];
                var second = hull[(index + 1) % hull.Count];
                area += first.X * second.Y - second.X * first.Y;
            }
            return Math.Abs(area) * 0.5;
        }

        private static EllipseData BuildEllipse(Moments moments, int vertexCount)
        {
            double cxx = moments.Cxx;
            double cyy = moments.Cyy;
            double cxy = moments.Cxy;

            // Analytic symmetric 2x2 eigendecomposition, ascending eigenvalues like
            // numpy.linalg.eigh.  The orientation angle solves the major axis.
            double discriminant = Math.Sqrt((cxx - cyy) * (cxx - cyy) + 4.0 * cxy * cxy);
            double lambdaMajor = Math.Max((cxx + cyy + discriminant) * 0.5, 0.0);
            double lambdaMinor = Math.Max((cxx + cyy - discriminant) * 0.5, 0.0);
            double angleFromEast = 0.5 * Math.Atan2(2.0 * cxy, cxx - cyy);

            double semiMajor = Math.Sqrt(lambdaMajor);
            double semiMinor = Math.Sqrt(lambdaMinor);
            double flattening = semiMajor <= 0 ? 0.0 : 1.0 - semiMinor / semiMajor;

            // numpy.linalg.eigh returns an arbitrary eigenvector sign; for symmetric 2x2
            // matrices with non-negative diagonal (covariances) LAPACK chooses the sign
            // below.  Matching it keeps rotation_deg_from_east_ccw identical to Python;
            // the ellipse geometry (azimuth mod 180, ring) is unaffected either way.
            double majorAngle = angleFromEast;
            bool numpySignPositive = cxy == 0.0 || (cxy > 0.0 && cxx <= cyy);
            if (!numpySignPositive)
                majorAngle = angleFromEast >= 0.0 ? angleFromEast - Math.PI : angleFromEast + Math.PI;
            double rotationDegFromEastCcw = majorAngle * (180.0 / Math.PI);
            double azimuth = PositiveMod(90.0 - rotationDegFromEastCcw, 180.0);

            List<Point2> ring = SdeEllipseRing(
                moments.MeanX, moments.MeanY, semiMajor, semiMinor, azimuth, vertexCount);

            return new EllipseData
            {
                Center = new Point2 { X = moments.MeanX, Y = moments.MeanY },
                SemiMajorM = semiMajor,
                SemiMinorM = semiMinor,
                SemiMajorKm = semiMajor * KmPerM,
                SemiMinorKm = semiMinor * KmPerM,
                AzimuthDeg = azimuth,
                RotationDegFromEastCcw = rotationDegFromEastCcw,
                Flattening = flattening,
                CovarianceXx = cxx,
                CovarianceYy = cyy,
                CovarianceXy = cxy,
                VertexCount = vertexCount,
                Ring = ring,
            };
        }

        private static List<Point2> SdeEllipseRing(
            double centerX, double centerY, double semiMajor, double semiMinor,
            double azimuthDeg, int vertexCount)
        {
            if (!double.IsFinite(centerX))
                throw Error("center_x must be a finite number, got " + ReprNumber(centerX));
            if (!double.IsFinite(centerY))
                throw Error("center_y must be a finite number, got " + ReprNumber(centerY));
            if (!double.IsFinite(semiMajor) || !double.IsFinite(semiMinor))
                throw Error("SDE semi-axes must be finite");
            if (semiMajor < 0 || semiMinor < 0)
                throw Error("SDE semi-axes must be non-negative");
            if (!double.IsFinite(azimuthDeg))
                throw Error("azimuth_deg must be a finite number, got " + ReprNumber(azimuthDeg));
            if (vertexCount < 4 || vertexCount > MaxEllipseVertices)
                throw Error("vertex_count must be between 4 and " + MaxEllipseVertices);

            double angle = (90.0 - azimuthDeg) * (Math.PI / 180.0);
            double cosAngle = Math.Cos(angle);
            double sinAngle = Math.Sin(angle);
            double step = 2.0 * Math.PI / vertexCount;

            var ring = new List<Point2>(vertexCount + 1);
            for (int index = 0; index < vertexCount; index++)
            {
                double theta = index * step;
                double major = semiMajor * Math.Cos(theta);
                double minor = semiMinor * Math.Sin(theta);
                ring.Add(new Point2
                {
                    X = centerX + major * cosAngle - minor * sinAngle,
                    Y = centerY + major * sinAngle + minor * cosAngle,
                });
            }
            ring.Add(new Point2 { X = ring[0].X, Y = ring[0].Y });
            return ring;
        }

        private static string ReprNumber(double value)
        {
            if (double.IsNaN(value)) return "nan";
            if (double.IsPositiveInfinity(value)) return "inf";
            if (double.IsNegativeInfinity(value)) return "-inf";
            return value.ToString("R", CultureInfo.InvariantCulture);
        }

        // ----------------------------------------------------------------------------------------
        // NumPy-only 2-D Gaussian KDE (separable 1-D convolution)
        // ----------------------------------------------------------------------------------------
        private static double[] GaussianKernel(double sigmaPixels, int maxRadius)
        {
            double sigma = Math.Max(sigmaPixels, 1e-12);
            double rawRadius = Math.Ceiling(KdeSigmaTruncation * sigma);
            int maxR = Math.Max(1, maxRadius);
            int radius = rawRadius >= maxR ? maxR : (int)rawRadius;
            radius = Math.Max(1, Math.Min(radius, maxR));

            int length = 2 * radius + 1;
            var kernel = new double[length];
            for (int index = 0; index < length; index++)
            {
                double offset = index - radius;
                double scaled = offset / sigma;
                kernel[index] = Math.Exp(-0.5 * scaled * scaled);
            }
            double total = Sum(kernel);
            if (total > 0)
            {
                for (int index = 0; index < kernel.Length; index++)
                    kernel[index] /= total;
            }
            return kernel;
        }

        private static double[] Smooth2D(double[] grid, int rows, int cols, double[] kernel)
        {
            int pad = kernel.Length / 2;
            int r2 = rows + 2 * pad;
            int c2 = cols + 2 * pad;
            var padded = new double[r2 * c2];
            for (int row = 0; row < rows; row++)
            {
                int srcBase = row * cols;
                int dstBase = (row + pad) * c2 + pad;
                for (int col = 0; col < cols; col++)
                    padded[dstBase + col] = grid[srcBase + col];
            }

            int kernelLength = kernel.Length;
            // Horizontal convolution (axis 1), np.convolve(..., mode='same').
            var horizontal = new double[r2 * c2];
            for (int row = 0; row < r2; row++)
            {
                int baseRow = row * c2;
                for (int col = 0; col < c2; col++)
                {
                    int fullIndex = col + pad;
                    int qMin = Math.Max(0, fullIndex - (c2 - 1));
                    int qMax = Math.Min(kernelLength - 1, fullIndex);
                    double sum = 0.0;
                    for (int q = qMin; q <= qMax; q++)
                        sum += padded[baseRow + (fullIndex - q)] * kernel[q];
                    horizontal[baseRow + col] = sum;
                }
            }

            // Vertical convolution (axis 0).
            var vertical = new double[r2 * c2];
            for (int row = 0; row < r2; row++)
            {
                int fullIndex = row + pad;
                int qMin = Math.Max(0, fullIndex - (r2 - 1));
                int qMax = Math.Min(kernelLength - 1, fullIndex);
                for (int col = 0; col < c2; col++)
                {
                    double sum = 0.0;
                    for (int q = qMin; q <= qMax; q++)
                        sum += horizontal[(fullIndex - q) * c2 + col] * kernel[q];
                    vertical[row * c2 + col] = sum;
                }
            }

            var density = new double[rows * cols];
            for (int row = 0; row < rows; row++)
            {
                int srcBase = (row + pad) * c2 + pad;
                int dstBase = row * cols;
                for (int col = 0; col < cols; col++)
                    density[dstBase + col] = vertical[srcBase + col];
            }
            return density;
        }

        private static KdePeriodData GaussianKdeGrid(
            double[] xs, double[] ys, double[] weights,
            double bandwidth, int gridSize, double[] bbox, bool includeMatrix)
        {
            if (xs == null || ys == null || xs.Length == 0 || xs.Length != ys.Length)
                throw Error("xs and ys must be non-empty arrays of equal length");
            for (int index = 0; index < xs.Length; index++)
            {
                if (!double.IsFinite(xs[index]) || !double.IsFinite(ys[index]))
                    throw Error("xs and ys must be finite");
            }

            double[] ws;
            if (weights == null)
            {
                ws = new double[xs.Length];
                for (int index = 0; index < ws.Length; index++) ws[index] = 1.0;
            }
            else
            {
                if (weights.Length != xs.Length)
                    throw Error("weights must match xs/ys length");
                ws = weights;
                for (int index = 0; index < ws.Length; index++)
                {
                    if (!double.IsFinite(ws[index]))
                        throw Error("weights must be finite");
                    if (ws[index] < 0)
                        throw Error("weights must be non-negative");
                }
            }

            double totalWeight = Sum(ws);
            if (totalWeight <= 0)
                throw Error("the KDE point set carries no positive weight");
            if (!double.IsFinite(bandwidth))
                throw Error("bandwidth must be a finite number, got " + ReprNumber(bandwidth));
            if (bandwidth <= 0)
                throw Error("bandwidth must be positive");
            if (gridSize < 2 || gridSize > MaxKdeGridSize)
                throw Error("grid_size must be between 2 and " + MaxKdeGridSize);

            double xmin, ymin, xmax, ymax;
            if (bbox == null)
            {
                double margin = KdeSigmaTruncation * bandwidth;
                xmin = Min(xs) - margin;
                xmax = Max(xs) + margin;
                ymin = Min(ys) - margin;
                ymax = Max(ys) + margin;
            }
            else
            {
                if (bbox.Length != 4)
                    throw Error("bbox must be [xmin, ymin, xmax, ymax]");
                xmin = bbox[0];
                ymin = bbox[1];
                xmax = bbox[2];
                ymax = bbox[3];
                if (!(xmin < xmax && ymin < ymax))
                    throw Error("bbox must satisfy xmin < xmax and ymin < ymax");
            }

            double spanX = xmax - xmin;
            double spanY = ymax - ymin;
            double cell = Math.Max(spanX, spanY) / gridSize;
            if (!double.IsFinite(cell) || cell <= 0)
                throw Error("cannot derive a positive KDE cell size from bbox");

            int cols = Math.Max(1, (int)Math.Ceiling(spanX / cell - 1e-12));
            int rows = Math.Max(1, (int)Math.Ceiling(spanY / cell - 1e-12));
            var gridBbox = new double[]
            {
                xmin, ymin, xmin + cols * cell, ymin + rows * cell,
            };

            var grid = new double[rows * cols];
            for (int index = 0; index < xs.Length; index++)
            {
                double colValue = Math.Floor((xs[index] - xmin) / cell);
                int colIndex;
                if (!(colValue > 0.0)) colIndex = 0;
                else if (colValue >= cols) colIndex = cols - 1;
                else colIndex = (int)colValue;

                double rowValue = Math.Floor((ys[index] - ymin) / cell);
                int rowIndex;
                if (!(rowValue > 0.0)) rowIndex = 0;
                else if (rowValue >= rows) rowIndex = rows - 1;
                else rowIndex = (int)rowValue;

                grid[rowIndex * cols + colIndex] += ws[index];
            }

            double sigmaPixels = bandwidth / cell;
            double[] kernel = GaussianKernel(sigmaPixels, Math.Max(rows, cols));
            double[] density = Smooth2D(grid, rows, cols, kernel);
            double densitySum = Sum(density);
            if (densitySum > 0)
            {
                double factor = totalWeight / densitySum;
                for (int index = 0; index < density.Length; index++)
                    density[index] *= factor;
            }

            var geotransform = new double[]
            {
                gridBbox[0], cell, 0.0, gridBbox[3], 0.0, -cell,
            };

            return DensityMetadata(
                density, rows, cols, gridBbox, cell, bandwidth, sigmaPixels,
                kernel.Length / 2, totalWeight, geotransform, "points", includeMatrix);
        }

        private static KdePeriodData DensityMetadata(
            double[] density, int rows, int cols, double[] bbox, double cell,
            double bandwidth, double sigmaPixels, int kernelRadius, double totalWeight,
            double[] geotransform, string sourceKind, bool includeMatrix)
        {
            int cellCount = rows * cols;
            double densitySum = Sum(density);
            double maxDensity = 0.0;
            if (density.Length > 0)
            {
                maxDensity = density[0];
                for (int index = 1; index < density.Length; index++)
                {
                    if (density[index] > maxDensity) maxDensity = density[index];
                }
            }

            bool hasCentroid = densitySum > 0;
            double meanX = 0.0, meanY = 0.0;
            bool hasPeak = false;
            double peakX = 0.0, peakY = 0.0, peakValue = 0.0;
            if (hasCentroid)
            {
                double sumXDot = 0.0;
                for (int col = 0; col < cols; col++)
                {
                    double colSum = 0.0;
                    for (int row = 0; row < rows; row++)
                        colSum += density[row * cols + col];
                    sumXDot += colSum * (col + 0.5);
                }
                double sumYDot = 0.0;
                for (int row = 0; row < rows; row++)
                {
                    double rowSum = 0.0;
                    for (int col = 0; col < cols; col++)
                        rowSum += density[row * cols + col];
                    sumYDot += rowSum * (row + 0.5);
                }
                meanX = bbox[0] + sumXDot / densitySum * cell;
                meanY = bbox[1] + sumYDot / densitySum * cell;

                int peakIndex = 0;
                double peakMax = density[0];
                for (int index = 1; index < density.Length; index++)
                {
                    if (density[index] > peakMax)
                    {
                        peakMax = density[index];
                        peakIndex = index;
                    }
                }
                int peakRow = peakIndex / cols;
                int peakCol = peakIndex % cols;
                hasPeak = true;
                peakX = bbox[0] + (peakCol + 0.5) * cell;
                peakY = bbox[1] + (peakRow + 0.5) * cell;
                peakValue = density[peakRow * cols + peakCol];
            }

            bool embedded = includeMatrix && cellCount <= MaxEmbeddedKdeCells;
            return new KdePeriodData
            {
                Rows = rows,
                Cols = cols,
                CellSizeM = cell,
                Bbox = bbox,
                BandwidthM = bandwidth,
                SigmaPixels = sigmaPixels,
                KernelRadiusCells = kernelRadius,
                TotalWeight = totalWeight,
                DensitySum = densitySum,
                MaxDensity = maxDensity,
                HasCentroid = hasCentroid,
                CentroidX = meanX,
                CentroidY = meanY,
                HasPeak = hasPeak,
                PeakX = peakX,
                PeakY = peakY,
                PeakValue = peakValue,
                Geotransform = geotransform,
                SourceKind = sourceKind,
                DensityEmbedded = embedded,
                Density = density,
            };
        }

        private static double[] CommonKdeBbox(List<SnapshotRecord> samples, double bandwidth)
        {
            if (samples.Count == 0) return null;
            double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
            double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
            foreach (SnapshotRecord sample in samples)
            {
                if (sample.Xs == null || sample.Xs.Length == 0) continue;
                for (int index = 0; index < sample.Xs.Length; index++)
                {
                    if (sample.Xs[index] < minX) minX = sample.Xs[index];
                    if (sample.Xs[index] > maxX) maxX = sample.Xs[index];
                    if (sample.Ys[index] < minY) minY = sample.Ys[index];
                    if (sample.Ys[index] > maxY) maxY = sample.Ys[index];
                }
            }
            if (double.IsPositiveInfinity(minX)) return null;
            double margin = KdeSigmaTruncation * bandwidth;
            return new double[] { minX - margin, minY - margin, maxX + margin, maxY + margin };
        }

        // ----------------------------------------------------------------------------------------
        // JSON result builders
        // ----------------------------------------------------------------------------------------
        private static JsonNode NumberNode(double value)
        {
            return double.IsFinite(value) ? JsonValue.Create(value) : null;
        }

        private static JsonNode NullableNumberNode(double? value)
        {
            return value.HasValue ? NumberNode(value.Value) : null;
        }

        private static JsonNode PointNode(Point2? point)
        {
            if (point == null) return null;
            return new JsonObject
            {
                ["x"] = NumberNode(point.Value.X),
                ["y"] = NumberNode(point.Value.Y),
            };
        }

        private static JsonObject BuildResultJson(
            ParametersData parameters, BaselineData baseline, List<PeriodData> periods,
            MigrationData migration, List<EllipseData> sdePeriods, KdeData kde,
            JsonObject outputs, List<string> warnings, bool summaryStyle)
        {
            var root = new JsonObject();
            root["engine"] = JsonValue.Create("spatiotemporal_evolution");
            root["version"] = JsonValue.Create(1);

            var parametersNode = new JsonObject
            {
                ["min_value"] = NullableNumberNode(parameters.MinValue),
                ["unit_scale"] = NumberNode(parameters.UnitScale),
                ["weight_field"] = parameters.WeightField == null ? null : JsonValue.Create(parameters.WeightField),
                ["kde_bandwidth_m"] = NullableNumberNode(parameters.KdeBandwidthM),
                ["kde_grid_size"] = JsonValue.Create(parameters.KdeGridSize),
                ["include_kde_matrix"] = JsonValue.Create(parameters.IncludeKdeMatrix),
                ["ellipse_vertices"] = JsonValue.Create(parameters.EllipseVertices),
                ["output_dir"] = parameters.OutputDir == null ? null : JsonValue.Create(parameters.OutputDir),
                ["crs"] = parameters.Crs == null ? null : JsonValue.Create(parameters.Crs),
            };
            root["parameters"] = parametersNode;

            root["baseline"] = new JsonObject
            {
                ["year"] = JsonValue.Create(baseline.Year),
                ["total_value"] = NumberNode(baseline.TotalValue),
                ["total_area_km2"] = NumberNode(baseline.TotalAreaKm2),
                ["observation_count"] = JsonValue.Create(baseline.ObservationCount),
            };

            var periodsArray = new JsonArray();
            foreach (PeriodData period in periods)
                periodsArray.Add(PeriodToJson(period));
            root["periods"] = periodsArray;

            var trackArray = new JsonArray();
            foreach (PeriodData period in periods)
            {
                if (period.Centroid == null) continue;
                trackArray.Add(new JsonObject
                {
                    ["year"] = JsonValue.Create(period.Year),
                    ["x"] = NumberNode(period.Centroid.Value.X),
                    ["y"] = NumberNode(period.Centroid.Value.Y),
                });
            }
            root["centroid_track"] = trackArray;

            root["migration"] = MigrationToJson(migration);
            root["sde"] = SdeToJson(sdePeriods, parameters.EllipseVertices);
            root["kde"] = KdeToJson(kde, summaryStyle);
            root["outputs"] = outputs == null ? null : JsonNode.Parse(outputs.ToJsonString());
            var warningsArray = new JsonArray();
            foreach (string warning in warnings)
                warningsArray.Add(JsonValue.Create(warning));
            root["warnings"] = warningsArray;
            return root;
        }

        private static JsonObject PeriodToJson(PeriodData period)
        {
            return new JsonObject
            {
                ["period_index"] = JsonValue.Create(period.PeriodIndex),
                ["year"] = JsonValue.Create(period.Year),
                ["mode"] = JsonValue.Create(period.Mode),
                ["source"] = period.Source == null ? null : JsonValue.Create(period.Source),
                ["weight_field"] = period.WeightField == null ? null : JsonValue.Create(period.WeightField),
                ["observation_count"] = JsonValue.Create(period.ObservationCount),
                ["point_count"] = period.PointCount.HasValue
                    ? JsonValue.Create(period.PointCount.Value) : null,
                ["valid_pixels"] = null,
                ["total_pixels"] = null,
                ["pixel_area_m2"] = null,
                ["bbox_area_km2"] = NumberNode(period.BboxAreaKm2),
                ["total_value"] = NumberNode(period.TotalValue),
                ["total_area_km2"] = NumberNode(period.TotalAreaKm2),
                ["coverage_ratio"] = NumberNode(period.CoverageRatio),
                ["expansion_ratio"] = NullableNumberNode(period.ExpansionRatio),
                ["area_expansion_ratio"] = NullableNumberNode(period.AreaExpansionRatio),
                ["centroid"] = PointNode(period.Centroid),
            };
        }

        private static JsonObject SegmentToJson(SegmentData segment)
        {
            return new JsonObject
            {
                ["from_year"] = JsonValue.Create(segment.FromYear),
                ["to_year"] = JsonValue.Create(segment.ToYear),
                ["from_centroid"] = PointNode(segment.FromCentroid),
                ["to_centroid"] = PointNode(segment.ToCentroid),
                ["dx"] = NullableNumberNode(segment.Dx),
                ["dy"] = NullableNumberNode(segment.Dy),
                ["distance_m"] = NullableNumberNode(segment.DistanceM),
                ["distance_km"] = NullableNumberNode(segment.DistanceKm),
                ["azimuth_deg"] = NullableNumberNode(segment.AzimuthDeg),
                ["duration_years"] = JsonValue.Create(segment.DurationYears),
                ["velocity_km_per_year"] = NullableNumberNode(segment.VelocityKmPerYear),
            };
        }

        private static JsonObject MigrationToJson(MigrationData migration)
        {
            var segmentsArray = new JsonArray();
            foreach (SegmentData segment in migration.Segments)
                segmentsArray.Add(SegmentToJson(segment));
            JsonObject netNode = null;
            if (migration.Net != null)
            {
                NetMovementData net = migration.Net;
                netNode = new JsonObject
                {
                    ["from_year"] = JsonValue.Create(net.FromYear),
                    ["to_year"] = JsonValue.Create(net.ToYear),
                    ["dx"] = NumberNode(net.Dx),
                    ["dy"] = NumberNode(net.Dy),
                    ["distance_m"] = NumberNode(net.DistanceM),
                    ["distance_km"] = NumberNode(net.DistanceKm),
                    ["azimuth_deg"] = NumberNode(net.AzimuthDeg),
                    ["duration_years"] = JsonValue.Create(net.DurationYears),
                    ["velocity_km_per_year"] = NullableNumberNode(net.VelocityKmPerYear),
                };
            }
            return new JsonObject
            {
                ["segments"] = segmentsArray,
                ["net"] = netNode,
                ["cumulative_distance_m"] = NumberNode(migration.CumulativeDistanceM),
                ["cumulative_distance_km"] = NumberNode(migration.CumulativeDistanceKm),
                ["analysed_segment_count"] = JsonValue.Create(migration.AnalysedSegmentCount),
            };
        }

        private static JsonObject SdeToJson(List<EllipseData> ellipses, int vertices)
        {
            var periodsArray = new JsonArray();
            foreach (EllipseData ellipse in ellipses)
                periodsArray.Add(EllipseToJson(ellipse));
            return new JsonObject
            {
                ["scale"] = JsonValue.Create("1_sigma"),
                ["description"] = JsonValue.Create("Weighted standard deviational ellipse (1 sigma, closed ring)"),
                ["vertices"] = JsonValue.Create(vertices),
                ["periods"] = periodsArray,
            };
        }

        private static JsonObject EllipseToJson(EllipseData ellipse)
        {
            var ringArray = new JsonArray();
            foreach (Point2 point in ellipse.Ring)
            {
                ringArray.Add(new JsonArray { NumberNode(point.X), NumberNode(point.Y) });
            }
            return new JsonObject
            {
                ["center"] = PointNode(ellipse.Center),
                ["semi_major_m"] = NumberNode(ellipse.SemiMajorM),
                ["semi_minor_m"] = NumberNode(ellipse.SemiMinorM),
                ["semi_major_km"] = NumberNode(ellipse.SemiMajorKm),
                ["semi_minor_km"] = NumberNode(ellipse.SemiMinorKm),
                ["azimuth_deg"] = NumberNode(ellipse.AzimuthDeg),
                ["rotation_deg_from_east_ccw"] = NumberNode(ellipse.RotationDegFromEastCcw),
                ["flattening"] = NumberNode(ellipse.Flattening),
                ["covariance"] = new JsonObject
                {
                    ["xx"] = NumberNode(ellipse.CovarianceXx),
                    ["yy"] = NumberNode(ellipse.CovarianceYy),
                    ["xy"] = NumberNode(ellipse.CovarianceXy),
                },
                ["vertex_count"] = JsonValue.Create(ellipse.VertexCount),
                ["ring"] = ringArray,
                ["year"] = JsonValue.Create(ellipse.Year),
            };
        }

        private static JsonNode KdeToJson(KdeData kde, bool summaryStyle)
        {
            if (kde == null) return null;
            var periodsArray = new JsonArray();
            foreach (KdePeriodData period in kde.Periods)
                periodsArray.Add(period.ToJsonObject(summaryStyle, false, true));
            return new JsonObject
            {
                ["bandwidth_m"] = NumberNode(kde.BandwidthM),
                ["grid_size"] = JsonValue.Create(kde.GridSize),
                ["kernel"] = JsonValue.Create("separable_1d_gaussian_numpy"),
                ["periods"] = periodsArray,
            };
        }

        // ----------------------------------------------------------------------------------------
        // Optional exports (pure C#: GeoJSON vectors + JSON summary/KDE grids)
        // ----------------------------------------------------------------------------------------
        private static string ExportCentroids(string outputDir, List<PeriodData> periods, string crs)
        {
            var features = new JsonArray();
            foreach (PeriodData period in periods)
            {
                if (period.Centroid == null) continue;
                var properties = new JsonObject
                {
                    ["year"] = JsonValue.Create(period.Year),
                    ["weight"] = NumberNode(period.TotalValue),
                    ["mode"] = JsonValue.Create(period.Mode),
                };
                var geometry = new JsonObject
                {
                    ["type"] = JsonValue.Create("Point"),
                    ["coordinates"] = Coordinate(period.Centroid.Value),
                };
                features.Add(Feature(properties, geometry));
            }
            if (features.Count == 0) return null;
            string path = Path.Combine(outputDir, "centroids.geojson");
            WriteJsonFile(path, GeoJsonCollection(features, crs));
            return path;
        }

        private static string ExportCentroidTrack(string outputDir, List<SegmentData> segments, string crs)
        {
            var features = new JsonArray();
            foreach (SegmentData segment in segments)
            {
                if (segment.FromCentroid == null || segment.ToCentroid == null) continue;
                var properties = new JsonObject
                {
                    ["from_year"] = JsonValue.Create(segment.FromYear),
                    ["to_year"] = JsonValue.Create(segment.ToYear),
                    ["dist_m"] = NumberNode(segment.DistanceM ?? 0.0),
                    ["dist_km"] = NumberNode(segment.DistanceKm ?? 0.0),
                    ["azimuth"] = NumberNode(segment.AzimuthDeg ?? 0.0),
                };
                var coordinates = new JsonArray
                {
                    Coordinate(segment.FromCentroid.Value),
                    Coordinate(segment.ToCentroid.Value),
                };
                var geometry = new JsonObject
                {
                    ["type"] = JsonValue.Create("LineString"),
                    ["coordinates"] = coordinates,
                };
                features.Add(Feature(properties, geometry));
            }
            if (features.Count == 0) return null;
            string path = Path.Combine(outputDir, "centroid_track.geojson");
            WriteJsonFile(path, GeoJsonCollection(features, crs));
            return path;
        }

        private static string ExportSdeEllipses(string outputDir, List<EllipseData> ellipses, string crs)
        {
            var features = new JsonArray();
            foreach (EllipseData ellipse in ellipses)
            {
                var properties = new JsonObject
                {
                    ["year"] = JsonValue.Create(ellipse.Year),
                    ["center_x"] = NumberNode(ellipse.Center.X),
                    ["center_y"] = NumberNode(ellipse.Center.Y),
                    ["semi_major"] = NumberNode(ellipse.SemiMajorM),
                    ["semi_minor"] = NumberNode(ellipse.SemiMinorM),
                    ["azimuth"] = NumberNode(ellipse.AzimuthDeg),
                    ["flattening"] = NumberNode(ellipse.Flattening),
                };
                List<Point2> ring = EnsureClosedCcw(ellipse.Ring);
                var ringCoordinates = new JsonArray();
                foreach (Point2 point in ring)
                    ringCoordinates.Add(Coordinate(point));
                var coordinates = new JsonArray { ringCoordinates };
                var geometry = new JsonObject
                {
                    ["type"] = JsonValue.Create("Polygon"),
                    ["coordinates"] = coordinates,
                };
                features.Add(Feature(properties, geometry));
            }
            if (features.Count == 0) return null;
            string path = Path.Combine(outputDir, "sde_all_years.geojson");
            WriteJsonFile(path, GeoJsonCollection(features, crs));
            return path;
        }

        private static JsonArray Coordinate(Point2 point)
        {
            return new JsonArray { NumberNode(point.X), NumberNode(point.Y) };
        }

        private static JsonObject Feature(JsonObject properties, JsonObject geometry)
        {
            return new JsonObject
            {
                ["type"] = JsonValue.Create("Feature"),
                ["properties"] = properties,
                ["geometry"] = geometry,
            };
        }

        private static JsonObject GeoJsonCollection(JsonArray features, string crs)
        {
            var root = new JsonObject
            {
                ["type"] = JsonValue.Create("FeatureCollection"),
            };
            if (!string.IsNullOrEmpty(crs))
            {
                root["crs"] = new JsonObject
                {
                    ["type"] = JsonValue.Create("name"),
                    ["properties"] = new JsonObject { ["name"] = JsonValue.Create(crs) },
                };
            }
            root["features"] = features;
            return root;
        }

        private static List<Point2> EnsureClosedCcw(List<Point2> ring)
        {
            var result = new List<Point2>(ring);
            if (result.Count == 0) return result;
            if (result[0].X != result[result.Count - 1].X || result[0].Y != result[result.Count - 1].Y)
                result.Add(new Point2 { X = result[0].X, Y = result[0].Y });
            double signedArea = 0.0;
            for (int index = 0; index < result.Count - 1; index++)
            {
                signedArea += result[index].X * result[index + 1].Y
                              - result[index + 1].X * result[index].Y;
            }
            if (signedArea < 0) result.Reverse();
            return result;
        }

        private static void WriteJsonFile(string path, JsonObject payload)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            string content = payload.ToJsonString(PrettyJsonOptions) + "\n";
            string fileName = Path.GetFileName(path);
            string temp = Path.Combine(
                string.IsNullOrEmpty(directory) ? "." : directory,
                "." + fileName + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".tmp");
            try
            {
                File.WriteAllText(temp, content, new UTF8Encoding(false));
                File.Move(temp, path, true);
            }
            finally
            {
                try
                {
                    if (File.Exists(temp)) File.Delete(temp);
                }
                catch (Exception) { }
            }
        }

        private static List<string> Deduplicate(List<string> values)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<string>();
            foreach (string value in values)
            {
                if (seen.Add(value)) result.Add(value);
            }
            return result;
        }

        // ----------------------------------------------------------------------------------------
        // Small numeric helpers
        // ----------------------------------------------------------------------------------------
        private static double Sum(double[] values)
        {
            double total = 0.0;
            for (int index = 0; index < values.Length; index++)
                total += values[index];
            return total;
        }

        private static double Min(double[] values)
        {
            double result = values[0];
            for (int index = 1; index < values.Length; index++)
                if (values[index] < result) result = values[index];
            return result;
        }

        private static double Max(double[] values)
        {
            double result = values[0];
            for (int index = 1; index < values.Length; index++)
                if (values[index] > result) result = values[index];
            return result;
        }

        // ----------------------------------------------------------------------------------------
        // Internal data models
        // ----------------------------------------------------------------------------------------
        private sealed class SnapshotInput
        {
            public long Year;
            public string Kind;
            public string RasterPath;
            public string VectorPath;
            public double[] PackedPoints;
            public string WeightField;
        }

        private sealed class SnapshotRecord
        {
            public long Year;
            public string Mode;
            public string Source;
            public string WeightField;
            public int ObservationCount;
            public int PointCount;
            public double BboxAreaKm2;
            public double TotalValue;
            public double TotalAreaKm2;
            public double CoverageRatio;
            public Point2? Centroid;
            public double[] Xs;
            public double[] Ys;
            public double[] Ws;
            public Moments Moments;
        }

        private sealed class Moments
        {
            public int Count;
            public double TotalWeight;
            public double MeanX;
            public double MeanY;
            public double Cxx;
            public double Cyy;
            public double Cxy;
        }

        private struct Point2
        {
            public double X;
            public double Y;
        }

        private sealed class PeriodData
        {
            public int PeriodIndex;
            public long Year;
            public string Mode;
            public string Source;
            public string WeightField;
            public int ObservationCount;
            public int? PointCount;
            public double BboxAreaKm2;
            public double TotalValue;
            public double TotalAreaKm2;
            public double CoverageRatio;
            public double? ExpansionRatio;
            public double? AreaExpansionRatio;
            public Point2? Centroid;
        }

        private sealed class SegmentData
        {
            public long FromYear;
            public long ToYear;
            public Point2? FromCentroid;
            public Point2? ToCentroid;
            public double? Dx;
            public double? Dy;
            public double? DistanceM;
            public double? DistanceKm;
            public double? AzimuthDeg;
            public long DurationYears;
            public double? VelocityKmPerYear;
        }

        private sealed class NetMovementData
        {
            public long FromYear;
            public long ToYear;
            public double Dx;
            public double Dy;
            public double DistanceM;
            public double DistanceKm;
            public double AzimuthDeg;
            public long DurationYears;
            public double? VelocityKmPerYear;
        }

        private sealed class MigrationData
        {
            public List<SegmentData> Segments;
            public NetMovementData Net;
            public double CumulativeDistanceM;
            public double CumulativeDistanceKm;
            public int AnalysedSegmentCount;
        }

        private sealed class EllipseData
        {
            public Point2 Center;
            public double SemiMajorM;
            public double SemiMinorM;
            public double SemiMajorKm;
            public double SemiMinorKm;
            public double AzimuthDeg;
            public double RotationDegFromEastCcw;
            public double Flattening;
            public double CovarianceXx;
            public double CovarianceYy;
            public double CovarianceXy;
            public int VertexCount;
            public List<Point2> Ring;
            public long Year;
        }

        private sealed class KdePeriodData
        {
            public int Rows;
            public int Cols;
            public double CellSizeM;
            public double[] Bbox;
            public double BandwidthM;
            public double SigmaPixels;
            public int KernelRadiusCells;
            public double TotalWeight;
            public double DensitySum;
            public double MaxDensity;
            public bool HasCentroid;
            public double CentroidX;
            public double CentroidY;
            public bool HasPeak;
            public double PeakX;
            public double PeakY;
            public double PeakValue;
            public double[] Geotransform;
            public string SourceKind;
            public bool DensityEmbedded;
            public double[] Density;
            public long Year;
            public string Geotiff;

            public JsonObject ToJsonObject(bool summaryStyle, bool forceDensity, bool includeYearAndGeotiff)
            {
                bool embedded = forceDensity || (!summaryStyle && DensityEmbedded);
                JsonNode densityNode = null;
                if (embedded)
                {
                    var nested = new JsonArray();
                    for (int row = 0; row < Rows; row++)
                    {
                        var rowArray = new JsonArray();
                        int baseIndex = row * Cols;
                        for (int col = 0; col < Cols; col++)
                            rowArray.Add(NumberNode(Density[baseIndex + col]));
                        nested.Add(rowArray);
                    }
                    densityNode = nested;
                }

                var bboxArray = new JsonArray();
                foreach (double value in Bbox) bboxArray.Add(NumberNode(value));
                var geotransformArray = new JsonArray();
                foreach (double value in Geotransform) geotransformArray.Add(NumberNode(value));

                JsonNode centroidNode = null;
                if (HasCentroid)
                {
                    centroidNode = new JsonObject
                    {
                        ["x"] = NumberNode(CentroidX),
                        ["y"] = NumberNode(CentroidY),
                    };
                }
                JsonNode peakNode = null;
                if (HasPeak)
                {
                    peakNode = new JsonObject
                    {
                        ["x"] = NumberNode(PeakX),
                        ["y"] = NumberNode(PeakY),
                        ["value"] = NumberNode(PeakValue),
                    };
                }

                var node = new JsonObject
                {
                    ["rows"] = JsonValue.Create(Rows),
                    ["cols"] = JsonValue.Create(Cols),
                    ["cell_size_m"] = NumberNode(CellSizeM),
                    ["bbox"] = bboxArray,
                    ["bandwidth_m"] = NumberNode(BandwidthM),
                    ["sigma_pixels"] = NumberNode(SigmaPixels),
                    ["kernel_radius_cells"] = JsonValue.Create(KernelRadiusCells),
                    ["total_weight"] = NumberNode(TotalWeight),
                    ["density_sum"] = NumberNode(DensitySum),
                    ["max_density"] = NumberNode(MaxDensity),
                    ["density_centroid"] = centroidNode,
                    ["peak"] = peakNode,
                    ["geotransform"] = geotransformArray,
                    ["source_kind"] = JsonValue.Create(SourceKind),
                    ["density_embedded"] = JsonValue.Create(summaryStyle ? false : embedded),
                    ["density"] = summaryStyle ? null : densityNode,
                };
                if (includeYearAndGeotiff)
                {
                    node["year"] = JsonValue.Create(Year);
                    node["geotiff"] = Geotiff == null ? null : JsonValue.Create(Geotiff);
                }
                return node;
            }
        }

        private sealed class KdeData
        {
            public double BandwidthM;
            public int GridSize;
            public List<KdePeriodData> Periods;
        }

        private sealed class ParametersData
        {
            public double? MinValue;
            public double UnitScale;
            public string WeightField;
            public double? KdeBandwidthM;
            public int KdeGridSize;
            public bool IncludeKdeMatrix;
            public int EllipseVertices;
            public string OutputDir;
            public string Crs;
        }

        private sealed class BaselineData
        {
            public long Year;
            public double TotalValue;
            public double TotalAreaKm2;
            public int ObservationCount;
        }
    }
}

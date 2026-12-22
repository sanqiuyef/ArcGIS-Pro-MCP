// Ported from GeoCarto-Pro v0.8.1 (MIT License, Copyright (c) 2026 GeoCarto-Pro Contributors).
// Original: geocarto_pro/layout_optimizer.py. Pure C# port (no NumPy / Python runtime).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ArcGISProMCP.GeoCarto
{
    /// <summary>
    /// Adaptive anti-collision layout optimizer for irregular study areas (T05).
    /// Port of geocarto_pro.layout_optimizer (NumPy implementation).
    /// </summary>
    internal static class LayoutOptimizer
    {
        private const double DefaultFrameX = 25.8;
        private const double DefaultFrameY = 22.8;
        private const double DefaultFrameW = 368.4;
        private const double DefaultFrameH = 242.4;
        private const double PageW = 420.0;
        private const double PageH = 297.0;
        private const double AnalyzePad = 1.08;
        private const double MinElementGap = 2.0;
        private const double MinEdgeFraction = 0.02;
        private const double ShiftLimit = 0.18;
        private const double ShiftStep = 0.045;
        private const double DiagonalCorrMin = 0.5;
        private const double WideAspectMin = 1.5;
        private const double TallAspectMax = 1.0 / 1.5;
        private const int SubBins = 8;
        private const double OverlapTolerance = 0.002;
        private const double Eps = 1e-9;
        private const double BaselineBonus = -0.6;
        private const double ShiftWeight = 2.0;

        private static readonly double[] DefaultFrameRect = { DefaultFrameX, DefaultFrameY, DefaultFrameW, DefaultFrameH };
        private static readonly string[] Elements = { "locator", "legend", "scalebar", "north_arrow" };
        private static readonly string[] GeometryTypes = { "compact", "wide", "tall", "diagonal", "multi_part" };
        private static readonly string[] BaselineLayout = { "TR", "BR", "BL", "TL" };

        // Anchor positions: name, horizontal side, vertical side.
        private static readonly (string Anchor, string XSide, string YSide)[] Anchors =
        {
            ("TL", "L", "T"), ("TR", "R", "T"), ("BL", "L", "B"), ("BR", "R", "B"),
            ("TC", "C", "T"), ("BC", "C", "B"), ("LC", "L", "C"), ("RC", "R", "C"),
            ("LU", "L", "U"), ("LD", "L", "D"), ("RU", "R", "U"), ("RD", "R", "D"),
            ("TLq", "l", "T"), ("TRq", "r", "T"), ("BLq", "l", "B"), ("BRq", "r", "B"),
        };

        private const double SampleOriginX = 360000.0;
        private const double SampleOriginY = 4250000.0;
        private const double SampleSize = 300000.0;

        private sealed class GeometryData
        {
            public double[] Xi;
            public double[] Yi;
            public double[] Xj;
            public double[] Yj;
            public double[] Mbr; // min_x, min_y, max_x, max_y
            public int PartCount;
            public double Area;
            public double CentroidX;
            public double CentroidY;
        }

        private sealed class AnchorPosition
        {
            public string Anchor;
            public string XSide;
            public string YSide;
            public double X;
            public double Y;
            public double Width;
            public double Height;

            public double[] Rect()
            {
                return new[] { X, Y, Width, Height };
            }
        }

        private sealed class CandidateData
        {
            public List<AnchorPosition>[] Positions;
            public int[] Combos; // flat: combo * 4 + element_column
            public int ComboCount;
            public double[] Penalty;
            public int[] Baseline; // anchor index per element column
            public int TemplateIndex; // -1 when the baseline combo is not legal
        }

        private struct MaskRange
        {
            public int R0;
            public int R1;
            public int C0;
            public int C1;
        }

        private sealed class AnalysisResult
        {
            public double[] Mbr;
            public double AspectRatio;
            public int PartCount;
            public double[] CentroidNorm;
            public double DiagonalCorr;
            public string GeometryType;
            public double[] CornerScores; // TL, TR, BL, BR
            public double Width;
            public double Height;
            public double Area;
            public double[] FrameRect;
            public int GridSize;
        }

        // --------------------------------------------------------------------------------------
        // Public API
        // --------------------------------------------------------------------------------------

        public static JsonObject OptimizeJournalLayout(JsonArray polygons, JsonObject options = null)
        {
            var stopwatch = Stopwatch.StartNew();

            double[] frameRect = ReadFrameOption(options);
            double margin = ReadMarginOption(options);
            double pad = ReadPadOption(options);
            int gridSize = ReadGridOption(options);

            double[][] sizes =
            {
                new[] { 68.0, 58.0 },
                new[] { 68.0, 72.0 },
                new[] { 72.0, 16.0 },
                new[] { 12.0, 22.0 },
            };

            List<List<double[]>> rings = NormalizePolygons(polygons);
            GeometryData geometry = ComputeGeometry(rings);

            double[] mbr = geometry.Mbr;
            double minX = mbr[0];
            double minY = mbr[1];
            double maxX = mbr[2];
            double maxY = mbr[3];
            double width = maxX - minX;
            double height = maxY - minY;
            double aspect = width / height;

            CandidateData candidates = BuildCandidateArrangements(sizes, frameRect, margin);

            int[] offsets;
            MaskRange[] masks = BuildMasks(candidates, frameRect, gridSize, out offsets);

            double limitX;
            double limitY;
            ComputeShiftLimits(mbr, frameRect, pad, out limitX, out limitY);

            List<double[]> baselineRectList = new List<double[]>(4);
            for (int column = 0; column < 4; column++)
            {
                baselineRectList.Add(candidates.Positions[column][candidates.Baseline[column]].Rect());
            }

            bool templateLegal = candidates.TemplateIndex >= 0;

            // Stage 1: coarse shift grid over the whole allowed range.
            List<double> xShifts = ShiftValues(limitX, 2.0 * ShiftStep);
            List<double> yShifts = ShiftValues(limitY, 2.0 * ShiftStep);
            List<double[]> shifts = new List<double[]>();
            foreach (double yVal in yShifts)
            {
                foreach (double xVal in xShifts)
                {
                    shifts.Add(new[] { xVal, yVal });
                }
            }

            double[] totals;
            double[] occupied;
            Score(candidates, geometry, mbr, frameRect, pad, gridSize, masks, offsets, shifts,
                  out totals, out occupied);

            int zeroShift = 0;
            for (int i = 0; i < shifts.Count; i++)
            {
                if (shifts[i][0] == 0.0 && shifts[i][1] == 0.0)
                {
                    zeroShift = i;
                    break;
                }
            }

            double baselineRatio;
            if (templateLegal)
            {
                baselineRatio = totals[zeroShift * candidates.ComboCount + candidates.TemplateIndex] / occupied[zeroShift];
            }
            else
            {
                baselineRatio = EvaluateBaselineOverlap(geometry, frameRect, mbr, baselineRectList, gridSize);
            }

            double? eligibleRatio = templateLegal ? (double?)baselineRatio : null;

            int coarseShift;
            int coarseCombo;
            BestOf(shifts, totals, occupied, candidates.ComboCount, candidates.Penalty, eligibleRatio,
                   out coarseShift, out coarseCombo);

            // Stage 2: refine one fine step around the coarse optimum.
            double centreX = shifts[coarseShift][0];
            double centreY = shifts[coarseShift][1];
            var refinementSet = new HashSet<(double X, double Y)>();
            for (int stepX = -1; stepX <= 1; stepX++)
            {
                for (int stepY = -1; stepY <= 1; stepY++)
                {
                    double nx = Math.Min(Math.Max(centreX + stepX * ShiftStep, -limitX), limitX);
                    double ny = Math.Min(Math.Max(centreY + stepY * ShiftStep, -limitY), limitY);
                    nx = Round6(nx);
                    ny = Round6(ny);
                    bool already = false;
                    for (int i = 0; i < shifts.Count; i++)
                    {
                        if (shifts[i][0] == nx && shifts[i][1] == ny)
                        {
                            already = true;
                            break;
                        }
                    }
                    if (!already)
                    {
                        refinementSet.Add((nx, ny));
                    }
                }
            }
            List<(double X, double Y)> refinement = new List<(double X, double Y)>(refinementSet);
            refinement.Sort((a, b) =>
            {
                int cmp = a.X.CompareTo(b.X);
                if (cmp != 0)
                {
                    return cmp;
                }
                return a.Y.CompareTo(b.Y);
            });

            if (refinement.Count > 0)
            {
                List<double[]> refineShifts = new List<double[]>(refinement.Count);
                foreach (var pair in refinement)
                {
                    refineShifts.Add(new[] { pair.X, pair.Y });
                }

                double[] moreTotals;
                double[] moreOccupied;
                Score(candidates, geometry, mbr, frameRect, pad, gridSize, masks, offsets, refineShifts,
                      out moreTotals, out moreOccupied);

                int oldShiftCount = shifts.Count;
                int addCount = refineShifts.Count;
                int comboCount = candidates.ComboCount;
                double[] mergedTotals = new double[(oldShiftCount + addCount) * comboCount];
                Array.Copy(totals, 0, mergedTotals, 0, totals.Length);
                Array.Copy(moreTotals, 0, mergedTotals, oldShiftCount * comboCount, moreTotals.Length);
                double[] mergedOccupied = new double[oldShiftCount + addCount];
                Array.Copy(occupied, 0, mergedOccupied, 0, occupied.Length);
                Array.Copy(moreOccupied, 0, mergedOccupied, oldShiftCount, moreOccupied.Length);

                shifts.AddRange(refineShifts);
                totals = mergedTotals;
                occupied = mergedOccupied;
            }

            int shiftIndex;
            int comboIndex;
            BestOf(shifts, totals, occupied, candidates.ComboCount, candidates.Penalty, eligibleRatio,
                   out shiftIndex, out comboIndex);

            double dx = NormalizeZero(shifts[shiftIndex][0] + 0.0);
            double dy = NormalizeZero(shifts[shiftIndex][1] + 0.0);
            int chosenBase = comboIndex * 4;
            double total = totals[shiftIndex * candidates.ComboCount + comboIndex];

            double[] dataExtent = ComputeDataExtent(mbr, frameRect, pad, dx, dy);

            var placements = new JsonObject();
            var baselinePlacements = new JsonObject();
            var elementRects = new JsonObject();
            double[][] placementRects = new double[4][];

            for (int column = 0; column < 4; column++)
            {
                string name = Elements[column];
                AnchorPosition pos = candidates.Positions[column][candidates.Combos[chosenBase + column]];
                double[] rect = pos.Rect();
                placementRects[column] = rect;
                string corner = CornerLabel(rect, frameRect);

                var pObj = new JsonObject();
                pObj["corner"] = JsonValue.Create(corner);
                pObj["rect"] = DoubleArray(rect);
                pObj["anchor"] = JsonValue.Create(pos.Anchor);
                placements[name] = pObj;

                elementRects[name] = DoubleArray(rect);

                var bObj = new JsonObject();
                bObj["corner"] = JsonValue.Create(BaselineLayout[column]);
                bObj["rect"] = DoubleArray(baselineRectList[column]);
                bObj["anchor"] = JsonValue.Create(BaselineLayout[column]);
                baselinePlacements[name] = bObj;
            }

            double overlapRatio = total / occupied[shiftIndex];
            double baselineOverlap = baselineRatio;
            double reduction = Math.Max(0.0, baselineOverlap - overlapRatio);
            double relativeReductionPct = baselineOverlap > 0.0 ? reduction / baselineOverlap * 100.0 : 0.0;

            double fillValue = Math.Max(width / (dataExtent[2] - dataExtent[0]),
                                        height / (dataExtent[3] - dataExtent[1]));
            double fillRatio = Math.Min(1.0, Math.Max(0.0, fillValue));
            double[] pageMm =
            {
                Math.Max(PageW, frameRect[0] + frameRect[2]),
                Math.Max(PageH, frameRect[1] + frameRect[3]),
            };

            AnalysisResult analysis = AnalyzeGeometry(geometry, frameRect, gridSize);

            var metrics = new JsonObject();
            metrics["overlap_ratio"] = JsonValue.Create(overlapRatio);
            metrics["baseline_overlap_ratio"] = JsonValue.Create(baselineOverlap);
            metrics["overlap_reduction"] = JsonValue.Create(reduction);
            metrics["relative_reduction_pct"] = JsonValue.Create(relativeReductionPct);
            metrics["fill_ratio"] = JsonValue.Create(fillRatio);
            metrics["candidates_evaluated"] = JsonValue.Create(shifts.Count * candidates.ComboCount);
            metrics["elapsed_ms"] = JsonValue.Create(0.0);

            var qaMeta = new JsonObject();
            qaMeta["fill_ratio"] = JsonValue.Create(fillRatio);
            qaMeta["page_mm"] = DoubleArray(pageMm);
            qaMeta["elements"] = elementRects.DeepClone();
            qaMeta["overlap_ratio"] = JsonValue.Create(overlapRatio);

            var analysisObj = new JsonObject();
            analysisObj["mbr"] = DoubleArray(analysis.Mbr);
            analysisObj["aspect_ratio"] = JsonValue.Create(analysis.AspectRatio);
            analysisObj["part_count"] = JsonValue.Create(analysis.PartCount);
            analysisObj["centroid_norm"] = DoubleArray(analysis.CentroidNorm);
            analysisObj["diagonal_corr"] = JsonValue.Create(analysis.DiagonalCorr);
            analysisObj["geometry_type"] = JsonValue.Create(analysis.GeometryType);
            var cornersObj = new JsonObject();
            cornersObj["TL"] = JsonValue.Create(analysis.CornerScores[0]);
            cornersObj["TR"] = JsonValue.Create(analysis.CornerScores[1]);
            cornersObj["BL"] = JsonValue.Create(analysis.CornerScores[2]);
            cornersObj["BR"] = JsonValue.Create(analysis.CornerScores[3]);
            analysisObj["corner_empty_scores"] = cornersObj;
            analysisObj["width"] = JsonValue.Create(analysis.Width);
            analysisObj["height"] = JsonValue.Create(analysis.Height);
            analysisObj["area"] = JsonValue.Create(analysis.Area);
            analysisObj["frame_rect"] = DoubleArray(analysis.FrameRect);
            analysisObj["grid_size"] = JsonValue.Create(analysis.GridSize);

            var result = new JsonObject();
            result["geometry_type"] = JsonValue.Create(analysis.GeometryType);
            result["aspect_ratio"] = JsonValue.Create(aspect);
            result["shift_ratio"] = DoubleArray(dx, dy);
            result["data_extent"] = DoubleArray(dataExtent);
            result["placements"] = placements;
            result["metrics"] = metrics;
            result["qa_layout_meta"] = qaMeta;
            result["analysis"] = analysisObj;
            result["baseline_placements"] = baselinePlacements;
            result["baseline_is_legal"] = JsonValue.Create(templateLegal);
            result["shift_limits"] = DoubleArray(limitX, limitY);

            double elapsedMs = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 3, MidpointRounding.ToEven);
            metrics["elapsed_ms"] = JsonValue.Create(elapsedMs);

            return result;
        }

        public static JsonArray SampleRegionPolygons(string kind)
        {
            if (kind == null)
            {
                throw new ArgumentException("kind must be one of " + string.Join(", ", GeometryTypes) + ", got None");
            }
            string normalized = kind.Trim().ToLowerInvariant();
            bool validKind = false;
            foreach (string candidate in GeometryTypes)
            {
                if (candidate == normalized)
                {
                    validKind = true;
                    break;
                }
            }
            if (!validKind)
            {
                throw new ArgumentException("kind must be one of " + string.Join(", ", GeometryTypes)
                    + ", got '" + kind + "'");
            }

            double size = SampleSize;
            List<List<double[]>> rings = new List<List<double[]>>();
            if (normalized == "compact")
            {
                rings.Add(Blob(0.0, 0.0, 1.55 * size, 1.20 * size, 0.12, 72, 0.6));
            }
            else if (normalized == "wide")
            {
                double[] t = Linspace(0.0, 1.0, 48);
                int n = t.Length;
                double[] centreX = new double[n];
                double[] centreY = new double[n];
                double[] halfWidth = new double[n];
                for (int i = 0; i < n; i++)
                {
                    centreX[i] = size * (t[i] + 0.5);
                    centreY[i] = size * (0.10 * Math.Sin(Math.PI * t[i]) - 0.05 * t[i]) + 0.5 * size;
                    halfWidth[i] = size * (0.13 + 0.03 * Math.Sin(2.0 * Math.PI * t[i] + 0.4));
                }
                rings.Add(Band(centreX, centreY, halfWidth));
            }
            else if (normalized == "tall")
            {
                double[] t = Linspace(0.0, 1.0, 52);
                int n = t.Length;
                double[] centreX = new double[n];
                double[] centreY = new double[n];
                double[] halfWidth = new double[n];
                for (int i = 0; i < n; i++)
                {
                    centreX[i] = size * (0.10 * Math.Sin(3.0 * Math.PI * t[i] + 0.3) + 0.05 * (t[i] - 0.5)) + 0.5 * size;
                    centreY[i] = size * t[i];
                    halfWidth[i] = size * (0.14 + 0.05 * t[i] + 0.03 * Math.Cos(3.0 * Math.PI * t[i]));
                }
                rings.Add(Band(centreX, centreY, halfWidth));
            }
            else if (normalized == "diagonal")
            {
                double[] t = Linspace(0.0, 1.0, 60);
                int n = t.Length;
                double[] centreX = new double[n];
                double[] centreY = new double[n];
                double[] halfWidth = new double[n];
                double bandHeight = size / 1.45;
                for (int i = 0; i < n; i++)
                {
                    centreX[i] = size * (t[i] + 0.06 * Math.Sin(3.0 * Math.PI * t[i])) + 0.5 * size;
                    centreY[i] = bandHeight * (1.0 - t[i] + 0.05 * Math.Sin(2.0 * Math.PI * t[i])) + 0.5 * size;
                    double q1 = (t[i] - 0.85) / 0.12;
                    double q2 = (t[i] - 0.08) / 0.10;
                    double s5 = Math.Sin(5.0 * Math.PI * t[i]);
                    halfWidth[i] = size * (0.035 + 0.05 * Math.Exp(-(q1 * q1))
                                           + 0.035 * Math.Exp(-(q2 * q2)) + 0.012 * (s5 * s5));
                }
                rings.Add(Band(centreX, centreY, halfWidth));
            }
            else
            {
                // multi_part: a main island and eight islets
                rings.Add(Blob(0.38 * size, 0.50 * size, 0.30 * size, 0.25 * size, 0.10, 64, 1.4));
                double[][] islets =
                {
                    new[] { 1.05, 0.74, 0.085 },
                    new[] { 1.23, 0.62, 0.050 },
                    new[] { 1.15, 0.40, 0.060 },
                    new[] { 0.95, 0.24, 0.040 },
                    new[] { 1.31, 0.86, 0.035 },
                    new[] { 1.39, 0.55, 0.030 },
                    new[] { 1.20, 0.14, 0.045 },
                    new[] { 0.80, 0.11, 0.030 },
                };
                foreach (double[] islet in islets)
                {
                    double cx = islet[0];
                    double cy = islet[1];
                    double radius = islet[2];
                    rings.Add(Blob(cx * size, cy * size, radius * size, 0.8 * radius * size,
                                   0.18, 28, cx * 3.0));
                }
            }

            var result = new JsonArray();
            foreach (List<double[]> ring in rings)
            {
                var ringNode = new JsonArray();
                foreach (double[] point in ring)
                {
                    var pt = new JsonArray();
                    pt.Add(JsonValue.Create(point[0]));
                    pt.Add(JsonValue.Create(point[1]));
                    ringNode.Add(pt);
                }
                result.Add(ringNode);
            }
            return result;
        }

        // --------------------------------------------------------------------------------------
        // Input / options validation
        // --------------------------------------------------------------------------------------

        private static bool TryNumber(JsonNode node, out double value)
        {
            value = 0.0;
            if (!(node is JsonValue jsonValue))
            {
                return false;
            }
            if (jsonValue.TryGetValue<JsonElement>(out JsonElement element))
            {
                if (element.ValueKind != JsonValueKind.Number)
                {
                    return false;
                }
                return element.TryGetDouble(out value);
            }
            if (jsonValue.TryGetValue<double>(out value))
            {
                return true;
            }
            if (jsonValue.TryGetValue<float>(out float f))
            {
                value = f;
                return true;
            }
            if (jsonValue.TryGetValue<decimal>(out decimal dec))
            {
                value = (double)dec;
                return true;
            }
            if (jsonValue.TryGetValue<long>(out long l))
            {
                value = l;
                return true;
            }
            if (jsonValue.TryGetValue<ulong>(out ulong ul))
            {
                value = ul;
                return true;
            }
            if (jsonValue.TryGetValue<int>(out int i))
            {
                value = i;
                return true;
            }
            if (jsonValue.TryGetValue<uint>(out uint ui))
            {
                value = ui;
                return true;
            }
            if (jsonValue.TryGetValue<short>(out short s))
            {
                value = s;
                return true;
            }
            if (jsonValue.TryGetValue<ushort>(out ushort us))
            {
                value = us;
                return true;
            }
            if (jsonValue.TryGetValue<byte>(out byte b))
            {
                value = b;
                return true;
            }
            if (jsonValue.TryGetValue<sbyte>(out sbyte sb))
            {
                value = sb;
                return true;
            }
            return false;
        }

        private static bool TryFiniteNumber(JsonNode node, out double value)
        {
            if (!TryNumber(node, out value))
            {
                return false;
            }
            return double.IsFinite(value);
        }

        private static bool TryIntegralNumber(JsonNode node, out long value)
        {
            value = 0;
            if (!(node is JsonValue jsonValue))
            {
                return false;
            }
            if (jsonValue.TryGetValue<JsonElement>(out JsonElement element))
            {
                if (element.ValueKind != JsonValueKind.Number)
                {
                    return false;
                }
                return element.TryGetInt64(out value);
            }
            if (jsonValue.TryGetValue<long>(out value))
            {
                return true;
            }
            if (jsonValue.TryGetValue<int>(out int i))
            {
                value = i;
                return true;
            }
            if (jsonValue.TryGetValue<short>(out short s))
            {
                value = s;
                return true;
            }
            if (jsonValue.TryGetValue<sbyte>(out sbyte sb))
            {
                value = sb;
                return true;
            }
            if (jsonValue.TryGetValue<byte>(out byte b))
            {
                value = b;
                return true;
            }
            if (jsonValue.TryGetValue<ushort>(out ushort us))
            {
                value = us;
                return true;
            }
            if (jsonValue.TryGetValue<uint>(out uint ui))
            {
                value = ui;
                return true;
            }
            if (jsonValue.TryGetValue<ulong>(out ulong ul) && ul <= long.MaxValue)
            {
                value = (long)ul;
                return true;
            }
            return false;
        }

        private static string DescribeNode(JsonNode node)
        {
            if (node == null)
            {
                return "None";
            }
            try
            {
                return node.ToJsonString();
            }
            catch
            {
                return node.ToString();
            }
        }

        private static double[] ValidateFrameNode(JsonNode node)
        {
            if (!(node is JsonArray arr))
            {
                throw new ArgumentException("frame_rect must be (x, y, width, height)");
            }
            if (arr.Count != 4)
            {
                throw new ArgumentException("frame_rect must be 4 finite numbers (x, y, width, height), got "
                    + DescribeNode(node));
            }
            double[] vals = new double[4];
            for (int i = 0; i < 4; i++)
            {
                if (!TryFiniteNumber(arr[i], out vals[i]))
                {
                    throw new ArgumentException("frame_rect must be 4 finite numbers (x, y, width, height), got "
                        + DescribeNode(node));
                }
            }
            if (vals[2] <= 0.0 || vals[3] <= 0.0)
            {
                throw new ArgumentException("frame_rect width and height must be positive, got " + DescribeNode(node));
            }
            return vals;
        }

        private static double[] ReadFrameOption(JsonObject options)
        {
            if (options != null && options.TryGetPropertyValue("frame_rect", out JsonNode node))
            {
                return ValidateFrameNode(node);
            }
            return (double[])DefaultFrameRect.Clone();
        }

        private static double ReadMarginOption(JsonObject options)
        {
            if (options != null && options.TryGetPropertyValue("margin", out JsonNode node))
            {
                if (!TryFiniteNumber(node, out double margin) || margin < 0.0)
                {
                    throw new ArgumentException("margin must be a finite number >= 0, got " + DescribeNode(node));
                }
                return margin;
            }
            return 6.0;
        }

        private static double ReadPadOption(JsonObject options)
        {
            if (options != null && options.TryGetPropertyValue("pad", out JsonNode node))
            {
                if (!TryFiniteNumber(node, out double pad) || pad < 1.0)
                {
                    throw new ArgumentException("pad must be a finite number >= 1.0, got " + DescribeNode(node));
                }
                return pad;
            }
            return AnalyzePad;
        }

        private static int ReadGridOption(JsonObject options)
        {
            if (options != null && options.TryGetPropertyValue("grid_size", out JsonNode node))
            {
                if (!TryIntegralNumber(node, out long grid) || grid < 2 || grid > 2048)
                {
                    throw new ArgumentException("grid_size must be an integer in 2..2048, got " + DescribeNode(node));
                }
                return (int)grid;
            }
            return 80;
        }

        // --------------------------------------------------------------------------------------
        // Input normalization and geometry
        // --------------------------------------------------------------------------------------

        private static bool IsPoint(JsonNode node)
        {
            if (!(node is JsonArray arr) || arr.Count != 2)
            {
                return false;
            }
            return TryFiniteNumber(arr[0], out _) && TryFiniteNumber(arr[1], out _);
        }

        private static List<double[]> ParseRingPoints(List<JsonNode> items, int index)
        {
            if (items.Count == 0)
            {
                throw new ArgumentException("ring " + index + " must be a 2-D sequence of (x, y) points, got shape (0,)");
            }
            List<double[]> points = new List<double[]>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                JsonNode item = items[i];
                if (!(item is JsonArray pointArr))
                {
                    if (TryNumber(item, out double scalar) && !double.IsFinite(scalar))
                    {
                        throw new ArgumentException("ring " + index + " contains NaN or infinite coordinates");
                    }
                    throw new ArgumentException("ring " + index + " must be a 2-D sequence of (x, y) points, got shape ("
                        + items.Count + ",)");
                }
                if (pointArr.Count != 2)
                {
                    throw new ArgumentException("ring " + index + " must be a 2-D sequence of (x, y) points, got shape ("
                        + items.Count + ", " + pointArr.Count + ")");
                }
                if (!TryFiniteNumber(pointArr[0], out double x) || !TryFiniteNumber(pointArr[1], out double y))
                {
                    bool nonFinite = (TryNumber(pointArr[0], out double vx) && !double.IsFinite(vx))
                                     || (TryNumber(pointArr[1], out double vy) && !double.IsFinite(vy));
                    if (nonFinite)
                    {
                        throw new ArgumentException("ring " + index + " contains NaN or infinite coordinates");
                    }
                    throw new ArgumentException("ring " + index + " is not a sequence of (x, y) points");
                }
                points.Add(new[] { x, y });
            }
            if (points.Count > 1)
            {
                double[] first = points[0];
                double[] last = points[points.Count - 1];
                if (first[0] == last[0] && first[1] == last[1])
                {
                    points.RemoveAt(points.Count - 1);
                }
            }
            if (points.Count < 3)
            {
                throw new ArgumentException("ring " + index + " has only " + points.Count
                    + " distinct point(s); at least 3 are needed");
            }
            return points;
        }

        private static List<List<double[]>> NormalizePolygons(JsonArray polygons)
        {
            if (polygons == null)
            {
                throw new ArgumentException("polygons is None");
            }
            List<JsonNode> items = new List<JsonNode>(polygons.Count);
            foreach (JsonNode child in polygons)
            {
                items.Add(child);
            }
            if (items.Count == 0)
            {
                throw new ArgumentException("polygons is empty");
            }

            bool allNumbers = true;
            for (int i = 0; i < items.Count; i++)
            {
                if (!TryFiniteNumber(items[i], out _))
                {
                    allNumbers = false;
                    break;
                }
            }

            List<List<double[]>> rings = new List<List<double[]>>();
            if (allNumbers)
            {
                if (items.Count != 4)
                {
                    throw new ArgumentException("a bbox must have exactly 4 numbers (min_x, min_y, max_x, max_y), got "
                        + items.Count);
                }
                TryFiniteNumber(items[0], out double minX);
                TryFiniteNumber(items[1], out double minY);
                TryFiniteNumber(items[2], out double maxX);
                TryFiniteNumber(items[3], out double maxY);
                if (maxX <= minX || maxY <= minY)
                {
                    throw new ArgumentException("bbox must satisfy min_x < max_x and min_y < max_y, got "
                        + DescribeNode(polygons));
                }
                rings.Add(new List<double[]>
                {
                    new[] { minX, minY },
                    new[] { maxX, minY },
                    new[] { maxX, maxY },
                    new[] { minX, maxY },
                });
            }
            else if (IsPoint(items[0]))
            {
                rings.Add(ParseRingPoints(items, 0));
            }
            else
            {
                for (int index = 0; index < items.Count; index++)
                {
                    JsonNode item = items[index];
                    if (item == null || item is JsonObject || item is JsonValue)
                    {
                        if (item is JsonValue && TryNumber(item, out _))
                        {
                            throw new ArgumentException("ring " + index + " is not a sequence of (x, y) points");
                        }
                        if (item is JsonValue jv && jv.TryGetValue<JsonElement>(out JsonElement el)
                            && el.ValueKind == JsonValueKind.String)
                        {
                            throw new ArgumentException("ring " + index + " is not a sequence of (x, y) points");
                        }
                        throw new ArgumentException("ring " + index + " is not a sequence of (x, y) points");
                    }
                    if (!(item is JsonArray arr))
                    {
                        throw new ArgumentException("ring " + index + " is not a sequence of (x, y) points");
                    }
                    List<JsonNode> ringItems = new List<JsonNode>(arr.Count);
                    foreach (JsonNode child in arr)
                    {
                        ringItems.Add(child);
                    }
                    rings.Add(ParseRingPoints(ringItems, index));
                }
            }

            double minXAll = double.PositiveInfinity;
            double minYAll = double.PositiveInfinity;
            double maxXAll = double.NegativeInfinity;
            double maxYAll = double.NegativeInfinity;
            foreach (List<double[]> ring in rings)
            {
                foreach (double[] p in ring)
                {
                    if (p[0] < minXAll) minXAll = p[0];
                    if (p[0] > maxXAll) maxXAll = p[0];
                    if (p[1] < minYAll) minYAll = p[1];
                    if (p[1] > maxYAll) maxYAll = p[1];
                }
            }
            double extent = Math.Max(maxXAll - minXAll, maxYAll - minYAll);
            if (!(extent > 0.0))
            {
                throw new ArgumentException("all points are identical; the geometry has no extent");
            }
            for (int index = 0; index < rings.Count; index++)
            {
                double sum = RingCrossSum(rings[index]);
                if (Math.Abs(sum) <= (1e-12 * extent) * extent)
                {
                    throw new ArgumentException("ring " + index + " has zero area (collinear or identical points)");
                }
            }
            return rings;
        }

        private static double RingCrossSum(List<double[]> ring)
        {
            int n = ring.Count;
            double[] values = new double[n];
            for (int i = 0; i < n; i++)
            {
                double[] p = ring[i];
                double[] q = ring[(i + 1) % n];
                values[i] = p[0] * q[1] - q[0] * p[1];
            }
            return PairwiseSum(values, 0, n);
        }

        private static GeometryData ComputeGeometry(List<List<double[]>> rings)
        {
            int totalPoints = 0;
            for (int r = 0; r < rings.Count; r++)
            {
                totalPoints += rings[r].Count;
            }

            double[] xi = new double[totalPoints];
            double[] yi = new double[totalPoints];
            double[] xj = new double[totalPoints];
            double[] yj = new double[totalPoints];
            double[] area2 = new double[rings.Count];
            double[] weights = new double[rings.Count];
            double[] centresX = new double[rings.Count];
            double[] centresY = new double[rings.Count];

            int pos = 0;
            for (int r = 0; r < rings.Count; r++)
            {
                List<double[]> ring = rings[r];
                int n = ring.Count;
                double[] edgeCross = new double[n];
                for (int i = 0; i < n; i++)
                {
                    double[] p = ring[i];
                    double[] q = ring[(i + 1) % n];
                    int idx = pos + i;
                    xi[idx] = p[0];
                    yi[idx] = p[1];
                    xj[idx] = q[0];
                    yj[idx] = q[1];
                    edgeCross[i] = p[0] * q[1] - q[0] * p[1];
                }
                area2[r] = PairwiseSum(edgeCross, 0, n);
                weights[r] = Math.Abs(area2[r]);
                if (area2[r] == 0.0)
                {
                    double sx = 0.0;
                    double sy = 0.0;
                    for (int i = 0; i < n; i++)
                    {
                        sx += ring[i][0];
                        sy += ring[i][1];
                    }
                    centresX[r] = sx / n;
                    centresY[r] = sy / n;
                }
                else
                {
                    double[] contribX = new double[n];
                    double[] contribY = new double[n];
                    double denom = 3.0 * area2[r];
                    for (int i = 0; i < n; i++)
                    {
                        double[] p = ring[i];
                        double[] q = ring[(i + 1) % n];
                        double cross = edgeCross[i] / denom;
                        contribX[i] = (p[0] + q[0]) * cross;
                        contribY[i] = (p[1] + q[1]) * cross;
                    }
                    centresX[r] = PairwiseSum(contribX, 0, n);
                    centresY[r] = PairwiseSum(contribY, 0, n);
                }
                pos += n;
            }

            double total = PairwiseSum(weights, 0, weights.Length);
            double centreX;
            double centreY;
            if (total > 0.0)
            {
                double sx = 0.0;
                double sy = 0.0;
                for (int r = 0; r < rings.Count; r++)
                {
                    sx += centresX[r] * weights[r];
                    sy += centresY[r] * weights[r];
                }
                centreX = sx / total;
                centreY = sy / total;
            }
            else
            {
                double sx = 0.0;
                double sy = 0.0;
                for (int r = 0; r < rings.Count; r++)
                {
                    sx += centresX[r];
                    sy += centresY[r];
                }
                centreX = sx / rings.Count;
                centreY = sy / rings.Count;
            }

            double minX = double.PositiveInfinity;
            double minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity;
            double maxY = double.NegativeInfinity;
            for (int i = 0; i < totalPoints; i++)
            {
                if (xi[i] < minX) minX = xi[i];
                if (xi[i] > maxX) maxX = xi[i];
                if (yi[i] < minY) minY = yi[i];
                if (yi[i] > maxY) maxY = yi[i];
            }

            return new GeometryData
            {
                Xi = xi,
                Yi = yi,
                Xj = xj,
                Yj = yj,
                Mbr = new[] { minX, minY, maxX, maxY },
                PartCount = rings.Count,
                Area = total / 2.0,
                CentroidX = centreX,
                CentroidY = centreY,
            };
        }

        // --------------------------------------------------------------------------------------
        // NumPy-style summation (pairwise summation for contiguous 1-D reductions)
        // --------------------------------------------------------------------------------------

        private static double PairwiseSum(double[] a, int start, int n)
        {
            if (n < 8)
            {
                double res = -0.0;
                for (int i = 0; i < n; i++)
                {
                    res += a[start + i];
                }
                return res;
            }
            if (n <= 128)
            {
                double r0 = a[start + 0];
                double r1 = a[start + 1];
                double r2 = a[start + 2];
                double r3 = a[start + 3];
                double r4 = a[start + 4];
                double r5 = a[start + 5];
                double r6 = a[start + 6];
                double r7 = a[start + 7];
                int i = 8;
                while (i < n - 7)
                {
                    r0 += a[start + i + 0];
                    r1 += a[start + i + 1];
                    r2 += a[start + i + 2];
                    r3 += a[start + i + 3];
                    r4 += a[start + i + 4];
                    r5 += a[start + i + 5];
                    r6 += a[start + i + 6];
                    r7 += a[start + i + 7];
                    i += 8;
                }
                double res = ((r0 + r1) + (r2 + r3)) + ((r4 + r5) + (r6 + r7));
                while (i < n)
                {
                    res += a[start + i];
                    i++;
                }
                return res;
            }
            int n2 = n / 2;
            n2 -= n2 % 8;
            return PairwiseSum(a, start, n2) + PairwiseSum(a, start + n2, n - n2);
        }

        // --------------------------------------------------------------------------------------
        // Occupancy grid (scan-line rasterization)
        // --------------------------------------------------------------------------------------

        private static int LowerBound(double[] sorted, double value)
        {
            int lo = 0;
            int hi = sorted.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (sorted[mid] < value)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }
            return lo;
        }

        private static bool[] Rasterize(GeometryData geometry, double[] dataExtent, int gridSize)
        {
            bool[] grid = new bool[gridSize * gridSize];
            int edgeCount = geometry.Xi.Length;
            if (edgeCount == 0)
            {
                return grid;
            }

            double xmin = dataExtent[0];
            double ymin = dataExtent[1];
            double xmax = dataExtent[2];
            double ymax = dataExtent[3];
            double width = xmax - xmin;
            double height = ymax - ymin;
            int size = gridSize;

            double[] rowY = new double[size];
            for (int i = 0; i < size; i++)
            {
                rowY[i] = ((i + 0.5) * height) / size + ymin;
            }

            int bins = size * SubBins;
            List<int>[] rowSubs = new List<int>[size];

            double[] xi = geometry.Xi;
            double[] yi = geometry.Yi;
            double[] xj = geometry.Xj;
            double[] yj = geometry.Yj;

            for (int e = 0; e < edgeCount; e++)
            {
                double eyi = yi[e];
                double eyj = yj[e];
                double low = eyi < eyj ? eyi : eyj;
                double high = eyi > eyj ? eyi : eyj;
                int start = LowerBound(rowY, low);
                int end = LowerBound(rowY, high);
                if (end <= start)
                {
                    continue;
                }
                double slope = (xj[e] - xi[e]) / (eyj - eyi);
                for (int r = start; r < end; r++)
                {
                    double crossingY = rowY[r];
                    double crossingX = xi[e] + (crossingY - eyi) * slope;
                    double scaled = ((crossingX - xmin) / width) * bins;
                    double floored = Math.Floor(scaled);
                    int sub;
                    if (floored <= 0.0)
                    {
                        sub = 0;
                    }
                    else if (floored >= bins - 1)
                    {
                        sub = bins - 1;
                    }
                    else
                    {
                        sub = (int)floored;
                    }
                    List<int> list = rowSubs[r];
                    if (list == null)
                    {
                        list = new List<int>();
                        rowSubs[r] = list;
                    }
                    list.Add(sub);
                }
            }

            for (int r = 0; r < size; r++)
            {
                List<int> list = rowSubs[r];
                if (list == null || list.Count == 0)
                {
                    continue;
                }
                list.Sort();
                int p = 0;
                int parity = 0;
                int count = list.Count;
                int rowBase = r * size;
                for (int j = 0; j < size; j++)
                {
                    int threshold = j * SubBins + (SubBins / 2) - 1;
                    while (p < count && list[p] <= threshold)
                    {
                        parity ^= 1;
                        p++;
                    }
                    if (parity == 1)
                    {
                        grid[rowBase + j] = true;
                    }
                }
            }
            return grid;
        }

        private static double[] CellCentresColumns(double[] frameRect, int gridSize)
        {
            double fx = frameRect[0];
            double fw = frameRect[2];
            double[] columns = new double[gridSize];
            for (int j = 0; j < gridSize; j++)
            {
                columns[j] = ((j + 0.5) * fw) / gridSize + fx;
            }
            return columns;
        }

        private static double[] CellCentresRows(double[] frameRect, int gridSize)
        {
            double fy = frameRect[1];
            double fh = frameRect[3];
            double[] rows = new double[gridSize];
            for (int i = 0; i < gridSize; i++)
            {
                rows[i] = ((i + 0.5) * fh) / gridSize + fy;
            }
            return rows;
        }

        private static MaskRange RectMaskRange(double[] rect, double[] columns, double[] rows)
        {
            double x = rect[0];
            double y = rect[1];
            double width = rect[2];
            double height = rect[3];
            int size = rows.Length;
            int r0 = 0;
            int r1 = 0;
            bool foundRow = false;
            for (int i = 0; i < size; i++)
            {
                bool ok = rows[i] >= y - Eps && rows[i] <= y + height + Eps;
                if (ok)
                {
                    if (!foundRow)
                    {
                        r0 = i;
                        r1 = i + 1;
                        foundRow = true;
                    }
                    else
                    {
                        r1 = i + 1;
                    }
                }
            }
            int c0 = 0;
            int c1 = 0;
            bool foundCol = false;
            int cols = columns.Length;
            for (int j = 0; j < cols; j++)
            {
                bool ok = columns[j] >= x - Eps && columns[j] <= x + width + Eps;
                if (ok)
                {
                    if (!foundCol)
                    {
                        c0 = j;
                        c1 = j + 1;
                        foundCol = true;
                    }
                    else
                    {
                        c1 = j + 1;
                    }
                }
            }
            if (!foundRow)
            {
                r0 = 0;
                r1 = 0;
            }
            if (!foundCol)
            {
                c0 = 0;
                c1 = 0;
            }
            return new MaskRange { R0 = r0, R1 = r1, C0 = c0, C1 = c1 };
        }

        private static MaskRange[] BuildMasks(CandidateData candidates, double[] frameRect, int gridSize, out int[] offsets)
        {
            double[] columns = CellCentresColumns(frameRect, gridSize);
            double[] rows = CellCentresRows(frameRect, gridSize);
            List<MaskRange> masks = new List<MaskRange>();
            offsets = new int[4];
            for (int column = 0; column < 4; column++)
            {
                offsets[column] = masks.Count;
                List<AnchorPosition> positions = candidates.Positions[column];
                for (int k = 0; k < positions.Count; k++)
                {
                    AnchorPosition pos = positions[k];
                    double[] rect = pos.Rect();
                    masks.Add(RectMaskRange(rect, columns, rows));
                }
            }
            return masks.ToArray();
        }

        private static double[] CornerScores(bool[] grid, double[] mbr, double[] extent, double[] frameRect, int gridSize)
        {
            double[] columns = CellCentresColumns(frameRect, gridSize);
            double[] rows = CellCentresRows(frameRect, gridSize);
            double fx = frameRect[0];
            double fy = frameRect[1];
            double fw = frameRect[2];
            double fh = frameRect[3];
            double xmin = extent[0];
            double ymin = extent[1];
            double xmax = extent[2];
            double ymax = extent[3];
            double toMmX = fw / (xmax - xmin);
            double toMmY = fh / (ymax - ymin);
            double lowX = fx + (mbr[0] - xmin) * toMmX;
            double lowY = fy + (mbr[1] - ymin) * toMmY;
            double highX = fx + (mbr[2] - xmin) * toMmX;
            double highY = fy + (mbr[3] - ymin) * toMmY;
            double centreX = (lowX + highX) / 2.0;
            double centreY = (lowY + highY) / 2.0;

            bool[] inX = new bool[gridSize];
            bool[] inY = new bool[gridSize];
            for (int j = 0; j < gridSize; j++)
            {
                inX[j] = columns[j] >= lowX - Eps && columns[j] <= highX + Eps;
            }
            for (int i = 0; i < gridSize; i++)
            {
                inY[i] = rows[i] >= lowY - Eps && rows[i] <= highY + Eps;
            }

            double[] scores = new double[4];
            string[] names = { "TL", "TR", "BL", "BR" };
            bool[] rights = { false, true, false, true };
            bool[] tops = { true, true, false, false };
            for (int q = 0; q < 4; q++)
            {
                bool right = rights[q];
                bool top = tops[q];
                List<int> rowSel = new List<int>();
                for (int i = 0; i < gridSize; i++)
                {
                    if (!inY[i])
                    {
                        continue;
                    }
                    bool upper = top ? rows[i] >= centreY : rows[i] <= centreY;
                    if (upper)
                    {
                        rowSel.Add(i);
                    }
                }
                List<int> colSel = new List<int>();
                for (int j = 0; j < gridSize; j++)
                {
                    if (!inX[j])
                    {
                        continue;
                    }
                    bool leftHalf = right ? columns[j] >= centreX : columns[j] <= centreX;
                    if (leftHalf)
                    {
                        colSel.Add(j);
                    }
                }
                long cells = (long)rowSel.Count * (long)colSel.Count;
                if (cells == 0)
                {
                    scores[q] = 1.0;
                }
                else
                {
                    long sum = 0;
                    foreach (int i in rowSel)
                    {
                        int rowBase = i * gridSize;
                        foreach (int j in colSel)
                        {
                            if (grid[rowBase + j])
                            {
                                sum++;
                            }
                        }
                    }
                    scores[q] = 1.0 - (double)sum / (double)cells;
                }
            }
            return scores;
        }

        private static double ArrayMean(int[] values)
        {
            int n = values.Length;
            double[] tmp = new double[n];
            for (int i = 0; i < n; i++)
            {
                tmp[i] = values[i];
            }
            return PairwiseSum(tmp, 0, n) / n;
        }

        private static double ArrayStd(int[] values)
        {
            int n = values.Length;
            double mean = ArrayMean(values);
            double[] sq = new double[n];
            for (int i = 0; i < n; i++)
            {
                double d = values[i] - mean;
                sq[i] = d * d;
            }
            double sum = PairwiseSum(sq, 0, n);
            return Math.Sqrt(sum / n);
        }

        private static double CorrCoef(int[] xs, int[] ys)
        {
            int n = xs.Length;
            double meanX = ArrayMean(xs);
            double meanY = ArrayMean(ys);
            double[] xc = new double[n];
            double[] yc = new double[n];
            double[] prod = new double[n];
            double[] xx = new double[n];
            double[] yy = new double[n];
            for (int i = 0; i < n; i++)
            {
                xc[i] = xs[i] - meanX;
                yc[i] = ys[i] - meanY;
                prod[i] = xc[i] * yc[i];
                xx[i] = xc[i] * xc[i];
                yy[i] = yc[i] * yc[i];
            }
            double dotXY = PairwiseSum(prod, 0, n);
            double dotXX = PairwiseSum(xx, 0, n);
            double dotYY = PairwiseSum(yy, 0, n);
            double fact = n - 1;
            double covXY = dotXY / fact;
            double covXX = dotXX / fact;
            double covYY = dotYY / fact;
            double d0 = Math.Sqrt(covXX);
            double d1 = Math.Sqrt(covYY);
            double r = covXY / d0;
            r = r / d1;
            if (r > 1.0)
            {
                r = 1.0;
            }
            else if (r < -1.0)
            {
                r = -1.0;
            }
            return r;
        }

        private static AnalysisResult AnalyzeGeometry(GeometryData geometry, double[] frameRect, int gridSize)
        {
            double[] mbr = geometry.Mbr;
            double minX = mbr[0];
            double minY = mbr[1];
            double maxX = mbr[2];
            double maxY = mbr[3];
            double width = maxX - minX;
            double height = maxY - minY;
            double[] extent = ComputeDataExtent(mbr, frameRect, AnalyzePad, 0.0, 0.0);
            bool[] grid = Rasterize(geometry, extent, gridSize);
            List<int> rowsList = new List<int>();
            List<int> colsList = new List<int>();
            for (int i = 0; i < gridSize; i++)
            {
                int baseIndex = i * gridSize;
                for (int j = 0; j < gridSize; j++)
                {
                    if (grid[baseIndex + j])
                    {
                        rowsList.Add(i);
                        colsList.Add(j);
                    }
                }
            }
            int[] rowIdx = rowsList.ToArray();
            int[] colIdx = colsList.ToArray();

            double diagonalCorr = 0.0;
            if (rowsList.Count >= 2 && ArrayStd(colIdx) > 0.0 && ArrayStd(rowIdx) > 0.0)
            {
                diagonalCorr = Math.Abs(CorrCoef(colIdx, rowIdx));
            }
            double aspect = width / height;
            string kind;
            if (geometry.PartCount >= 2)
            {
                kind = "multi_part";
            }
            else if (diagonalCorr >= DiagonalCorrMin)
            {
                kind = "diagonal";
            }
            else if (aspect >= WideAspectMin)
            {
                kind = "wide";
            }
            else if (aspect <= TallAspectMax)
            {
                kind = "tall";
            }
            else
            {
                kind = "compact";
            }
            double[] corner = CornerScores(grid, mbr, extent, frameRect, gridSize);
            return new AnalysisResult
            {
                Mbr = new[] { minX, minY, maxX, maxY },
                AspectRatio = aspect,
                PartCount = geometry.PartCount,
                CentroidNorm = new[]
                {
                    (geometry.CentroidX - minX) / width,
                    (geometry.CentroidY - minY) / height,
                },
                DiagonalCorr = diagonalCorr,
                GeometryType = kind,
                CornerScores = corner,
                Width = width,
                Height = height,
                Area = geometry.Area,
                FrameRect = (double[])frameRect.Clone(),
                GridSize = gridSize,
            };
        }

        // --------------------------------------------------------------------------------------
        // Viewport (data extent)
        // --------------------------------------------------------------------------------------

        private static void ComputeShiftLimits(double[] mbr, double[] frameRect, double pad,
                                               out double limitX, out double limitY)
        {
            double minX = mbr[0];
            double minY = mbr[1];
            double maxX = mbr[2];
            double maxY = mbr[3];
            double fx = frameRect[0];
            double fy = frameRect[1];
            double fw = frameRect[2];
            double fh = frameRect[3];
            double scale = Math.Max((maxX - minX) * pad / fw, (maxY - minY) * pad / fh);
            double lx = 0.5 - (maxX - minX) / (fw * scale) / 2.0 - MinEdgeFraction;
            double ly = 0.5 - (maxY - minY) / (fh * scale) / 2.0 - MinEdgeFraction;
            limitX = Math.Max(0.0, lx);
            limitY = Math.Max(0.0, ly);
        }

        private static double[] ComputeDataExtent(double[] mbr, double[] frameRect, double pad, double dx, double dy)
        {
            double minX = mbr[0];
            double minY = mbr[1];
            double maxX = mbr[2];
            double maxY = mbr[3];
            double fx = frameRect[0];
            double fy = frameRect[1];
            double fw = frameRect[2];
            double fh = frameRect[3];
            double limitX;
            double limitY;
            ComputeShiftLimits(mbr, frameRect, pad, out limitX, out limitY);
            double cdx = Math.Min(Math.Max(dx, -limitX), limitX);
            double cdy = Math.Min(Math.Max(dy, -limitY), limitY);
            double scale = Math.Max((maxX - minX) * pad / fw, (maxY - minY) * pad / fh);
            double extentW = fw * scale;
            double extentH = fh * scale;
            double centreX = (minX + maxX) / 2.0 - cdx * extentW;
            double centreY = (minY + maxY) / 2.0 - cdy * extentH;
            return new[]
            {
                centreX - extentW / 2.0,
                centreY - extentH / 2.0,
                centreX + extentW / 2.0,
                centreY + extentH / 2.0,
            };
        }

        // --------------------------------------------------------------------------------------
        // Overlap evaluation helpers
        // --------------------------------------------------------------------------------------

        private static double EvaluateBaselineOverlap(GeometryData geometry, double[] frameRect, double[] mbr,
                                                      List<double[]> baselineRects, int gridSize)
        {
            double[] extent = ComputeDataExtent(mbr, frameRect, AnalyzePad, 0.0, 0.0);
            bool[] grid = Rasterize(geometry, extent, gridSize);
            int total = 0;
            for (int i = 0; i < grid.Length; i++)
            {
                if (grid[i])
                {
                    total++;
                }
            }
            bool[] union = new bool[grid.Length];
            double[] columns = CellCentresColumns(frameRect, gridSize);
            double[] rows = CellCentresRows(frameRect, gridSize);
            foreach (double[] rect in baselineRects)
            {
                MaskRange range = RectMaskRange(rect, columns, rows);
                for (int r = range.R0; r < range.R1; r++)
                {
                    int rowBase = r * gridSize;
                    for (int c = range.C0; c < range.C1; c++)
                    {
                        union[rowBase + c] = true;
                    }
                }
            }
            int covered = 0;
            for (int i = 0; i < grid.Length; i++)
            {
                if (grid[i] && union[i])
                {
                    covered++;
                }
            }
            return total > 0 ? (double)covered / (double)total : 0.0;
        }

        // --------------------------------------------------------------------------------------
        // Candidate arrangements
        // --------------------------------------------------------------------------------------

        private static List<AnchorPosition> AnchorPositions(string name, double[] size, double[] frameRect, double margin)
        {
            double width = size[0];
            double height = size[1];
            double fx = frameRect[0];
            double fy = frameRect[1];
            double fw = frameRect[2];
            double fh = frameRect[3];
            double left = fx + margin;
            double bottom = fy + margin;
            double right = fx + fw - margin;
            double top = fy + fh - margin;
            double freeW = right - left;
            double freeH = top - bottom;
            if (freeW <= 0.0 || freeH <= 0.0)
            {
                throw new ArgumentException("margin " + FormatFixed(margin, 3)
                    + " mm leaves no free area inside frame_rect " + FormatTuple(frameRect));
            }
            if (width > freeW + Eps || height > freeH + Eps)
            {
                throw new ArgumentException(name + " (" + FormatFixed(width, 1) + " x " + FormatFixed(height, 1)
                    + " mm) does not fit into frame_rect " + FormatTuple(frameRect) + " with margin "
                    + FormatFixed(margin, 1) + " mm (free area " + FormatFixed(freeW, 1) + " x "
                    + FormatFixed(freeH, 1) + " mm)");
            }
            double centreX = (left + right) / 2.0;
            double centreY = (bottom + top) / 2.0;

            List<AnchorPosition> positions = new List<AnchorPosition>();
            var seen = new HashSet<(double, double)>();
            foreach (var anchorDef in Anchors)
            {
                string anchor = anchorDef.Anchor;
                string xSide = anchorDef.XSide;
                string ySide = anchorDef.YSide;
                double x;
                double y;
                switch (xSide)
                {
                    case "L":
                        x = left;
                        break;
                    case "R":
                        x = right - width;
                        break;
                    case "C":
                        x = centreX - width / 2.0;
                        break;
                    case "l":
                        x = left + 0.25 * freeW - width / 2.0;
                        break;
                    default: // "r"
                        x = left + 0.75 * freeW - width / 2.0;
                        break;
                }
                switch (ySide)
                {
                    case "T":
                        y = top - height;
                        break;
                    case "B":
                        y = bottom;
                        break;
                    case "C":
                        y = centreY - height / 2.0;
                        break;
                    case "U":
                        y = bottom + 0.75 * freeH - height / 2.0;
                        break;
                    default: // "D"
                        y = bottom + 0.25 * freeH - height / 2.0;
                        break;
                }
                var key = (Round6(x), Round6(y));
                if (seen.Contains(key))
                {
                    continue;
                }
                seen.Add(key);
                positions.Add(new AnchorPosition
                {
                    Anchor = anchor,
                    XSide = xSide,
                    YSide = ySide,
                    X = x,
                    Y = y,
                    Width = width,
                    Height = height,
                });
            }
            return positions;
        }

        private static bool[,] PairLegal(List<AnchorPosition> aPositions, List<AnchorPosition> bPositions, double gap)
        {
            bool[,] legal = new bool[aPositions.Count, bPositions.Count];
            for (int ia = 0; ia < aPositions.Count; ia++)
            {
                AnchorPosition a = aPositions[ia];
                double ax = a.X;
                double ay = a.Y;
                double aw = a.Width;
                double ah = a.Height;
                for (int ib = 0; ib < bPositions.Count; ib++)
                {
                    AnchorPosition b = bPositions[ib];
                    double bx = b.X;
                    double by = b.Y;
                    double bw = b.Width;
                    double bh = b.Height;
                    bool apartX = (ax + aw + gap <= bx + Eps) || (bx + bw + gap <= ax + Eps);
                    bool apartY = (ay + ah + gap <= by + Eps) || (by + bh + gap <= ay + Eps);
                    legal[ia, ib] = apartX || apartY;
                }
            }
            return legal;
        }

        private static double Preference(string element, string xSide, string ySide)
        {
            double vertical;
            double horizontal;
            switch (element)
            {
                case "locator":
                    vertical = ySide == "T" ? 0.0 : ySide == "U" ? 0.6 : ySide == "C" ? 1.2 : ySide == "D" ? 2.2 : 2.8;
                    horizontal = xSide == "L" ? 0.4 : xSide == "l" ? 0.2 : xSide == "C" ? 0.5 : 0.0;
                    break;
                case "legend":
                    vertical = ySide == "T" ? 1.4 : ySide == "U" ? 1.0 : ySide == "C" ? 0.6 : ySide == "D" ? 0.1 : 0.0;
                    horizontal = xSide == "L" ? 0.4 : xSide == "l" ? 0.2 : xSide == "C" ? 1.0 : 0.0;
                    break;
                case "scalebar":
                    vertical = ySide == "T" ? 3.0 : ySide == "U" ? 1.4 : ySide == "C" ? 0.9 : ySide == "D" ? 0.3 : 0.0;
                    horizontal = xSide == "L" ? 0.0 : xSide == "l" ? 0.0 : xSide == "C" ? 0.4 : xSide == "r" ? 0.3 : 0.5;
                    break;
                default: // north_arrow
                    vertical = ySide == "T" ? 0.0 : ySide == "U" ? 0.2 : ySide == "C" ? 0.9 : ySide == "D" ? 1.8 : 2.6;
                    horizontal = xSide == "L" ? 0.0 : xSide == "l" ? 0.0 : xSide == "C" ? 1.2 : xSide == "r" ? 0.2 : 0.4;
                    break;
            }
            return vertical + horizontal;
        }

        private static double AdjacencyPenalty(string legendSide, string locatorSide)
        {
            if (legendSide == "C" || locatorSide == "C")
            {
                return 0.8;
            }
            return legendSide[0] == locatorSide[0] ? 0.0 : 1.5;
        }

        private static int AnchorIndex(List<AnchorPosition> positions, string anchor)
        {
            for (int i = 0; i < positions.Count; i++)
            {
                if (positions[i].Anchor == anchor)
                {
                    return i;
                }
            }
            throw new ArgumentException("baseline anchor " + anchor + " is not available");
        }

        private static CandidateData BuildCandidateArrangements(double[][] sizes, double[] frameRect, double margin)
        {
            List<AnchorPosition>[] positions = new List<AnchorPosition>[4];
            int[] counts = new int[4];
            for (int column = 0; column < 4; column++)
            {
                positions[column] = AnchorPositions(Elements[column], sizes[column], frameRect, margin);
                counts[column] = positions[column].Count;
            }

            bool[,] pair01 = PairLegal(positions[0], positions[1], MinElementGap);
            bool[,] pair02 = PairLegal(positions[0], positions[2], MinElementGap);
            bool[,] pair03 = PairLegal(positions[0], positions[3], MinElementGap);
            bool[,] pair12 = PairLegal(positions[1], positions[2], MinElementGap);
            bool[,] pair13 = PairLegal(positions[1], positions[3], MinElementGap);
            bool[,] pair23 = PairLegal(positions[2], positions[3], MinElementGap);

            List<int> comboList = new List<int>();
            for (int i0 = 0; i0 < counts[0]; i0++)
            {
                for (int i1 = 0; i1 < counts[1]; i1++)
                {
                    if (!pair01[i0, i1]) continue;
                    for (int i2 = 0; i2 < counts[2]; i2++)
                    {
                        if (!pair02[i0, i2] || !pair12[i1, i2]) continue;
                        for (int i3 = 0; i3 < counts[3]; i3++)
                        {
                            if (!pair03[i0, i3] || !pair13[i1, i3] || !pair23[i2, i3]) continue;
                            comboList.Add(i0);
                            comboList.Add(i1);
                            comboList.Add(i2);
                            comboList.Add(i3);
                        }
                    }
                }
            }

            int comboCount = comboList.Count / 4;
            if (comboCount == 0)
            {
                string sizesText = "[(" + FormatFixed(sizes[0][0], 1) + ", " + FormatFixed(sizes[0][1], 1) + "), ("
                    + FormatFixed(sizes[1][0], 1) + ", " + FormatFixed(sizes[1][1], 1) + "), ("
                    + FormatFixed(sizes[2][0], 1) + ", " + FormatFixed(sizes[2][1], 1) + "), ("
                    + FormatFixed(sizes[3][0], 1) + ", " + FormatFixed(sizes[3][1], 1) + ")]";
                throw new InvalidOperationException("no collision-free arrangement of " + sizesText
                    + " fits into frame_rect " + FormatTuple(frameRect) + " with margin "
                    + FormatFixed(margin, 1) + " mm");
            }

            int[] combos = comboList.ToArray();

            int[] baseline = new int[4];
            for (int column = 0; column < 4; column++)
            {
                baseline[column] = AnchorIndex(positions[column], BaselineLayout[column]);
            }

            int templateIndex = -1;
            for (int c = 0; c < comboCount; c++)
            {
                int baseIdx = c * 4;
                if (combos[baseIdx] == baseline[0] && combos[baseIdx + 1] == baseline[1]
                    && combos[baseIdx + 2] == baseline[2] && combos[baseIdx + 3] == baseline[3])
                {
                    templateIndex = c;
                    break;
                }
            }

            double[] penalty = new double[comboCount];
            for (int c = 0; c < comboCount; c++)
            {
                int baseIdx = c * 4;
                double value = 0.0;
                for (int column = 0; column < 4; column++)
                {
                    AnchorPosition pos = positions[column][combos[baseIdx + column]];
                    value += Preference(Elements[column], pos.XSide, pos.YSide);
                }
                AnchorPosition legendPos = positions[1][combos[baseIdx + 1]];
                AnchorPosition locatorPos = positions[0][combos[baseIdx + 0]];
                value += AdjacencyPenalty(legendPos.XSide, locatorPos.XSide);
                if (templateIndex == c)
                {
                    value += BaselineBonus;
                }
                penalty[c] = value;
            }

            return new CandidateData
            {
                Positions = positions,
                Combos = combos,
                ComboCount = comboCount,
                Penalty = penalty,
                Baseline = baseline,
                TemplateIndex = templateIndex,
            };
        }

        private static string CornerLabel(double[] rect, double[] frameRect)
        {
            double x = rect[0];
            double y = rect[1];
            double width = rect[2];
            double height = rect[3];
            double fx = frameRect[0];
            double fy = frameRect[1];
            double fw = frameRect[2];
            double fh = frameRect[3];
            string horizontal = x + width / 2.0 >= fx + fw / 2.0 ? "R" : "L";
            string vertical = y + height / 2.0 >= fy + fh / 2.0 ? "T" : "B";
            return vertical + horizontal;
        }

        private static List<double> ShiftValues(double limit, double step)
        {
            double reach = Math.Min(limit, ShiftLimit);
            double start = -reach;
            double stop = reach + step / 2.0;
            int length = (int)Math.Ceiling((stop - start) / step);
            List<double> raw = new List<double>(Math.Max(length, 0) + 3);
            for (int i = 0; i < length; i++)
            {
                raw.Add(i == 0 ? start : start + i * step);
            }
            raw.Add(0.0);
            raw.Add(reach);
            raw.Add(-reach);
            for (int i = 0; i < raw.Count; i++)
            {
                raw[i] = NpRound6(raw[i]);
            }
            raw.Sort();
            List<double> result = new List<double>();
            for (int i = 0; i < raw.Count; i++)
            {
                if (i == 0 || raw[i] > raw[i - 1])
                {
                    result.Add(raw[i]);
                }
            }
            return result;
        }

        private static double Round6(double value)
        {
            return Math.Round(value, 6, MidpointRounding.ToEven);
        }

        private static double NpRound6(double value)
        {
            double scaled = value * 1e6;
            return Math.Round(scaled, MidpointRounding.ToEven) / 1e6;
        }

        private static double NormalizeZero(double value)
        {
            return value == 0.0 ? 0.0 : value;
        }

        // --------------------------------------------------------------------------------------
        // Optimizer scoring
        // --------------------------------------------------------------------------------------

        private static void Score(CandidateData candidates, GeometryData geometry, double[] mbr, double[] frameRect,
                                  double pad, int gridSize, MaskRange[] masks, int[] offsets, List<double[]> shiftList,
                                  out double[] totals, out double[] occupied)
        {
            int shiftCount = shiftList.Count;
            int comboCount = candidates.ComboCount;
            totals = new double[shiftCount * comboCount];
            occupied = new double[shiftCount];

            int size = gridSize;
            int[] covered = new int[masks.Length];
            int[] prefix = new int[size * (size + 1)];

            for (int s = 0; s < shiftCount; s++)
            {
                double[] shift = shiftList[s];
                double[] extent = ComputeDataExtent(mbr, frameRect, pad, shift[0], shift[1]);
                bool[] grid = Rasterize(geometry, extent, size);
                int gridCount = 0;
                for (int r = 0; r < size; r++)
                {
                    int gridBase = r * size;
                    int prefBase = r * (size + 1);
                    int running = 0;
                    prefix[prefBase] = 0;
                    for (int c = 0; c < size; c++)
                    {
                        if (grid[gridBase + c])
                        {
                            running++;
                            gridCount++;
                        }
                        prefix[prefBase + c + 1] = running;
                    }
                }
                occupied[s] = Math.Max((double)gridCount, 1.0);

                for (int m = 0; m < masks.Length; m++)
                {
                    MaskRange range = masks[m];
                    int count = 0;
                    for (int r = range.R0; r < range.R1; r++)
                    {
                        int prefBase = r * (size + 1);
                        count += prefix[prefBase + range.C1] - prefix[prefBase + range.C0];
                    }
                    covered[m] = count;
                }

                int rowOffset = s * comboCount;
                for (int c = 0; c < comboCount; c++)
                {
                    int baseIdx = c * 4;
                    int sum = covered[offsets[0] + candidates.Combos[baseIdx]]
                              + covered[offsets[1] + candidates.Combos[baseIdx + 1]]
                              + covered[offsets[2] + candidates.Combos[baseIdx + 2]]
                              + covered[offsets[3] + candidates.Combos[baseIdx + 3]];
                    totals[rowOffset + c] = sum;
                }
            }
        }

        private static void BestOf(List<double[]> shiftList, double[] totals, double[] occupied, int comboCount,
                                   double[] penalty, double? baselineRatio, out int bestShift, out int bestCombo)
        {
            int shiftCount = shiftList.Count;
            double toleranceFloor = OverlapTolerance;

            double bestBucket = double.PositiveInfinity;
            for (int s = 0; s < shiftCount; s++)
            {
                double occ = occupied[s];
                double tolerance = Math.Max(toleranceFloor, 1.0 / occ);
                int rowOffset = s * comboCount;
                for (int c = 0; c < comboCount; c++)
                {
                    double ratio = totals[rowOffset + c] / occ;
                    double bucket = Math.Floor(ratio / tolerance);
                    if (baselineRatio.HasValue && ratio > baselineRatio.Value + 1e-12)
                    {
                        bucket = double.PositiveInfinity;
                    }
                    if (bucket < bestBucket)
                    {
                        bestBucket = bucket;
                    }
                }
            }

            double bestKey = double.PositiveInfinity;
            bestShift = -1;
            bestCombo = -1;
            for (int s = 0; s < shiftCount; s++)
            {
                double occ = occupied[s];
                double tolerance = Math.Max(toleranceFloor, 1.0 / occ);
                double shiftPenalty = ShiftWeight * (Math.Abs(shiftList[s][0]) + Math.Abs(shiftList[s][1]));
                int rowOffset = s * comboCount;
                for (int c = 0; c < comboCount; c++)
                {
                    double ratio = totals[rowOffset + c] / occ;
                    double bucket = Math.Floor(ratio / tolerance);
                    if (baselineRatio.HasValue && ratio > baselineRatio.Value + 1e-12)
                    {
                        bucket = double.PositiveInfinity;
                    }
                    if (bucket == bestBucket)
                    {
                        double key = penalty[c] + shiftPenalty;
                        if (key < bestKey)
                        {
                            bestKey = key;
                            bestShift = s;
                            bestCombo = c;
                        }
                    }
                }
            }
        }

        // --------------------------------------------------------------------------------------
        // Standard test regions
        // --------------------------------------------------------------------------------------

        private static double[] Linspace(double start, double stop, int num, bool endpoint = true)
        {
            int div = endpoint ? num - 1 : num;
            double delta = stop - start;
            double step = delta / div;
            double[] values = new double[num];
            for (int i = 0; i < num; i++)
            {
                values[i] = start + i * step;
            }
            return values;
        }

        private static List<double[]> MakeRing(double[] xs, double[] ys)
        {
            int n = xs.Length;
            List<double[]> ring = new List<double[]>(n);
            for (int i = 0; i < n; i++)
            {
                ring.Add(new[] { xs[i] + SampleOriginX, ys[i] + SampleOriginY });
            }
            return ring;
        }

        private static List<double[]> Blob(double centreX, double centreY, double radiusX, double radiusY,
                                           double wobble = 0.16, int count = 72, double phase = 0.6)
        {
            double[] angle = Linspace(0.0, 2.0 * Math.PI, count, false);
            double[] xs = new double[count];
            double[] ys = new double[count];
            for (int i = 0; i < count; i++)
            {
                double a = angle[i];
                double radius = 1.0 + wobble * Math.Sin(3.0 * a + phase)
                                + 0.08 * Math.Cos(5.0 * a + phase + 0.5);
                xs[i] = centreX + radiusX * radius * Math.Cos(a);
                ys[i] = centreY + radiusY * radius * Math.Sin(a);
            }
            return MakeRing(xs, ys);
        }

        private static double[] Gradient1D(double[] f)
        {
            int n = f.Length;
            double[] g = new double[n];
            g[0] = f[1] - f[0];
            g[n - 1] = f[n - 1] - f[n - 2];
            for (int i = 1; i < n - 1; i++)
            {
                g[i] = (f[i + 1] - f[i - 1]) / 2.0;
            }
            return g;
        }

        private static List<double[]> Band(double[] centreX, double[] centreY, double[] halfWidth)
        {
            int n = centreX.Length;
            double[] tx = Gradient1D(centreX);
            double[] ty = Gradient1D(centreY);
            double[] nx = new double[n];
            double[] ny = new double[n];
            for (int i = 0; i < n; i++)
            {
                double norm = Math.Sqrt(tx[i] * tx[i] + ty[i] * ty[i]);
                tx[i] = tx[i] / norm;
                ty[i] = ty[i] / norm;
                nx[i] = -ty[i];
                ny[i] = tx[i];
            }
            double[] xs = new double[2 * n];
            double[] ys = new double[2 * n];
            int pos = 0;
            for (int i = 0; i < n; i++)
            {
                xs[pos] = centreX[i] + nx[i] * halfWidth[i];
                ys[pos] = centreY[i] + ny[i] * halfWidth[i];
                pos++;
            }
            for (int i = n - 1; i >= 0; i--)
            {
                xs[pos] = centreX[i] - nx[i] * halfWidth[i];
                ys[pos] = centreY[i] - ny[i] * halfWidth[i];
                pos++;
            }
            return MakeRing(xs, ys);
        }

        // --------------------------------------------------------------------------------------
        // Small helpers
        // --------------------------------------------------------------------------------------

        private static string FormatFixed(double value, int digits)
        {
            return value.ToString("F" + digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        }

        private static string FormatTuple(double[] values)
        {
            return "(" + FormatDoubleRepr(values[0]) + ", " + FormatDoubleRepr(values[1]) + ", "
                + FormatDoubleRepr(values[2]) + ", " + FormatDoubleRepr(values[3]) + ")";
        }

        private static string FormatDoubleRepr(double value)
        {
            string text = value.ToString("R", CultureInfo.InvariantCulture);
            if (!text.Contains(".") && !text.Contains("E") && !text.Contains("e"))
            {
                text += ".0";
            }
            return text;
        }

        private static JsonArray DoubleArray(params double[] values)
        {
            JsonArray arr = new JsonArray();
            for (int i = 0; i < values.Length; i++)
            {
                arr.Add(JsonValue.Create(values[i]));
            }
            return arr;
        }
    }
}

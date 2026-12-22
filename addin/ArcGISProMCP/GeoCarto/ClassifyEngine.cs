// Ported from GeoCarto-Pro v0.8.1 (MIT License, Copyright (c) 2026 GeoCarto-Pro Contributors).
// Original: python/geocarto_pro/classify_engine.py. See THIRD_PARTY_NOTICES.md.
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;

namespace ArcGISProMCP.GeoCarto
{
    internal static class ClassifyEngine
    {
        private static readonly string[] Methods = { "auto", "jenks", "nice", "log" };
        private static readonly double[] NiceMultiples = { 1.0, 2.0, 2.5, 5.0, 10.0 };
        private static readonly double[] LadderMultiples = { 1.0, 2.0, 2.5, 5.0 };

        private const string Dash = "\u2013";
        private const string Minus = "-";
        private const double Tiny = 1e-15;
        private const int SampleLimit = 1200;

        // ---------------------------------------------------------------------
        // public entry point
        // ---------------------------------------------------------------------

        public static System.Text.Json.Nodes.JsonObject AutoBreaks(
            System.Text.Json.Nodes.JsonArray values,
            int classes = 7,
            string method = "auto")
        {
            if (method is null)
            {
                method = "auto";
            }
            else
            {
                method = method.Trim().ToLowerInvariant();
            }
            if (Array.IndexOf(Methods, method) < 0)
            {
                throw new ArgumentException("method must be one of auto, jenks, nice, log");
            }
            if (classes < 1)
            {
                throw new ArgumentException("classes must be a positive integer");
            }

            List<double> data = Numbers(values);
            if (data.Count == 0)
            {
                throw new ArgumentException("auto_breaks needs at least one finite numeric value");
            }
            data.Sort();
            double lower = data[0];
            double upper = data[data.Count - 1];
            if (lower == upper)
            {
                return ConstantResult(lower);
            }

            List<double> sample = Sample(data);
            double skewness = Skewness(sample);
            if (classes == 1)
            {
                return SingleResult(lower, upper, method, skewness);
            }

            if (method == "auto")
            {
                if (CrossesZero(lower, upper))
                {
                    return ZeroCenteredResult(sample, lower, upper, classes, skewness);
                }
                if (IsExtremeRight(sample, lower, upper, skewness))
                {
                    return LogResult(sample, lower, upper, classes, skewness);
                }
                return JenksResult(sample, lower, upper, classes, skewness);
            }
            if (method == "log")
            {
                return LogResult(sample, lower, upper, classes, skewness);
            }
            if (method == "nice")
            {
                return NiceResult(lower, upper, classes, skewness);
            }
            return JenksResult(sample, lower, upper, classes, skewness);
        }

        // ---------------------------------------------------------------------
        // input handling and basic statistics
        // ---------------------------------------------------------------------

        private static List<double> Numbers(JsonArray? values)
        {
            var result = new List<double>();
            if (values is null)
            {
                return result;
            }
            CollectNumbers(values, result);
            return result;
        }

        private static void CollectNumbers(JsonNode? node, List<double> result)
        {
            if (node is null)
            {
                return;
            }
            if (node is JsonArray array)
            {
                foreach (JsonNode? item in array)
                {
                    CollectNumbers(item, result);
                }
                return;
            }
            if (node is JsonObject)
            {
                // Python's _numbers would iterate object keys; JSON inputs here are numeric arrays
                // (or nested numeric arrays), so objects are treated as non-numeric and skipped.
                return;
            }
            if (node is not JsonValue value)
            {
                return;
            }

            if (TryGetNumeric(value, out double number))
            {
                if (double.IsFinite(number))
                {
                    result.Add(number);
                }
                return;
            }
            if (value.TryGetValue<bool>(out bool boolean))
            {
                result.Add(boolean ? 1.0 : 0.0);
                return;
            }
            if (value.TryGetValue<string>(out string? text))
            {
                if (TryParsePythonFloat(text, out number) && double.IsFinite(number))
                {
                    result.Add(number);
                }
            }
        }

        private static bool TryGetNumeric(JsonValue value, out double number)
        {
            if (value.TryGetValue<double>(out double d))
            {
                number = d;
                return true;
            }
            if (value.TryGetValue<float>(out float f))
            {
                number = f;
                return true;
            }
            if (value.TryGetValue<decimal>(out decimal m))
            {
                number = (double)m;
                return true;
            }
            if (value.TryGetValue<long>(out long l))
            {
                number = l;
                return true;
            }
            if (value.TryGetValue<int>(out int i))
            {
                number = i;
                return true;
            }
            if (value.TryGetValue<short>(out short s))
            {
                number = s;
                return true;
            }
            if (value.TryGetValue<sbyte>(out sbyte sb))
            {
                number = sb;
                return true;
            }
            if (value.TryGetValue<ulong>(out ulong ul))
            {
                number = ul;
                return true;
            }
            if (value.TryGetValue<uint>(out uint ui))
            {
                number = ui;
                return true;
            }
            if (value.TryGetValue<ushort>(out ushort us))
            {
                number = us;
                return true;
            }
            if (value.TryGetValue<byte>(out byte b))
            {
                number = b;
                return true;
            }
            number = 0.0;
            return false;
        }

        private static bool TryParsePythonFloat(string? text, out double number)
        {
            number = 0.0;
            if (text is null)
            {
                return false;
            }
            string trimmed = text.Trim();
            if (trimmed.Length == 0)
            {
                return false;
            }
            if (trimmed.IndexOf('_') >= 0)
            {
                var cleaned = new StringBuilder(trimmed.Length);
                for (int i = 0; i < trimmed.Length; i++)
                {
                    char c = trimmed[i];
                    if (c == '_')
                    {
                        if (i == 0 || i == trimmed.Length - 1 ||
                            !IsAsciiDigit(trimmed[i - 1]) || !IsAsciiDigit(trimmed[i + 1]))
                        {
                            return false;
                        }
                        continue;
                    }
                    cleaned.Append(c);
                }
                trimmed = cleaned.ToString();
            }
            return double.TryParse(
                trimmed,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out number);
        }

        private static bool IsAsciiDigit(char c)
        {
            return c >= '0' && c <= '9';
        }

        private static List<double> Sample(List<double> values, int limit = SampleLimit)
        {
            if (values.Count <= limit)
            {
                return values;
            }
            double step = (values.Count - 1) / (double)(limit - 1);
            var sampled = new List<double>(limit);
            for (int i = 0; i < limit; i++)
            {
                sampled.Add(values[(int)Math.Round(i * step, MidpointRounding.ToEven)]);
            }
            return sampled;
        }

        private static double Quantile(List<double> sortedValues, double q)
        {
            if (sortedValues.Count == 0)
            {
                throw new ArgumentException("quantile of empty data");
            }
            if (q <= 0.0)
            {
                return sortedValues[0];
            }
            if (q >= 1.0)
            {
                return sortedValues[sortedValues.Count - 1];
            }
            double position = (sortedValues.Count - 1) * q;
            int low = (int)Math.Floor(position);
            int high = (int)Math.Ceiling(position);
            double fraction = position - low;
            return sortedValues[low] * (1.0 - fraction) + sortedValues[high] * fraction;
        }

        // Python 3.12+ uses Neumaier compensated summation for floats in built-in sum().
        private static double PythonSum(IReadOnlyList<double> values)
        {
            double sum = 0.0;
            double compensation = 0.0;
            for (int i = 0; i < values.Count; i++)
            {
                double x = values[i];
                if (!double.IsFinite(sum) || !double.IsFinite(x))
                {
                    sum += x;
                    compensation = 0.0;
                    continue;
                }
                double t = sum + x;
                if (!double.IsFinite(t))
                {
                    sum = t;
                    compensation = 0.0;
                    continue;
                }
                if (Math.Abs(sum) >= Math.Abs(x))
                {
                    compensation += (sum - t) + x;
                }
                else
                {
                    compensation += (x - t) + sum;
                }
                sum = t;
            }
            return sum + compensation;
        }

        private static double Skewness(List<double> values)
        {
            int count = values.Count;
            if (count < 2)
            {
                return 0.0;
            }
            double mean = PythonSum(values) / count;

            var squared = new List<double>(count);
            for (int i = 0; i < count; i++)
            {
                double difference = values[i] - mean;
                squared.Add(Math.Pow(difference, 2.0));
            }
            double second = PythonSum(squared) / count;
            if (second <= 0.0)
            {
                return 0.0;
            }
            double deviation = Math.Sqrt(second);

            var cubed = new List<double>(count);
            for (int i = 0; i < count; i++)
            {
                double z = (values[i] - mean) / deviation;
                cubed.Add(Math.Pow(z, 3.0));
            }
            return PythonSum(cubed) / count;
        }

        // ---------------------------------------------------------------------
        // tidy numbers, Python rounding and labels
        // ---------------------------------------------------------------------

        private static double RoundPython(double value, int digits)
        {
            if (!double.IsFinite(value) || value == 0.0)
            {
                return value;
            }
            // Every finite double at or above 2^52 is an integer, so decimal rounding is a no-op.
            if (Math.Abs(value) >= 4503599627370496.0)
            {
                return value;
            }
            if (digits == 0)
            {
                return Math.Round(value, MidpointRounding.ToEven);
            }

            bool negative = value < 0.0;
            double absolute = Math.Abs(value);
            string text = FormatAbsFixed(absolute, digits, group: false, trimTrailingZeros: false);
            double result = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
            return negative ? -result : result;
        }

        // Exact binary-value decimal rounding with round-half-to-even, matching Python's
        // round(float, ndigits) and fixed-point float formatting.
        private static string RoundAbsToScaledIntegerString(double absValue, int decimals)
        {
            if (absValue == 0.0)
            {
                return "0";
            }
            long bits = BitConverter.DoubleToInt64Bits(absValue);
            int exponentBits = (int)((bits >> 52) & 0x7FFL);
            long fractionBits = bits & 0x000FFFFFFFFFFFFFL;

            BigInteger mantissa;
            int exponent;
            if (exponentBits == 0)
            {
                mantissa = fractionBits;
                exponent = -1074;
            }
            else
            {
                mantissa = (1L << 52) | fractionBits;
                exponent = exponentBits - 1023 - 52;
            }

            BigInteger scale = BigInteger.Pow(10, decimals);
            BigInteger numerator = mantissa * scale;
            BigInteger scaled;
            if (exponent >= 0)
            {
                scaled = numerator << exponent;
            }
            else
            {
                BigInteger denominator = BigInteger.One << (-exponent);
                scaled = BigInteger.DivRem(numerator, denominator, out BigInteger remainder);
                BigInteger twiceRemainder = remainder << 1;
                if (twiceRemainder > denominator ||
                    (twiceRemainder == denominator && !scaled.IsEven))
                {
                    scaled += BigInteger.One;
                }
            }
            return scaled.ToString(CultureInfo.InvariantCulture);
        }

        private static string FormatAbsFixed(
            double absValue,
            int decimals,
            bool group,
            bool trimTrailingZeros)
        {
            string digits = RoundAbsToScaledIntegerString(absValue, decimals);
            string text;
            if (decimals == 0)
            {
                text = digits;
            }
            else if (digits.Length <= decimals)
            {
                text = "0." + new string('0', decimals - digits.Length) + digits;
            }
            else
            {
                int split = digits.Length - decimals;
                text = digits.Substring(0, split) + "." + digits.Substring(split);
            }

            if (trimTrailingZeros && decimals > 0)
            {
                text = text.TrimEnd('0').TrimEnd('.');
            }
            if (group)
            {
                text = GroupThousandsWithSpaces(text);
            }
            return text;
        }

        private static string GroupThousandsWithSpaces(string text)
        {
            int dotIndex = text.IndexOf('.');
            string integerPart = dotIndex >= 0 ? text.Substring(0, dotIndex) : text;
            string fractionPart = dotIndex >= 0 ? text.Substring(dotIndex) : string.Empty;
            if (integerPart.Length <= 3)
            {
                return text;
            }

            var builder = new StringBuilder(text.Length + integerPart.Length / 3);
            int firstGroup = integerPart.Length % 3;
            if (firstGroup == 0)
            {
                firstGroup = 3;
            }
            builder.Append(integerPart, 0, firstGroup);
            for (int i = firstGroup; i < integerPart.Length; i += 3)
            {
                builder.Append(' ');
                builder.Append(integerPart, i, 3);
            }
            builder.Append(fractionPart);
            return builder.ToString();
        }

        private static double Clean(double value)
        {
            if (Math.Abs(value) < Tiny)
            {
                return 0.0;
            }
            double rounded = Math.Round(value, MidpointRounding.ToEven);
            if (Math.Abs(value - rounded) < Math.Max(Tiny, 1e-12 * Math.Abs(value)))
            {
                return rounded;
            }
            return RoundPython(value, 12);
        }

        private static double NiceStep(double value)
        {
            if (!double.IsFinite(value) || value <= 0.0)
            {
                return 1.0;
            }
            int exponent = (int)Math.Floor(Math.Log10(value));
            double baseValue = Math.Pow(10.0, exponent);
            double tolerance = 1e-9 * Math.Max(baseValue, Math.Abs(value));
            foreach (double multiple in NiceMultiples)
            {
                if (multiple * baseValue >= value - tolerance)
                {
                    return Clean(multiple * baseValue);
                }
            }
            return Clean(10.0 * baseValue);
        }

        private static double NiceCeil(double value)
        {
            if (!double.IsFinite(value) || value <= 0.0)
            {
                return 0.0;
            }
            int exponent = (int)Math.Floor(Math.Log10(value));
            double baseValue = Math.Pow(10.0, exponent);
            double tolerance = 1e-9 * Math.Max(baseValue, Math.Abs(value));
            foreach (double multiple in NiceMultiples)
            {
                if (multiple * baseValue >= value - tolerance)
                {
                    return Clean(multiple * baseValue);
                }
            }
            return Clean(10.0 * baseValue);
        }

        private static double NiceFloor(double value)
        {
            if (!double.IsFinite(value) || value <= 0.0)
            {
                return 0.0;
            }
            int exponent = (int)Math.Floor(Math.Log10(value));
            double baseValue = Math.Pow(10.0, exponent);
            double tolerance = 1e-9 * Math.Max(baseValue, Math.Abs(value));
            for (int i = NiceMultiples.Length - 1; i >= 0; i--)
            {
                double multiple = NiceMultiples[i];
                if (multiple * baseValue <= value + tolerance)
                {
                    return Clean(multiple * baseValue);
                }
            }
            return Clean(baseValue);
        }

        private static int SpanDecimals(double span)
        {
            if (!double.IsFinite(span) || span <= 0.0)
            {
                return 0;
            }
            if (span >= 50.0)
            {
                return 0;
            }
            int decimals = (int)Math.Ceiling(-Math.Log10(span)) + 1;
            return Math.Min(8, Math.Max(0, decimals));
        }

        private static int DecimalPlaces(IReadOnlyList<double> values)
        {
            int decimals = 0;
            foreach (double value in values)
            {
                if (!double.IsFinite(value) || Math.Abs(value) < Tiny)
                {
                    continue;
                }
                bool found = false;
                for (int place = 0; place <= 6; place++)
                {
                    double rounded = RoundPython(value, place);
                    if (Math.Abs(value - rounded) <= Math.Max(Tiny, 1e-9 * Math.Abs(value)))
                    {
                        decimals = Math.Max(decimals, place);
                        found = true;
                        break;
                    }
                }
                if (!found)
                {
                    decimals = Math.Max(decimals, 4);
                }
            }
            return decimals;
        }

        private static string FormatNumber(double value, int decimals)
        {
            if (Math.Abs(value) < Tiny)
            {
                value = 0.0;
            }
            string sign = value < 0.0 ? Minus : string.Empty;
            string text = FormatAbsFixed(
                Math.Abs(value),
                decimals,
                group: true,
                trimTrailingZeros: true);
            return sign + text;
        }

        private static List<string> BuildLabels(
            IReadOnlyList<double> breaks,
            bool capped = false,
            int? decimals = null,
            bool openLow = false)
        {
            int classes = breaks.Count - 1;
            bool useOpenLow = openLow &&
                classes >= 2 &&
                breaks[0] >= 0.0 &&
                breaks[1] > 0.0 &&
                breaks[0] < breaks[1] * 0.25;

            int actualDecimals;
            if (decimals is null)
            {
                int start = useOpenLow ? 1 : 0;
                int end = (capped && classes >= 2) ? breaks.Count - 1 : breaks.Count;
                IReadOnlyList<double> shown;
                if (end > start)
                {
                    var sliced = new List<double>(end - start);
                    for (int i = start; i < end; i++)
                    {
                        sliced.Add(breaks[i]);
                    }
                    shown = sliced;
                }
                else
                {
                    shown = breaks;
                }
                actualDecimals = DecimalPlaces(shown);
            }
            else
            {
                actualDecimals = decimals.Value;
            }

            Func<double, string> format = v => FormatNumber(v, actualDecimals);
            var labels = new List<string>(Math.Max(classes, 0));
            for (int index = 0; index < classes; index++)
            {
                double lower = breaks[index];
                double upper = breaks[index + 1];
                if (capped && index == classes - 1)
                {
                    labels.Add("> " + format(breaks[breaks.Count - 2]));
                }
                else if (index == 0 && ((lower <= 0.0 && upper > 0.0) || useOpenLow))
                {
                    labels.Add("< " + format(upper));
                }
                else
                {
                    string separator = (lower < 0.0 || upper < 0.0)
                        ? " " + Dash + " "
                        : Dash;
                    labels.Add(format(lower) + separator + format(upper));
                }
            }
            return labels;
        }

        private static JsonObject BuildResult(
            IReadOnlyList<double> breaks,
            string method,
            double skewness,
            bool capped = false,
            int? decimals = null,
            bool openLow = false)
        {
            var breaksNode = new JsonArray();
            foreach (double value in breaks)
            {
                breaksNode.Add(JsonValue.Create(Clean(value)));
            }

            var labelsNode = new JsonArray();
            foreach (string label in BuildLabels(breaks, capped, decimals, openLow))
            {
                labelsNode.Add(JsonValue.Create(label));
            }

            return new JsonObject
            {
                ["breaks"] = breaksNode,
                ["labels"] = labelsNode,
                ["method_used"] = JsonValue.Create(method),
                ["skewness"] = JsonValue.Create(RoundPython(skewness, 6)),
                ["capped"] = JsonValue.Create(capped),
            };
        }

        private static JsonObject ConstantResult(double value)
        {
            double cleaned = Clean(value);
            var breaks = new JsonArray();
            breaks.Add(JsonValue.Create(cleaned));
            breaks.Add(JsonValue.Create(cleaned));

            var labels = new JsonArray();
            labels.Add(JsonValue.Create("= " + FormatNumber(value, DecimalPlaces(new double[] { value }))));

            return new JsonObject
            {
                ["breaks"] = breaks,
                ["labels"] = labels,
                ["method_used"] = JsonValue.Create("constant"),
                ["skewness"] = JsonValue.Create(0.0),
                ["capped"] = JsonValue.Create(false),
            };
        }

        private static JsonObject SingleResult(double lower, double upper, string method, double skewness)
        {
            return BuildResult(new double[] { lower, upper }, method, skewness, false);
        }

        // ---------------------------------------------------------------------
        // natural breaks (Jenks)
        // ---------------------------------------------------------------------

        private static List<double> JenksUpper(List<double> values, int classes)
        {
            var data = new List<double>(values);
            data.Sort();
            List<double> sample = Sample(data);
            if (sample.Count > SampleLimit)
            {
                double step = (sample.Count - 1) / 1199.0;
                var resampled = new List<double>(SampleLimit);
                for (int i = 0; i < SampleLimit; i++)
                {
                    resampled.Add(sample[(int)Math.Round(i * step, MidpointRounding.ToEven)]);
                }
                sample = resampled;
            }

            int n = sample.Count;
            int unique = new HashSet<double>(sample).Count;
            int k = Math.Max(1, Math.Min(classes, unique));
            if (k <= 1)
            {
                return new List<double> { sample[sample.Count - 1] };
            }

            var lower = new int[n + 1][];
            var cost = new double[n + 1][];
            for (int i = 0; i <= n; i++)
            {
                lower[i] = new int[k + 1];
                cost[i] = new double[k + 1];
            }
            for (int j = 1; j <= k; j++)
            {
                lower[1][j] = 1;
                for (int i = 2; i <= n; i++)
                {
                    cost[i][j] = double.PositiveInfinity;
                }
            }

            for (int length = 2; length <= n; length++)
            {
                double firstSum = 0.0;
                double secondSum = 0.0;
                double count = 0.0;
                double variance = 0.0;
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
                            double candidate = variance + cost[previous][j - 1];
                            if (cost[length][j] >= candidate)
                            {
                                lower[length][j] = index;
                                cost[length][j] = candidate;
                            }
                        }
                    }
                }
                lower[length][1] = 1;
                cost[length][1] = variance;
            }

            var bounds = new double[k];
            bounds[k - 1] = sample[sample.Count - 1];
            int cursor = n;
            for (int j = k; j >= 2; j--)
            {
                int cut = lower[cursor][j] - 2;
                bounds[j - 2] = sample[cut];
                cursor = lower[cursor][j] - 1;
            }
            return new List<double>(bounds);
        }

        private static JsonObject JenksResult(
            List<double> values,
            double lower,
            double upper,
            int classes,
            double skewness)
        {
            if (classes <= 1)
            {
                return SingleResult(lower, upper, "jenks", skewness);
            }
            double span = upper - lower;
            int decimals = SpanDecimals(span);
            double step = Math.Pow(10.0, -decimals);
            double start = Clean(Math.Floor(lower / step) * step);

            var raw = new List<double>();
            foreach (double value in JenksUpper(values, classes))
            {
                raw.Add(Clean(RoundPython(value, decimals)));
            }

            var bounds = new List<double>();
            for (int index = 0; index < raw.Count; index++)
            {
                double value = raw[index];
                double floor = bounds.Count == 0 ? start : bounds[bounds.Count - 1];
                if (value <= floor)
                {
                    if (index == 0 && raw.Count > 1)
                    {
                        value = Clean(RoundPython(
                            start + (raw[1] - start) / 2.0,
                            decimals));
                    }
                    if (value <= floor)
                    {
                        value = Clean(floor + step);
                    }
                }
                bounds.Add(value);
            }
            if (bounds[bounds.Count - 1] < upper)
            {
                double target = Clean(Math.Ceiling(upper / step - 1e-9) * step);
                if (bounds.Count > 1 && target <= bounds[bounds.Count - 2])
                {
                    target = Clean(bounds[bounds.Count - 2] + step);
                }
                bounds[bounds.Count - 1] = target;
            }

            var breaks = new List<double>(bounds.Count + 1) { start };
            breaks.AddRange(bounds);
            return BuildResult(breaks, "jenks", skewness, false, decimals);
        }

        // ---------------------------------------------------------------------
        // equal intervals on a tidy step
        // ---------------------------------------------------------------------

        private static JsonObject NiceResult(
            double lower,
            double upper,
            int classes,
            double skewness)
        {
            if (classes <= 1)
            {
                return SingleResult(lower, upper, "nice", skewness);
            }
            double span = upper - lower;
            double step = NiceStep(span / classes);
            if (step <= 0.0)
            {
                step = span / classes;
            }
            double start = Clean(Math.Floor(lower / step) * step);

            var bounds = new List<double>();
            for (int index = 1; index <= classes; index++)
            {
                double value = Clean(start + index * step);
                if (bounds.Count > 0 && value <= bounds[bounds.Count - 1])
                {
                    value = Clean(bounds[bounds.Count - 1] + step);
                }
                bounds.Add(value);
            }
            if (bounds[bounds.Count - 1] < upper)
            {
                double target = Clean(Math.Ceiling(upper / step - 1e-9) * step);
                if (bounds.Count > 1 && target <= bounds[bounds.Count - 2])
                {
                    target = Clean(bounds[bounds.Count - 2] + step);
                }
                bounds[bounds.Count - 1] = target;
            }

            int decimals = DecimalPlaces(new double[] { start, step });
            var breaks = new List<double>(bounds.Count + 1) { start };
            breaks.AddRange(bounds);
            return BuildResult(breaks, "nice", skewness, false, decimals);
        }

        // ---------------------------------------------------------------------
        // log ladder for extremely right-skewed data
        // ---------------------------------------------------------------------

        private static double LogAnchor(List<double> values, double lower, double upper)
        {
            double anchor = 0.0;
            double[] quantiles = { 0.05, 0.10, 0.25, 0.50, 0.75, 0.90, 0.99 };
            foreach (double q in quantiles)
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
                foreach (double value in values)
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
            {
                anchor = Math.Max(lower, NiceCeil(upper / 100.0));
            }
            if (upper > 0.0)
            {
                anchor = Math.Max(anchor, upper * 1e-9);
            }
            return Math.Min(Math.Max(anchor, lower), upper);
        }

        private static List<double> LadderCandidates(double lower, double upper, double anchor)
        {
            if (upper <= anchor)
            {
                return new List<double>();
            }
            int lowExponent = anchor > 0.0
                ? (int)Math.Floor(Math.Log10(anchor))
                : (int)Math.Floor(Math.Log10(upper));
            int highExponent = (int)Math.Floor(Math.Log10(upper));
            var candidates = new HashSet<double>();
            for (int exponent = highExponent; exponent >= lowExponent; exponent--)
            {
                double baseValue = Math.Pow(10.0, exponent);
                foreach (double multiple in LadderMultiples)
                {
                    double value = Clean(multiple * baseValue);
                    if (lower < value && value >= anchor && value < upper)
                    {
                        candidates.Add(value);
                    }
                }
            }
            var sorted = candidates.ToList();
            sorted.Sort();
            return sorted;
        }

        private static List<double> LadderThresholds(
            List<double> values,
            double lower,
            double upper,
            int count)
        {
            if (count <= 0 || upper <= lower)
            {
                return new List<double>();
            }
            double anchor = LogAnchor(values, lower, upper);
            List<double> candidates = LadderCandidates(lower, upper, anchor);
            if (candidates.Count == 0)
            {
                return new List<double>();
            }

            List<double> chosen;
            if (candidates.Count > count)
            {
                if (count == 1)
                {
                    chosen = new List<double> { candidates[candidates.Count / 2] };
                }
                else
                {
                    var indices = new SortedSet<int>();
                    for (int i = 0; i < count; i++)
                    {
                        double raw = (double)i * (candidates.Count - 1) / (count - 1);
                        indices.Add((int)Math.Round(raw, MidpointRounding.ToEven));
                    }
                    chosen = new List<double>(indices.Count);
                    foreach (int index in indices)
                    {
                        chosen.Add(candidates[index]);
                    }
                }
            }
            else
            {
                chosen = new List<double>(candidates);
            }

            var thresholds = new List<double>(Math.Min(count, chosen.Count));
            for (int i = 0; i < chosen.Count && i < count; i++)
            {
                thresholds.Add(Clean(chosen[i]));
            }
            return thresholds;
        }

        private static (double Cap, bool Capped) ChooseCap(
            List<double> values,
            double lower,
            double upper,
            int classes)
        {
            if (classes < 2 || upper <= 0.0 || lower >= upper)
            {
                return (upper, false);
            }
            double minimum = NiceFloor(lower + (upper - lower) / 1000.0);
            double[] quantiles = { 0.995, 0.99, 0.975, 0.95, 0.90, 0.75 };
            foreach (double q in quantiles)
            {
                double value = Quantile(values, q);
                if (value <= lower)
                {
                    continue;
                }
                double cap = Math.Max(NiceCeil(value), minimum);
                if (lower < cap && cap <= upper * 0.75)
                {
                    return (cap, true);
                }
            }
            double fallback = Math.Max(NiceCeil(upper / 10.0), minimum);
            if (lower < fallback && fallback <= upper * 0.75)
            {
                return (fallback, true);
            }
            return (upper, false);
        }

        private static JsonObject LogResult(
            List<double> values,
            double lower,
            double upper,
            int classes,
            double skewness)
        {
            if (lower < 0.0)
            {
                throw new ArgumentException("method=\"log\" requires non-negative values");
            }
            if (classes <= 1)
            {
                return SingleResult(lower, upper, "log_ladder", skewness);
            }

            (double cap, bool capped) = ChooseCap(values, lower, upper, classes);
            int internalCount = capped ? classes - 2 : classes - 1;
            List<double> internals = LadderThresholds(
                values,
                lower,
                capped ? cap : upper,
                internalCount);

            var uppers = new List<double>(internals);
            if (capped)
            {
                uppers.Add(cap);
            }
            uppers.Add(upper);

            var unique = new HashSet<double>();
            foreach (double value in uppers)
            {
                if (lower < value && value <= upper)
                {
                    unique.Add(Clean(value));
                }
            }
            var sorted = unique.ToList();
            sorted.Sort();

            string method = capped ? "log_ladder_capped" : "log_ladder";
            var breaks = new List<double>(sorted.Count + 1) { lower };
            breaks.AddRange(sorted);
            return BuildResult(breaks, method, skewness, capped, openLow: true);
        }

        // ---------------------------------------------------------------------
        // signed data: force zero as a boundary
        // ---------------------------------------------------------------------

        private static bool CrossesZero(double lower, double upper)
        {
            return lower < 0.0 && 0.0 < upper;
        }

        private static JsonObject ZeroCenteredResult(
            List<double> values,
            double lower,
            double upper,
            int classes,
            double skewness)
        {
            if (classes <= 1)
            {
                return SingleResult(lower, upper, "zero_centered", skewness);
            }
            double amplitude = Math.Max(Math.Abs(lower), Math.Abs(upper));
            double raw = 2.0 * amplitude / classes;
            double step = NiceStep(raw);
            if (step <= 0.0)
            {
                step = raw > 0.0 ? raw : Math.Max(amplitude, 1.0);
            }
            int negativeIndex = (int)Math.Floor(lower / step);
            int positiveIndex = (int)Math.Ceiling(upper / step);
            while ((long)positiveIndex - negativeIndex > (long)classes * 2)
            {
                double bigger = NiceStep(step * 1.01);
                if (bigger <= step)
                {
                    step *= 2.0;
                }
                else
                {
                    step = bigger;
                }
                negativeIndex = (int)Math.Floor(lower / step);
                positiveIndex = (int)Math.Ceiling(upper / step);
            }

            var breaks = new List<double>();
            for (int index = negativeIndex; index <= positiveIndex; index++)
            {
                breaks.Add(Clean(index * step));
            }
            var deduped = new List<double>(breaks.Count);
            for (int index = 0; index < breaks.Count; index++)
            {
                if (index == 0 || breaks[index] > breaks[index - 1])
                {
                    deduped.Add(breaks[index]);
                }
            }
            breaks = deduped;

            if (breaks[0] > lower)
            {
                breaks.Insert(0, Clean(breaks[0] - step));
            }
            if (breaks[breaks.Count - 1] < upper)
            {
                breaks.Add(Clean(breaks[breaks.Count - 1] + step));
            }
            if (!breaks.Contains(0.0))
            {
                breaks.Add(0.0);
                breaks = breaks.Distinct().OrderBy(v => v).ToList();
            }
            return BuildResult(breaks, "zero_centered", skewness, false);
        }

        // ---------------------------------------------------------------------
        // automatic method choice
        // ---------------------------------------------------------------------

        private static bool IsExtremeRight(
            List<double> values,
            double lower,
            double upper,
            double skewness)
        {
            if (lower < 0.0 || upper <= 0.0)
            {
                return false;
            }
            double p99 = Quantile(values, 0.99);
            double ratio = upper != 0.0 ? p99 / upper : 1.0;
            double mean = PythonSum(values) / values.Count;
            double median = Quantile(values, 0.5);
            double medianRatio = mean > 0.0 ? median / mean : 1.0;
            return (ratio <= 0.35 && (skewness >= 2.5 || medianRatio <= 0.5))
                || ratio <= 0.05
                || (medianRatio <= 0.1 && skewness >= 1.0);
        }
    }
}

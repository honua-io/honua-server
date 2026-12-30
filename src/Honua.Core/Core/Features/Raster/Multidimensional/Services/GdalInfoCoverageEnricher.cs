// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Multidimensional.Domain;

namespace Honua.Core.Features.Raster.Multidimensional.Services;

// This structure pass leaves extent and resolution unset, so those values are filled from a gdalinfo -json pass over the same source.
public static partial class GdalInfoCoverageEnricher
{
    public static MultidimensionalCoverageMetadata Enrich(
        MultidimensionalCoverageMetadata baseMetadata,
        string gdalInfoJson)
    {
        ArgumentNullException.ThrowIfNull(baseMetadata);
        if (string.IsNullOrWhiteSpace(gdalInfoJson))
        {
            return baseMetadata;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(gdalInfoJson);
        }
        catch (JsonException)
        {
            return baseMetadata;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return baseMetadata;
            }

            var resolution = ReadResolution(root) ?? baseMetadata.Resolution;
            var extent = ReadExtent(root, baseMetadata.Srid) ?? baseMetadata.Extent;
            var verticalMatcher = VerticalAxisMatcher.FromMetadata(baseMetadata);
            var (temporal, vertical) = ReadAxes(root, verticalMatcher);
            var fromBands = ReadBandAxes(root, verticalMatcher);
            var yAxisAscending = ReadYAxisAscending(root);
            var conventions = EnrichConventions(baseMetadata.Conventions, root);

            return baseMetadata with
            {
                Extent = extent,
                Resolution = resolution,
                Temporal = temporal ?? fromBands.Temporal ?? baseMetadata.Temporal,
                Vertical = vertical ?? fromBands.Vertical ?? baseMetadata.Vertical,
                YAxisAscending = yAxisAscending ?? baseMetadata.YAxisAscending,
                HasYAxisOrientation = yAxisAscending.HasValue || baseMetadata.HasYAxisOrientation,
                Statistics = ReadStatistics(root) ?? baseMetadata.Statistics,
                Conventions = conventions,
            };
        }
    }

    private static MultidimensionalCoverageConventions? EnrichConventions(
        MultidimensionalCoverageConventions? existing,
        JsonElement root)
    {
        if (!root.TryGetProperty("metadata", out var metadata) || metadata.ValueKind != JsonValueKind.Object ||
            !metadata.TryGetProperty("", out var domain) || domain.ValueKind != JsonValueKind.Object)
        {
            return existing;
        }

        var rawConventions = existing?.RawConventions ?? GetString(domain, "NC_GLOBAL#Conventions") ?? GetString(domain, "Conventions");
        var temporal = MergeTemporalConvention(existing?.Temporal, domain);
        var vertical = MergeVerticalConvention(existing?.Vertical, domain);
        if (existing is null && rawConventions is null && temporal is null && vertical is null)
        {
            return null;
        }

        return (existing ?? new MultidimensionalCoverageConventions()) with
        {
            RawConventions = rawConventions,
            Temporal = temporal,
            Vertical = vertical,
        };
    }

    private static MultidimensionalTemporalConvention? MergeTemporalConvention(
        MultidimensionalTemporalConvention? existing,
        JsonElement domain)
    {
        var name = existing?.CoordinateName ?? "time";
        var units = existing?.Units ?? GetString(domain, $"{name}#units") ?? GetString(domain, $"DIM_{name}_UNIT");
        var calendar = existing?.Calendar ?? GetString(domain, $"{name}#calendar");
        if (existing is null && units is null && calendar is null)
        {
            return null;
        }

        return (existing ?? new MultidimensionalTemporalConvention { CoordinateName = name }) with
        {
            Units = units,
            Calendar = calendar,
        };
    }

    private static MultidimensionalVerticalConvention? MergeVerticalConvention(
        MultidimensionalVerticalConvention? existing,
        JsonElement domain)
    {
        var name = existing?.CoordinateName;
        if (string.IsNullOrWhiteSpace(name))
        {
            return existing;
        }

        var units = existing?.Units ?? GetString(domain, $"{name}#units") ?? GetString(domain, $"DIM_{name}_UNIT");
        var positive = existing?.Positive ?? GdalMultidimensionalConventionExtractor.NormalizePositive(
            GetString(domain, $"{name}#positive"), null);

        return existing! with
        {
            Units = units,
            Positive = positive,
        };
    }

    private static (double X, double Y)? ReadResolution(JsonElement root)
    {
        if (!root.TryGetProperty("geoTransform", out var gt) || gt.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var values = new List<double>();
        values.AddRange(gt.EnumerateArray()
            .Select(entry => entry.TryGetDouble(out var value) ? (double?)value : null)
            .Where(value => value.HasValue)
            .Select(value => value.GetValueOrDefault()));

        // geoTransform = [originX, pixelWidth, rowRotation, originY, colRotation, pixelHeight]
        return values.Count == 6 ? (Math.Abs(values[1]), Math.Abs(values[5])) : null;
    }

    private static bool? ReadYAxisAscending(JsonElement root)
    {
        if (!root.TryGetProperty("geoTransform", out var gt) || gt.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var values = gt.EnumerateArray().ToArray();
        if (values.Length != 6 || !values[5].TryGetDouble(out var pixelHeight) || Math.Abs(pixelHeight) < double.Epsilon)
        {
            return null;
        }

        // GDAL uses a positive row height for a south-up (ascending-Y) array.
        return pixelHeight > 0;
    }

    private static RasterExtent? ReadExtent(JsonElement root, int srid)
    {
        if (!root.TryGetProperty("cornerCoordinates", out var corners) || corners.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!TryReadPoint(corners, "upperLeft", out var ulx, out var uly) ||
            !TryReadPoint(corners, "lowerRight", out var lrx, out var lry))
        {
            return null;
        }

        return new RasterExtent
        {
            XMin = Math.Min(ulx, lrx),
            YMin = Math.Min(uly, lry),
            XMax = Math.Max(ulx, lrx),
            YMax = Math.Max(uly, lry),
            Srid = srid == 0 ? null : srid,
        };
    }

    private static (TemporalExtent? Temporal, VerticalExtent? Vertical) ReadAxes(
        JsonElement root,
        VerticalAxisMatcher verticalMatcher)
    {
        if (!root.TryGetProperty("metadata", out var metadata) || metadata.ValueKind != JsonValueKind.Object ||
            !metadata.TryGetProperty("", out var defaultDomain) || defaultDomain.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }

        var extraDims = ParseBraceList(GetString(defaultDomain, "NETCDF_DIM_EXTRA"));
        if (extraDims.Count == 0)
        {
            return (null, null);
        }

        TemporalExtent? temporal = null;
        VerticalCandidate? bestVertical = null;

        foreach (var dim in extraDims)
        {
            var units = GetString(defaultDomain, $"{dim}#units");
            var values = ParseBraceValues(GetString(defaultDomain, $"NETCDF_DIM_{dim}_VALUES"));
            if (values.Count == 0)
            {
                continue;
            }

            if (units is not null && units.Contains(" since ", StringComparison.OrdinalIgnoreCase))
            {
                temporal ??= TryDecodeCfTemporal(units, values);
                continue;
            }

            var priority = verticalMatcher.MatchPriority(dim, units, defaultDomain);
            if (priority > (bestVertical?.Priority ?? 0))
            {
                bestVertical = new VerticalCandidate(priority, dim, values, units);
            }
        }

        return (temporal, bestVertical?.ToExtent());
    }

    private static (TemporalExtent? Temporal, VerticalExtent? Vertical) ReadBandAxes(
        JsonElement root,
        VerticalAxisMatcher verticalMatcher)
    {
        var defaultDomain = TryGetDefaultMetadataDomain(root);
        var axes = new Dictionary<string, AxisSamples>(StringComparer.Ordinal);
        CollectDimensionMetadata(root, axes);
        if (root.TryGetProperty("bands", out var bands) && bands.ValueKind == JsonValueKind.Array)
        {
            foreach (var band in bands.EnumerateArray())
            {
                CollectDimensionMetadata(band, axes);
            }
        }

        TemporalExtent? temporal = null;
        VerticalCandidate? bestVertical = null;
        foreach (var (axisName, samples) in axes)
        {
            if (samples.Unit is not null && samples.Unit.Contains(" since ", StringComparison.OrdinalIgnoreCase))
            {
                temporal ??= TryDecodeCfTemporal(samples.Unit, samples.Numeric);
                continue;
            }

            if (samples.Dates.Count > 0 && temporal is null)
            {
                var ordered = samples.Dates.Order().ToArray();
                temporal = new TemporalExtent(ordered[0], ordered[^1], ordered.Length);
                continue;
            }

            if (samples.Numeric.Count == 0)
            {
                continue;
            }

            var priority = verticalMatcher.MatchPriority(axisName, samples.Unit, defaultDomain);
            if (priority > (bestVertical?.Priority ?? 0))
            {
                bestVertical = new VerticalCandidate(priority, axisName, samples.Numeric, samples.Unit);
            }
        }

        return (temporal, bestVertical?.ToExtent());
    }

    private static JsonElement? TryGetDefaultMetadataDomain(JsonElement root)
        => root.TryGetProperty("metadata", out var metadata)
            && metadata.ValueKind == JsonValueKind.Object
            && metadata.TryGetProperty("", out var domain)
            && domain.ValueKind == JsonValueKind.Object
            ? domain
            : null;

    private static TemporalExtent? TryDecodeCfTemporal(string units, List<double> values)
        => values.Count > 0 && TryDecodeCfTime(units, values.Min(), values.Max(), out var start, out var end)
            ? new TemporalExtent(start, end, values.Count)
            : null;

    private static void CollectDimensionMetadata(JsonElement owner, Dictionary<string, AxisSamples> axes)
    {
        if (owner.ValueKind != JsonValueKind.Object ||
            !owner.TryGetProperty("metadata", out var metadata) ||
            metadata.ValueKind != JsonValueKind.Object ||
            !metadata.TryGetProperty("", out var domain) ||
            domain.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var property in domain.EnumerateObject())
        {
            if (!property.Name.StartsWith("DIM_", StringComparison.Ordinal))
            {
                continue;
            }

            var isValue = property.Name.EndsWith("_VALUE", StringComparison.Ordinal);
            var isUnit = property.Name.EndsWith("_UNIT", StringComparison.Ordinal);
            if (!isValue && !isUnit)
            {
                continue;
            }

            var suffixLength = isValue ? "_VALUE".Length : "_UNIT".Length;
            var axisName = property.Name["DIM_".Length..^suffixLength];
            if (axisName.Length == 0)
            {
                continue;
            }

            if (!axes.TryGetValue(axisName, out var samples))
            {
                samples = new AxisSamples();
                axes[axisName] = samples;
            }

            if (isUnit)
            {
                samples.Unit ??= property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
                continue;
            }

            if (TryReadDouble(property.Value, out var number))
            {
                samples.AddNumeric(number);
            }
            else if (property.Value.ValueKind == JsonValueKind.String &&
                     DateTimeOffset.TryParse(
                         property.Value.GetString(),
                         CultureInfo.InvariantCulture,
                         DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                         out var instant))
            {
                samples.Dates.Add(instant);
            }
        }
    }

    private static CoverageSampleStatistics? ReadStatistics(JsonElement root)
    {
        if (!root.TryGetProperty("bands", out var bands) || bands.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        double? minimum = null;
        double? maximum = null;
        double meanSum = 0;
        var meanCount = 0;
        double? onlyStandardDeviation = null;
        var standardDeviationCount = 0;
        foreach (var band in bands.EnumerateArray())
        {
            if (band.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            // gdalinfo computes statistics over stored values and reports the band's packing beside them.
            var scale = ReadBandNumber(band, "scale") ?? 1;
            var offset = ReadBandNumber(band, "offset") ?? 0;
            if (ReadBandStat(band, "minimum", "STATISTICS_MINIMUM") is double storedMin &&
                ReadBandStat(band, "maximum", "STATISTICS_MAXIMUM") is double storedMax)
            {
                var bandMin = Math.Min(storedMin * scale, storedMax * scale) + offset;
                var bandMax = Math.Max(storedMin * scale, storedMax * scale) + offset;
                minimum = minimum is null ? bandMin : Math.Min(minimum.Value, bandMin);
                maximum = maximum is null ? bandMax : Math.Max(maximum.Value, bandMax);
            }

            if (ReadBandStat(band, "mean", "STATISTICS_MEAN") is double storedMean)
            {
                meanSum += (storedMean * scale) + offset;
                meanCount++;
            }

            if (ReadBandStat(band, "stdDev", "STATISTICS_STDDEV") is double storedStandardDeviation)
            {
                onlyStandardDeviation = storedStandardDeviation * Math.Abs(scale);
                standardDeviationCount++;
            }
        }

        if (minimum is null || maximum is null)
        {
            return null;
        }

        return new CoverageSampleStatistics(
            minimum.Value,
            maximum.Value,
            meanCount > 0 ? meanSum / meanCount : null,
            standardDeviationCount == 1 ? onlyStandardDeviation : null);
    }

    private static double? ReadBandNumber(JsonElement band, string property)
        => band.TryGetProperty(property, out var value) && TryReadDouble(value, out var number) ? number : null;

    private static double? ReadBandStat(JsonElement band, string property, string metadataKey)
    {
        if (band.TryGetProperty(property, out var direct) && TryReadDouble(direct, out var directValue))
        {
            return directValue;
        }

        if (band.TryGetProperty("metadata", out var metadata) &&
            metadata.ValueKind == JsonValueKind.Object &&
            metadata.TryGetProperty("", out var domain) &&
            domain.ValueKind == JsonValueKind.Object &&
            domain.TryGetProperty(metadataKey, out var stored) &&
            TryReadDouble(stored, out var storedValue))
        {
            return storedValue;
        }

        return null;
    }

    private static bool TryReadDouble(JsonElement element, out double value)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out value))
        {
            return double.IsFinite(value);
        }

        if (element.ValueKind == JsonValueKind.String &&
            double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return double.IsFinite(value);
        }

        value = 0;
        return false;
    }

    private static readonly HashSet<string> VerticalUnits = new(StringComparer.OrdinalIgnoreCase)
    {
        "pa", "hpa", "kpa", "mb", "mbar", "bar", "millibar", "millibars",
        "pascal", "pascals", "hectopascal", "hectopascals", "dbar", "decibar", "decibars",
        "m", "meter", "meters", "metre", "metres", "km", "kilometer", "kilometers",
        "kilometre", "kilometres", "cm", "mm", "ft", "foot", "feet", "sigma_level",
    };

    private static bool IsGeographicUnit(string? unit)
        => unit is not null && unit.Trim().ToLowerInvariant() is "degrees_east" or "degrees_north" or "degree" or "degrees";

    private static bool IsVerticalUnit(string? unit)
        => !string.IsNullOrWhiteSpace(unit) && VerticalUnits.Contains(unit.Trim());

    private static bool HasCfVerticalAttributes(JsonElement domain, string dimensionName)
    {
        var axis = GetString(domain, $"{dimensionName}#axis");
        if (string.Equals(axis, "Z", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var positive = GetString(domain, $"{dimensionName}#positive");
        return string.Equals(positive, "up", StringComparison.OrdinalIgnoreCase)
            || string.Equals(positive, "down", StringComparison.OrdinalIgnoreCase);
    }

    private readonly record struct VerticalCandidate(int Priority, string Name, List<double> Values, string? Units)
    {
        public VerticalExtent ToExtent()
            => VerticalExtent.FromStoredLevels([.. Values], Units ?? string.Empty, Name);
    }

    private sealed class VerticalAxisMatcher(
        HashSet<string> classifiedVertical,
        HashSet<string> classifiedNonVertical)
    {
        public static VerticalAxisMatcher FromMetadata(MultidimensionalCoverageMetadata metadata)
        {
            var vertical = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var nonVertical = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dimension in metadata.Variables.SelectMany(static variable => variable.Dimensions))
            {
                if (string.IsNullOrWhiteSpace(dimension.Name))
                {
                    continue;
                }

                if (dimension.Axis == MultidimensionalAxisKind.Vertical)
                {
                    vertical.Add(dimension.Name);
                }
                else if (dimension.Axis != MultidimensionalAxisKind.Unknown)
                {
                    nonVertical.Add(dimension.Name);
                }
            }

            return new VerticalAxisMatcher(vertical, nonVertical);
        }

        public int MatchPriority(string dimensionName, string? units, JsonElement? netCdfDomain = null)
        {
            if (classifiedVertical.Count > 0)
            {
                return classifiedVertical.Contains(dimensionName) ? 4 : 0;
            }

            if (classifiedNonVertical.Contains(dimensionName) || IsGeographicUnit(units))
            {
                return 0;
            }

            if (netCdfDomain is { } domain && HasCfVerticalAttributes(domain, dimensionName))
            {
                return 3;
            }

            if (VerticalExtent.IsRecognizedDimensionName(dimensionName))
            {
                return 2;
            }

            return IsVerticalUnit(units) ? 1 : 0;
        }
    }

    private sealed class AxisSamples
    {
        private readonly HashSet<double> _seenNumeric = [];

        // Bands follow storage order, so first occurrences keep the axis order.
        public List<double> Numeric { get; } = [];

        public HashSet<DateTimeOffset> Dates { get; } = [];

        public string? Unit { get; set; }

        public void AddNumeric(double value)
        {
            if (_seenNumeric.Add(value))
            {
                Numeric.Add(value);
            }
        }
    }

    internal static bool TryDecodeCfTime(string units, double min, double max, out DateTimeOffset start, out DateTimeOffset end)
    {
        start = default;
        end = default;

        var sinceIndex = units.IndexOf(" since ", StringComparison.OrdinalIgnoreCase);
        if (sinceIndex < 0)
        {
            return false;
        }

        var unit = units[..sinceIndex].Trim();
        var epochText = units[(sinceIndex + " since ".Length)..].Trim();

        if (!TryParseEpoch(epochText, out var epoch) || !TryUnitToSeconds(unit, out var secondsPerUnit))
        {
            return false;
        }

        if (TryAddCfSeconds(epoch, min * secondsPerUnit) is not { } decodedStart
            || TryAddCfSeconds(epoch, max * secondsPerUnit) is not { } decodedEnd)
        {
            return false;
        }

        start = decodedStart;
        end = decodedEnd;
        return true;
    }

    private static DateTimeOffset? TryAddCfSeconds(DateTimeOffset epoch, double offsetSeconds)
    {
        if (!double.IsFinite(offsetSeconds))
        {
            return null;
        }

        try
        {
            return epoch.AddSeconds(offsetSeconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static bool TryParseEpoch(string text, out DateTimeOffset epoch)
    {
        // Zero-pad 1..3-digit years so CF epochs like "1-1-1" parse as year 0001 instead of .NET's TwoDigitYearMax (2001).
        var normalized = ShortYearCfEpoch().Replace(text, static match =>
            string.Create(
                CultureInfo.InvariantCulture,
                $"{int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture):D4}-{int.Parse(match.Groups[2].ValueSpan, CultureInfo.InvariantCulture):D2}-{int.Parse(match.Groups[3].ValueSpan, CultureInfo.InvariantCulture):D2}{match.Groups[4].Value}"));
        return DateTimeOffset.TryParse(
            normalized,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out epoch);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^(\d{1,3})-(\d{1,2})-(\d{1,2})(.*)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex ShortYearCfEpoch();

    private static bool TryUnitToSeconds(string unit, out double secondsPerUnit)
    {
        secondsPerUnit = unit.ToLowerInvariant() switch
        {
            "second" or "seconds" or "sec" or "secs" or "s" => 1d,
            "minute" or "minutes" or "min" or "mins" => 60d,
            "hour" or "hours" or "hr" or "hrs" or "h" => 3600d,
            "day" or "days" or "d" => 86400d,
            _ => 0d,
        };
        return secondsPerUnit > 0d;
    }

    private static bool TryReadPoint(JsonElement corners, string name, out double x, out double y)
    {
        x = 0;
        y = 0;
        if (!corners.TryGetProperty(name, out var point) || point.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var coords = new List<double>();
        coords.AddRange(point.EnumerateArray()
            .Select(entry => entry.TryGetDouble(out var value) ? (double?)value : null)
            .Where(value => value.HasValue)
            .Select(value => value.GetValueOrDefault()));

        if (coords.Count < 2)
        {
            return false;
        }

        x = coords[0];
        y = coords[1];
        return true;
    }

    private static List<string> ParseBraceList(string? value)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(value))
        {
            return result;
        }

        foreach (var part in value.Trim('{', '}').Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            result.Add(part);
        }

        return result;
    }

    private static List<double> ParseBraceValues(string? value)
    {
        var result = new List<double>();
        result.AddRange(ParseBraceList(value)
            .Select(part => double.TryParse(
                part,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var parsed)
                    ? (double?)parsed
                    : null)
            .Where(parsed => parsed.HasValue)
            .Select(parsed => parsed.GetValueOrDefault()));

        return result;
    }

    private static string? GetString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

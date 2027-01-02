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
            var conventions = EnrichConventions(baseMetadata.Conventions, root);
            var fallbackCalendar = conventions?.Temporal?.Calendar;
            var (temporal, vertical) = ReadAxes(root, verticalMatcher, fallbackCalendar);
            var fromBands = ReadBandAxes(root, verticalMatcher, fallbackCalendar);
            var yAxisAscending = ReadYAxisAscending(root);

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
        VerticalAxisMatcher verticalMatcher,
        string? fallbackCalendar)
    {
        if (ReadDefaultDomain(root) is not { } defaultDomain)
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

            if (IsCfTimeUnits(units))
            {
                var calendar = GetString(defaultDomain, $"{dim}#calendar") ?? fallbackCalendar;
                temporal ??= TryDecodeGregorianTemporal(units!, calendar, values);
                continue;
            }

            var priority = verticalMatcher.MatchPriority(dim, units, defaultDomain);
            if (priority > (bestVertical?.Priority ?? 0))
            {
                bestVertical = new VerticalCandidate(priority, VerticalExtent.FromStoredLevels([.. values], units ?? string.Empty, dim));
            }
        }

        return (temporal, bestVertical?.Extent);
    }

    private static (TemporalExtent? Temporal, VerticalExtent? Vertical) ReadBandAxes(
        JsonElement root,
        VerticalAxisMatcher verticalMatcher,
        string? fallbackCalendar)
    {
        var axes = CollectBandAxes(root);
        TemporalExtent? temporal = null;
        VerticalCandidate? bestVertical = null;
        var defaultDomain = ReadDefaultDomain(root);
        foreach (var (axisName, samples) in axes)
        {
            if (IsCfTimeUnits(samples.Unit))
            {
                var calendar = samples.Calendar
                    ?? (defaultDomain is { } domain ? GetString(domain, $"{axisName}#calendar") : null)
                    ?? fallbackCalendar;
                temporal ??= TryDecodeGregorianTemporal(samples.Unit!, calendar, samples.Numeric);
                continue;
            }

            if (samples.Dates.Count > 0)
            {
                temporal ??= TemporalExtent.FromStoredInstants([.. samples.Dates]);
                continue;
            }

            if (samples.Numeric.Count == 0)
            {
                continue;
            }

            var priority = verticalMatcher.MatchPriority(axisName, samples.Unit, defaultDomain);
            if (priority > (bestVertical?.Priority ?? 0))
            {
                bestVertical = new VerticalCandidate(priority, VerticalExtent.FromStoredLevels([.. samples.Numeric], samples.Unit ?? string.Empty, axisName));
            }
        }

        return (temporal, bestVertical?.Extent);
    }

    private static Dictionary<string, AxisSamples> CollectBandAxes(JsonElement root)
    {
        var axes = new Dictionary<string, AxisSamples>(StringComparer.Ordinal);
        CollectDimensionMetadata(root, axes);
        if (root.TryGetProperty("bands", out var bands) && bands.ValueKind == JsonValueKind.Array)
        {
            foreach (var band in bands.EnumerateArray())
            {
                CollectDimensionMetadata(band, axes);
            }
        }

        return axes;
    }

    private static JsonElement? ReadDefaultDomain(JsonElement owner)
        => owner.ValueKind == JsonValueKind.Object &&
            owner.TryGetProperty("metadata", out var metadata) &&
            metadata.ValueKind == JsonValueKind.Object &&
            metadata.TryGetProperty("", out var domain) &&
            domain.ValueKind == JsonValueKind.Object
            ? domain
            : null;

    private static bool IsCfTimeUnits(string? units)
        => units is not null && units.Contains(" since ", StringComparison.OrdinalIgnoreCase);

    private static bool IsGregorianCalendar(string? calendar)
        => string.IsNullOrWhiteSpace(calendar) ||
            calendar.Trim().ToLowerInvariant() is "standard" or "gregorian" or "proleptic_gregorian";

    private static TemporalExtent? TryDecodeGregorianTemporal(
        string units,
        string? calendar,
        List<double> values)
        => IsGregorianCalendar(calendar) && DecodeCfTimeValues(units, values) is { } instants
            ? TemporalExtent.FromStoredInstants(instants)
            : null;

    private static void CollectDimensionMetadata(JsonElement owner, Dictionary<string, AxisSamples> axes)
    {
        if (ReadDefaultDomain(owner) is not { } domain)
        {
            return;
        }

        foreach (var property in domain.EnumerateObject())
        {
            if (ParseDimensionProperty(property.Name) is not var (axisName, kind))
            {
                continue;
            }

            if (!axes.TryGetValue(axisName, out var samples))
            {
                samples = new AxisSamples();
                axes[axisName] = samples;
            }

            ApplyDimensionProperty(samples, kind, property.Value);
        }
    }

    private static (string AxisName, DimensionPropertyKind Kind)? ParseDimensionProperty(string name)
    {
        if (!name.StartsWith("DIM_", StringComparison.Ordinal))
        {
            return null;
        }

        (string Suffix, DimensionPropertyKind Kind)? matched =
            name.EndsWith("_VALUE", StringComparison.Ordinal) ? ("_VALUE", DimensionPropertyKind.Value)
            : name.EndsWith("_UNIT", StringComparison.Ordinal) ? ("_UNIT", DimensionPropertyKind.Unit)
            : name.EndsWith("_CALENDAR", StringComparison.Ordinal) ? ("_CALENDAR", DimensionPropertyKind.Calendar)
            : null;
        if (matched is not var (suffix, kind))
        {
            return null;
        }

        var axisName = name["DIM_".Length..^suffix.Length];
        return axisName.Length > 0 ? (axisName, kind) : null;
    }

    private static void ApplyDimensionProperty(AxisSamples samples, DimensionPropertyKind kind, JsonElement value)
    {
        if (kind == DimensionPropertyKind.Unit)
        {
            samples.Unit ??= value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            return;
        }

        if (kind == DimensionPropertyKind.Calendar)
        {
            samples.Calendar ??= value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            return;
        }

        if (TryReadDouble(value, out var number))
        {
            samples.AddNumeric(number);
        }
        else if (value.ValueKind == JsonValueKind.String &&
                 DateTimeOffset.TryParse(
                     value.GetString(),
                     CultureInfo.InvariantCulture,
                     DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                     out var instant))
        {
            samples.AddDate(instant);
        }
    }

    private enum DimensionPropertyKind
    {
        Value,
        Unit,
        Calendar,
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

    private readonly record struct VerticalCandidate(int Priority, VerticalExtent Extent);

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
        private readonly HashSet<DateTimeOffset> _seenDates = [];

        // Bands follow storage order, so first occurrences keep the axis order.
        public List<double> Numeric { get; } = [];

        public List<DateTimeOffset> Dates { get; } = [];

        public string? Unit { get; set; }

        public string? Calendar { get; set; }

        public void AddNumeric(double value)
        {
            if (_seenNumeric.Add(value))
            {
                Numeric.Add(value);
            }
        }

        public void AddDate(DateTimeOffset value)
        {
            if (_seenDates.Add(value))
            {
                Dates.Add(value);
            }
        }
    }

    internal static bool TryDecodeCfTime(string units, double min, double max, out DateTimeOffset start, out DateTimeOffset end)
    {
        start = default;
        end = default;

        if (ParseCfTimeScale(units) is not var (epoch, secondsPerUnit)
            || TryAddCfSeconds(epoch, min * secondsPerUnit) is not { } decodedStart
            || TryAddCfSeconds(epoch, max * secondsPerUnit) is not { } decodedEnd)
        {
            return false;
        }

        start = decodedStart;
        end = decodedEnd;
        return true;
    }

    private static DateTimeOffset[]? DecodeCfTimeValues(string units, List<double> values)
    {
        if (values.Count == 0 || ParseCfTimeScale(units) is not var (epoch, secondsPerUnit))
        {
            return null;
        }

        var decoded = new DateTimeOffset[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            if (TryAddCfSeconds(epoch, values[i] * secondsPerUnit) is not { } instant)
            {
                return null;
            }

            decoded[i] = instant;
        }

        return decoded;
    }

    private static (DateTimeOffset Epoch, double SecondsPerUnit)? ParseCfTimeScale(string units)
    {
        var sinceIndex = units.IndexOf(" since ", StringComparison.OrdinalIgnoreCase);
        if (sinceIndex < 0)
        {
            return null;
        }

        var unit = units[..sinceIndex].Trim();
        var epochText = units[(sinceIndex + " since ".Length)..].Trim();
        return TryParseEpoch(epochText, out var epoch) && TryUnitToSeconds(unit, out var secondsPerUnit)
            ? (epoch, secondsPerUnit)
            : null;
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

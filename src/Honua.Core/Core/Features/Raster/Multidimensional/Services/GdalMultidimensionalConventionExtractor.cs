// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Core.Features.Raster.Multidimensional.Abstractions;
using Honua.Core.Features.Raster.Multidimensional.Domain;

namespace Honua.Core.Features.Raster.Multidimensional.Services;

internal static partial class GdalMultidimensionalConventionExtractor
{
    private const string DegreesEast = "degrees_east";
    private const string DegreesNorth = "degrees_north";

    private static readonly string[] UnsupportedMeshConventions = ["UGRID", "SGRID", "MPAS", "FESOM"];

    private static readonly HashSet<string> SupportedDataTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Byte", "Int8", "UInt8", "Int16", "UInt16", "Int32", "UInt32",
        "Int64", "UInt64", "Float16", "Float32", "Float64", "Bool", "Boolean",
    };

    private static readonly HashSet<string> NonGregorianCalendars = new(StringComparer.OrdinalIgnoreCase)
    {
        "360_day", "365_day", "noleap", "366_day", "all_leap", "julian", "none",
    };

    internal sealed record DimensionMetadata
    {
        public required string Name { get; init; }
        public required string FullName { get; init; }
        public required long Size { get; init; }
        public required MultidimensionalAxisKind Axis { get; init; }
        public string? Unit { get; init; }
        public string? Calendar { get; init; }
        public string? Positive { get; init; }
        public string? StandardName { get; init; }
        public string? IndexingFullName { get; init; }
    }

    internal sealed record ConventionInputs
    {
        public required string? RawConventions { get; init; }
        public required string? CfVersion { get; init; }
        public required IReadOnlyList<JsonElement> SrsElements { get; init; }
        public required string? GridMappingName { get; init; }
        public required IReadOnlyCollection<DimensionMetadata> Dimensions { get; init; }
        public required List<MultidimensionalCoverageOmission> Omissions { get; init; }
    }

    internal static (string? RawConventions, string? CfVersion) ValidateAndParseConventions(JsonElement root)
    {
        var raw = ReadAttributeIgnoreCase(root, "Conventions");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (null, null);
        }

        foreach (var unsupported in UnsupportedMeshConventions)
        {
            if (ContainsConventionToken(raw, unsupported))
            {
                throw new MultidimensionalCoverageUnsupportedLayoutException(
                    MultidimensionalCoverageProblemCodes.UnsupportedConvention,
                    $"Multidimensional convention '{unsupported}' is not supported; only regular CF/COARDS gridded coverages are supported.");
            }
        }

        var match = CfVersionRegex().Match(raw);
        var cfVersion = match.Success ? match.Groups[1].Value : null;
        return (raw.Trim(), cfVersion);
    }

    internal static string? GetUnsupportedDataTypeName(JsonElement element)
    {
        if (!element.TryGetProperty("datatype", out var dt))
        {
            return null;
        }

        if (dt.ValueKind == JsonValueKind.Object)
        {
            return GetString(dt, "type") ?? GetString(dt, "name") ?? "Compound";
        }

        if (dt.ValueKind != JsonValueKind.String)
        {
            return "Unknown";
        }

        var name = dt.GetString() ?? "Unknown";
        return SupportedDataTypes.Contains(name) ? null : name;
    }

    internal static MultidimensionalCoverageConventions BuildConventions(ConventionInputs inputs)
    {
        var crs = ExtractCrsConvention(inputs.SrsElements, inputs.Dimensions, inputs.GridMappingName);
        var temporal = ExtractTemporalConvention(inputs.Dimensions, inputs.Omissions);
        var vertical = ExtractVerticalConvention(inputs.Dimensions);

        return new MultidimensionalCoverageConventions
        {
            RawConventions = inputs.RawConventions,
            CfVersion = inputs.CfVersion,
            Crs = crs,
            Temporal = temporal,
            Vertical = vertical,
        };
    }

    internal static string? ReadAttributeIgnoreCase(JsonElement container, string attributeName)
    {
        if (container.ValueKind != JsonValueKind.Object
            || !container.TryGetProperty("attributes", out var attrs)
            || attrs.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var prop in attrs.EnumerateObject())
        {
            if (string.Equals(prop.Name, attributeName, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.String)
            {
                return prop.Value.GetString();
            }
        }

        return null;
    }

    internal static string? ReadIndexingAttribute(JsonElement dimension, string attributeName)
        => FindFirstIndexingVariable(dimension) is { } variable
            ? ReadAttributeIgnoreCase(variable, attributeName)
            : null;

    internal static string? ReadIndexingFullName(JsonElement dimension)
    {
        if (!dimension.TryGetProperty("indexing_variable", out var indexing))
        {
            return null;
        }

        if (indexing.ValueKind == JsonValueKind.String)
        {
            return indexing.GetString();
        }

        return FindFirstIndexingVariable(dimension) is { } variable
            ? GetString(variable, "full_name")
            : null;
    }

    internal static string? NormalizePositive(string? positiveAttr, string? gdalDirection)
    {
        if (string.Equals(positiveAttr, "up", StringComparison.OrdinalIgnoreCase)
            || string.Equals(gdalDirection, "UP", StringComparison.OrdinalIgnoreCase))
        {
            return "up";
        }

        if (string.Equals(positiveAttr, "down", StringComparison.OrdinalIgnoreCase)
            || string.Equals(gdalDirection, "DOWN", StringComparison.OrdinalIgnoreCase))
        {
            return "down";
        }

        return null;
    }

    private static MultidimensionalCrsConvention? ExtractCrsConvention(
        IReadOnlyList<JsonElement> srsElements,
        IReadOnlyCollection<DimensionMetadata> dimensions,
        string? gridMappingName)
    {
        foreach (var srs in srsElements)
        {
            if (TryParseSrsElement(srs, gridMappingName) is { } parsed)
            {
                return parsed;
            }
        }

        var hasGeoX = dimensions.Any(static d => string.Equals(d.Unit, DegreesEast, StringComparison.OrdinalIgnoreCase));
        var hasGeoY = dimensions.Any(static d => string.Equals(d.Unit, DegreesNorth, StringComparison.OrdinalIgnoreCase));
        if (hasGeoX && hasGeoY)
        {
            return new MultidimensionalCrsConvention
            {
                Srid = 4326,
                Authority = "EPSG",
                Code = "4326",
                Name = "WGS 84",
                Source = "cf_geographic_units",
                GridMappingName = gridMappingName,
            };
        }

        return gridMappingName is null
            ? null
            : new MultidimensionalCrsConvention
            {
                Source = "cf_grid_mapping",
                GridMappingName = gridMappingName,
            };
    }

    private static MultidimensionalCrsConvention? TryParseSrsElement(JsonElement srs, string? gridMappingName)
    {
        if (srs.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var wkt = GetString(srs, "wkt");
        if (string.IsNullOrWhiteSpace(wkt))
        {
            return null;
        }

        var epsg = ExtractEpsgFromWkt(wkt);
        var crsHeader = ExtractWktHeader(wkt);
        if (epsg is null && crsHeader is null)
        {
            return null;
        }

        var summary = BuildWktSummary(crsHeader, epsg);
        return new MultidimensionalCrsConvention
        {
            Srid = epsg,
            Authority = epsg is not null ? "EPSG" : null,
            Code = epsg is not null ? epsg.Value.ToString(CultureInfo.InvariantCulture) : null,
            Name = crsHeader?.Name,
            Source = "srs_wkt",
            GridMappingName = gridMappingName,
            WktSummary = summary,
        };
    }

    internal static int? ExtractEpsgFromWkt(string wkt)
        => ExtractWkt1AuthorityEpsg(wkt) ?? ExtractWkt2TopLevelEpsg(wkt);

    private static int? ExtractWkt1AuthorityEpsg(string wkt)
    {
        const string marker = "AUTHORITY[\"EPSG\",\"";
        var last = wkt.LastIndexOf(marker, StringComparison.Ordinal);
        if (last < 0)
        {
            return null;
        }

        var start = last + marker.Length;
        var end = wkt.IndexOf('"', start);
        return end > start
            && int.TryParse(wkt.AsSpan(start, end - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out var epsg)
            && epsg > 0
            ? epsg
            : null;
    }

    private static int? ExtractWkt2TopLevelEpsg(string wkt)
    {
        var match = Wkt2TrailingEpsgRegex().Match(wkt);
        return match.Success
            && int.TryParse(match.Groups[1].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epsg)
            && epsg > 0
            ? epsg
            : null;
    }

    private static (string Kind, string Name)? ExtractWktHeader(string wkt)
    {
        var match = WktHeaderRegex().Match(wkt);
        return match.Success ? (match.Groups[1].Value, match.Groups[2].Value) : null;
    }

    private static string? BuildWktSummary((string Kind, string Name)? header, int? epsg)
    {
        if (header is null && epsg is null)
        {
            return null;
        }

        if (header is not null && epsg is not null)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{header.Value.Kind}[\"{header.Value.Name}\"] (EPSG:{epsg.Value})");
        }

        return header is not null
            ? $"{header.Value.Kind}[\"{header.Value.Name}\"]"
            : string.Create(CultureInfo.InvariantCulture, $"EPSG:{epsg!.Value}");
    }

    private static MultidimensionalTemporalConvention? ExtractTemporalConvention(
        IReadOnlyCollection<DimensionMetadata> dimensions,
        List<MultidimensionalCoverageOmission> omissions)
    {
        var temporal = dimensions.FirstOrDefault(static d => d.Axis == MultidimensionalAxisKind.Temporal);
        if (temporal is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(temporal.Calendar) && NonGregorianCalendars.Contains(temporal.Calendar))
        {
            omissions.Add(new MultidimensionalCoverageOmission
            {
                Code = "non_gregorian_calendar",
                Category = "conventions",
                Target = "conventions.temporal.calendar",
                Reason = $"Temporal axis '{temporal.Name}' declares non-Gregorian calendar '{temporal.Calendar}'; ISO-8601 conversions assume a Gregorian calendar.",
            });
        }

        return new MultidimensionalTemporalConvention
        {
            CoordinateName = temporal.Name,
            Units = temporal.Unit,
            Calendar = temporal.Calendar,
            StandardName = temporal.StandardName,
        };
    }

    private static MultidimensionalVerticalConvention? ExtractVerticalConvention(
        IReadOnlyCollection<DimensionMetadata> dimensions)
    {
        var vertical = dimensions.FirstOrDefault(static d => d.Axis == MultidimensionalAxisKind.Vertical);
        if (vertical is null)
        {
            return null;
        }

        return new MultidimensionalVerticalConvention
        {
            CoordinateName = vertical.Name,
            Units = vertical.Unit,
            Positive = vertical.Positive,
            StandardName = vertical.StandardName,
        };
    }

    private static JsonElement? FindFirstIndexingVariable(JsonElement dimension)
    {
        if (!dimension.TryGetProperty("indexing_variable", out var indexing)
            || indexing.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var entry in indexing.EnumerateObject())
        {
            if (entry.Value.ValueKind == JsonValueKind.Object)
            {
                return entry.Value;
            }
        }

        return null;
    }

    private static bool ContainsConventionToken(string raw, string token)
    {
        var parts = raw.Split([' ', ',', ';', '\t'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            if (string.Equals(part, token, StringComparison.OrdinalIgnoreCase)
                || part.StartsWith(token + "-", StringComparison.OrdinalIgnoreCase)
                || part.StartsWith(token + "_", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? GetString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    [GeneratedRegex(@"\bCF-(\d+(?:\.\d+)*)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CfVersionRegex();

    [GeneratedRegex(@"ID\[""EPSG""\s*,\s*""?(\d+)""?\s*\]\s*\]\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex Wkt2TrailingEpsgRegex();

    [GeneratedRegex(@"^\s*(GEOGCRS|PROJCRS|GEODCRS|COMPOUNDCRS|GEOGCS|PROJCS)\[\s*""([^""]{1,120})""", RegexOptions.CultureInvariant)]
    private static partial Regex WktHeaderRegex();
}

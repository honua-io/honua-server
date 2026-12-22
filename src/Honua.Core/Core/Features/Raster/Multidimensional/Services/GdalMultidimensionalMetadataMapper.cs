// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Multidimensional.Abstractions;
using Honua.Core.Features.Raster.Multidimensional.Domain;

namespace Honua.Core.Features.Raster.Multidimensional.Services;

// The gdalmdiminfo pass used here reports structure and leaves extent, resolution, and axis bounds unset.
public static class GdalMultidimensionalMetadataMapper
{
    private const string DegreesEast = "degrees_east";
    private const string DegreesNorth = "degrees_north";

    public static MultidimensionalCoverageMetadata Map(
        string gdalMdimInfoJson,
        MultidimensionalCoverageFormat format,
        IReadOnlyList<string> selectedVariables)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gdalMdimInfoJson);
        ArgumentNullException.ThrowIfNull(selectedVariables);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(gdalMdimInfoJson);
        }
        catch (JsonException ex)
        {
            throw new MultidimensionalCoverageUnsupportedLayoutException(
                "gdalmdiminfo output is not valid JSON.", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new MultidimensionalCoverageUnsupportedLayoutException(
                    "gdalmdiminfo output is not a JSON object.");
            }

            var dimensions = ReadDimensions(root);
            var (variables, srid) = ReadVariables(root, dimensions, selectedVariables);

            if (variables.Count == 0)
            {
                throw new MultidimensionalCoverageUnsupportedLayoutException(
                    selectedVariables.Count > 0
                        ? "None of the declared variables match a data variable in the source."
                        : "The source exposes no multidimensional data variables.");
            }

            return new MultidimensionalCoverageMetadata
            {
                Format = format,
                Srid = srid,
                Extent = null,
                Resolution = (0d, 0d),
                Temporal = null,
                Vertical = null,
                Variables = variables,
            };
        }
    }

    private static Dictionary<string, DimensionInfo> ReadDimensions(JsonElement root)
    {
        var byFullName = new Dictionary<string, DimensionInfo>(StringComparer.Ordinal);
        if (!root.TryGetProperty("dimensions", out var dims) || dims.ValueKind != JsonValueKind.Array)
        {
            return byFullName;
        }

        foreach (var dim in dims.EnumerateArray())
        {
            if (dim.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = GetString(dim, "name") ?? string.Empty;
            var fullName = GetString(dim, "full_name") ?? name;
            var size = dim.TryGetProperty("size", out var sizeEl) && sizeEl.TryGetInt64(out var s) ? s : 0L;
            var axis = ClassifyAxis(dim);
            var unit = ReadIndexingVariableUnit(dim);

            byFullName[fullName] = new DimensionInfo(name, fullName, size, axis, unit);
        }

        return byFullName;
    }

    private static (IReadOnlyList<MultidimensionalCoverageVariable> Variables, int Srid) ReadVariables(
        JsonElement root,
        Dictionary<string, DimensionInfo> dimensions,
        IReadOnlyList<string> selectedVariables)
    {
        var variables = new List<MultidimensionalCoverageVariable>();
        if (!root.TryGetProperty("arrays", out var arrays) || arrays.ValueKind != JsonValueKind.Object)
        {
            return (variables, 0);
        }

        // The indexing (coordinate) variables share their name with a dimension;
        // they describe axes, not data, so they are not exposed as coverage fields.
        var coordinateFullNames = new HashSet<string>(dimensions.Keys, StringComparer.Ordinal);

        var selected = selectedVariables.Count > 0
            ? new HashSet<string>(selectedVariables, StringComparer.Ordinal)
            : null;

        foreach (var array in arrays.EnumerateObject())
        {
            var element = array.Value;
            if (element.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = array.Name;
            var fullName = GetString(element, "full_name") ?? name;

            if (selected is null)
            {
                // Auto-discovery: skip coordinate variables.
                if (coordinateFullNames.Contains(fullName))
                {
                    continue;
                }
            }
            else if (!selected.Contains(name))
            {
                continue;
            }

            variables.Add(ReadVariable(name, element, dimensions));
        }

        var srid = InferSrid(root, dimensions);
        return (variables, srid);
    }

    private static MultidimensionalCoverageVariable ReadVariable(
        string name,
        JsonElement element,
        Dictionary<string, DimensionInfo> dimensions)
    {
        var dataType = GetString(element, "datatype") ?? "Unknown";

        var variableDimensions = new List<MultidimensionalCoverageDimension>();
        if (element.TryGetProperty("dimensions", out var dimRefs) && dimRefs.ValueKind == JsonValueKind.Array)
        {
            var sizes = ReadInt64Array(element, "dimension_size");
            var index = 0;
            foreach (var dimRef in dimRefs.EnumerateArray())
            {
                var fullName = dimRef.ValueKind == JsonValueKind.String ? dimRef.GetString() ?? string.Empty : string.Empty;
                long size = index < sizes.Count ? sizes[index] : 0L;
                var found = dimensions.TryGetValue(fullName, out var info);
                var dimName = found ? info.Name : ShortName(fullName);
                if (size == 0 && found)
                {
                    size = info.Size;
                }

                variableDimensions.Add(new MultidimensionalCoverageDimension(dimName, size)
                {
                    Axis = found ? info.Axis : MultidimensionalAxisKind.Unknown,
                });
                index++;
            }
        }

        var chunkLayout = ReadChunkLayout(element);
        var units = GetString(element, "unit");
        string? longName = null;
        string? standardName = null;
        if (element.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object)
        {
            longName = GetString(attrs, "long_name");
            standardName = GetString(attrs, "standard_name");
        }

        var isPacked = IsPacked(element);
        double? noData = !isPacked && element.TryGetProperty("nodata_value", out var noDataEl) && noDataEl.ValueKind == JsonValueKind.Number
            ? noDataEl.GetDouble()
            : null;

        return new MultidimensionalCoverageVariable(
            name,
            isPacked ? "Float64" : dataType,
            variableDimensions,
            chunkLayout,
            units,
            longName,
            standardName,
            noData);
    }

    // Packed variables are served as unpacked floating point, where the stored nodata sentinel has no meaning.
    // Drivers that do not interpret CF packing leave it in the attributes.
    private static bool IsPacked(JsonElement element)
        => HasFiniteNumber(element, "scale") || HasFiniteNumber(element, "offset") ||
           (element.TryGetProperty("attributes", out var attributes) && attributes.ValueKind == JsonValueKind.Object &&
            (HasFiniteNumber(attributes, "scale_factor") || HasFiniteNumber(attributes, "add_offset")));

    private static bool HasFiniteNumber(JsonElement container, string propertyName)
        => container.TryGetProperty(propertyName, out var value)
           && value.ValueKind == JsonValueKind.Number
           && value.TryGetDouble(out var number)
           && double.IsFinite(number);

    private static MultidimensionalChunkLayout? ReadChunkLayout(JsonElement element)
    {
        if (!element.TryGetProperty("block_size", out var blockEl) || blockEl.ValueKind != JsonValueKind.Array)
        {
            // No block_size => contiguous storage. Range-efficient reads rely on
            // chunking; the convert step re-chunks, so this is not rejected here.
            return null;
        }

        var chunkShape = new List<long>();
        chunkShape.AddRange(blockEl.EnumerateArray()
            .Select(entry => entry.TryGetInt64(out var value) ? (long?)value : null)
            .Where(value => value.HasValue)
            .Select(value => value.GetValueOrDefault()));

        if (chunkShape.Count == 0)
        {
            return null;
        }

        var compression = "none";
        if (element.TryGetProperty("structural_info", out var structural) &&
            structural.ValueKind == JsonValueKind.Object)
        {
            var compress = GetString(structural, "COMPRESS");
            if (!string.IsNullOrWhiteSpace(compress))
            {
                compression = compress.ToLowerInvariant();
            }
        }

        // gdalmdiminfo does not surface the byte-shuffle filter flag in
        // structural_info; the convert-time pass records it on the Zarr output.
        return new MultidimensionalChunkLayout(chunkShape, compression, ShuffleFilter: false);
    }

    private static int InferSrid(JsonElement root, Dictionary<string, DimensionInfo> dimensions)
    {
        // Prefer an explicit GDAL spatial reference when present.
        if (root.TryGetProperty("arrays", out var arrays) && arrays.ValueKind == JsonValueKind.Object)
        {
            var resolvedEpsg = arrays.EnumerateObject()
                .Select(array =>
                    array.Value.ValueKind == JsonValueKind.Object &&
                    array.Value.TryGetProperty("srs", out var srs) &&
                    TryReadEpsgFromSrs(srs, out var epsg)
                        ? (int?)epsg
                        : null)
                .FirstOrDefault(epsg => epsg.HasValue);
            if (resolvedEpsg.HasValue)
            {
                return resolvedEpsg.Value;
            }
        }

        // CF/COARDS geographic inference: degrees_east X paired with degrees_north Y.
        var hasGeographicX = false;
        var hasGeographicY = false;
        foreach (var dim in dimensions.Values)
        {
            if (string.Equals(dim.Unit, DegreesEast, StringComparison.OrdinalIgnoreCase))
            {
                hasGeographicX = true;
            }
            else if (string.Equals(dim.Unit, DegreesNorth, StringComparison.OrdinalIgnoreCase))
            {
                hasGeographicY = true;
            }
        }

        return hasGeographicX && hasGeographicY ? 4326 : 0;
    }

    private static bool TryReadEpsgFromSrs(JsonElement srs, out int epsg)
    {
        epsg = 0;
        if (srs.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        // GDAL emits the SRS as WKT; pull the trailing AUTHORITY EPSG code.
        var wkt = GetString(srs, "wkt");
        if (string.IsNullOrEmpty(wkt))
        {
            return false;
        }

        const string marker = "AUTHORITY[\"EPSG\",\"";
        var last = wkt.LastIndexOf(marker, StringComparison.Ordinal);
        if (last < 0)
        {
            return false;
        }

        var start = last + marker.Length;
        var end = wkt.IndexOf('"', start);
        if (end < 0)
        {
            return false;
        }

        return int.TryParse(wkt.AsSpan(start, end - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out epsg) && epsg > 0;
    }

    private static MultidimensionalAxisKind ClassifyAxis(JsonElement dimension)
    {
        var fromType = GetString(dimension, "type") switch
        {
            "HORIZONTAL_X" => MultidimensionalAxisKind.HorizontalX,
            "HORIZONTAL_Y" => MultidimensionalAxisKind.HorizontalY,
            "TEMPORAL" => MultidimensionalAxisKind.Temporal,
            "VERTICAL" => MultidimensionalAxisKind.Vertical,
            _ => MultidimensionalAxisKind.Unknown,
        };
        if (fromType != MultidimensionalAxisKind.Unknown)
        {
            return fromType;
        }

        // Remote NetCDF opened by the HDF5 driver keeps CF attributes but often
        // leaves the dimension type unset. Persist that classification here so
        // slice advertising does not guess from the axis name alone.
        if (!dimension.TryGetProperty("indexing_variable", out var indexing) ||
            indexing.ValueKind != JsonValueKind.Object)
        {
            return MultidimensionalAxisKind.Unknown;
        }

        foreach (var variable in indexing.EnumerateObject())
        {
            if (variable.Value.ValueKind != JsonValueKind.Object ||
                !variable.Value.TryGetProperty("attributes", out var attributes) ||
                attributes.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var classified = ClassifyCfAttribute(GetString(attributes, "axis"), GetString(attributes, "standard_name"));
            if (classified != MultidimensionalAxisKind.Unknown)
            {
                return classified;
            }
        }

        return MultidimensionalAxisKind.Unknown;
    }

    private static MultidimensionalAxisKind ClassifyCfAttribute(string? axis, string? standardName)
    {
        if (string.Equals(axis, "X", StringComparison.OrdinalIgnoreCase) ||
            standardName is "longitude" or "projection_x_coordinate")
        {
            return MultidimensionalAxisKind.HorizontalX;
        }

        if (string.Equals(axis, "Y", StringComparison.OrdinalIgnoreCase) ||
            standardName is "latitude" or "projection_y_coordinate")
        {
            return MultidimensionalAxisKind.HorizontalY;
        }

        if (string.Equals(axis, "T", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(standardName, "time", StringComparison.Ordinal))
        {
            return MultidimensionalAxisKind.Temporal;
        }

        if (string.Equals(axis, "Z", StringComparison.OrdinalIgnoreCase))
        {
            return MultidimensionalAxisKind.Vertical;
        }

        return MultidimensionalAxisKind.Unknown;
    }

    private static string? ReadIndexingVariableUnit(JsonElement dimension)
    {
        if (!dimension.TryGetProperty("indexing_variable", out var indexing) ||
            indexing.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // indexing_variable is keyed by the coordinate variable's short name.
        foreach (var variable in indexing.EnumerateObject().Where(variable => variable.Value.ValueKind == JsonValueKind.Object))
        {
            return GetString(variable.Value, "unit");
        }

        return null;
    }

    private static List<long> ReadInt64Array(JsonElement element, string property)
    {
        var values = new List<long>();
        if (element.TryGetProperty(property, out var arrayEl) && arrayEl.ValueKind == JsonValueKind.Array)
        {
            values.AddRange(arrayEl.EnumerateArray()
                .Select(entry => entry.TryGetInt64(out var value) ? (long?)value : null)
                .Where(value => value.HasValue)
                .Select(value => value.GetValueOrDefault()));
        }

        return values;
    }

    private static string? GetString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string ShortName(string fullName)
    {
        var slash = fullName.LastIndexOf('/');
        return slash >= 0 && slash < fullName.Length - 1 ? fullName[(slash + 1)..] : fullName;
    }

    private readonly record struct DimensionInfo(string Name, string FullName, long Size, MultidimensionalAxisKind Axis, string? Unit);
}

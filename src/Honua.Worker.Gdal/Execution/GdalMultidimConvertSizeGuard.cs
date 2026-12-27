// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.Worker.Gdal.Execution;

internal static class GdalMultidimConvertSizeGuard
{
    public static bool TryValidate(
        string mdimJson,
        GdalWorkerOptions opts,
        out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(mdimJson))
        {
            return true;
        }

        try
        {
            using var document = JsonDocument.Parse(mdimJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            var state = new SizeGuardState(opts);
            if (!TryAccumulateGroupArrays(document.RootElement, depth: 0, state))
            {
                error = state.Error;
                return false;
            }

            return true;
        }
        catch (JsonException)
        {
            return true;
        }
    }

    private sealed class SizeGuardState(GdalWorkerOptions options)
    {
        public GdalWorkerOptions Options { get; } = options;
        public long TotalElements { get; set; }
        public long TotalDecodedBytes { get; set; }
        public string Error { get; set; } = string.Empty;
    }

    private static bool TryAccumulateGroupArrays(
        JsonElement group,
        int depth,
        SizeGuardState state)
    {
        if (depth > 16)
        {
            state.Error = "multidimensional group hierarchy exceeds maximum nesting depth";
            return false;
        }

        var dimSizes = ReadGroupDimensionSizes(group);
        if (group.TryGetProperty("arrays", out var arrays) && arrays.ValueKind == JsonValueKind.Object)
        {
            foreach (var arrayProp in arrays.EnumerateObject())
            {
                if (arrayProp.Value.ValueKind == JsonValueKind.Object &&
                    !TryAccumulateSingleArray(arrayProp.Name, arrayProp.Value, dimSizes, state))
                {
                    return false;
                }
            }
        }

        if (group.TryGetProperty("groups", out var subGroups) && subGroups.ValueKind == JsonValueKind.Object)
        {
            foreach (var subGroup in subGroups.EnumerateObject())
            {
                if (subGroup.Value.ValueKind == JsonValueKind.Object &&
                    !TryAccumulateGroupArrays(subGroup.Value, depth + 1, state))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static Dictionary<string, long> ReadGroupDimensionSizes(JsonElement group)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        if (!group.TryGetProperty("dimensions", out var dims) || dims.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var dim in dims.EnumerateArray())
        {
            if (dim.ValueKind != JsonValueKind.Object ||
                !dim.TryGetProperty("size", out var sizeEl) ||
                !sizeEl.TryGetInt64(out var size) ||
                size < 0)
            {
                continue;
            }

            if (dim.TryGetProperty("full_name", out var fullEl) && fullEl.GetString() is { Length: > 0 } fullName)
            {
                result[fullName] = size;
            }

            if (dim.TryGetProperty("name", out var nameEl) && nameEl.GetString() is { Length: > 0 } name)
            {
                result.TryAdd(name, size);
            }
        }

        return result;
    }

    private static bool TryAccumulateSingleArray(
        string arrayName,
        JsonElement array,
        Dictionary<string, long> groupDimSizes,
        SizeGuardState state)
    {
        if (!TryReadArrayElementCount(array, groupDimSizes, out var elementCount, out var error))
        {
            state.Error = error;
            return false;
        }

        if (!elementCount.HasValue)
        {
            return true;
        }

        var elementBytes = ResolveDatatypeBytes(array);
        try
        {
            var arrayBytes = checked(elementCount.Value * elementBytes);
            state.TotalElements = checked(state.TotalElements + elementCount.Value);
            state.TotalDecodedBytes = checked(state.TotalDecodedBytes + arrayBytes);
        }
        catch (OverflowException)
        {
            state.Error = $"array '{arrayName}' dimensions overflow Zarr conversion size limits";
            return false;
        }

        if (state.TotalElements > state.Options.MaxRasterPixels)
        {
            state.Error = $"multidimensional coverage cell count {state.TotalElements} exceeds configured MaxRasterPixels={state.Options.MaxRasterPixels}";
            return false;
        }

        if (state.TotalDecodedBytes > state.Options.MaxDecodedRasterBytes)
        {
            state.Error = $"estimated multidimensional coverage decoded size {state.TotalDecodedBytes} bytes exceeds configured MaxDecodedRasterBytes={state.Options.MaxDecodedRasterBytes}";
            return false;
        }

        return true;
    }

    private static bool TryReadArrayElementCount(
        JsonElement array,
        Dictionary<string, long> groupDimSizes,
        out long? elementCount,
        out string error)
    {
        error = string.Empty;
        elementCount = null;

        if (TryGetShapeArray(array, "dimension_size", out var shapeEl) ||
            TryGetShapeArray(array, "shape", out shapeEl))
        {
            return TryMultiplyExplicitShape(shapeEl, out elementCount, out error);
        }

        if (array.TryGetProperty("dimensions", out var dims) &&
            dims.ValueKind == JsonValueKind.Array &&
            dims.GetArrayLength() > 0)
        {
            return TryMultiplyDimensionRefs(dims, groupDimSizes, out elementCount, out error);
        }

        return true;
    }

    private static bool TryMultiplyExplicitShape(
        JsonElement shapeEl,
        out long? elementCount,
        out string error)
    {
        error = string.Empty;
        elementCount = null;
        if (shapeEl.GetArrayLength() == 0)
        {
            return true;
        }

        long count = 1;
        foreach (var dimEl in shapeEl.EnumerateArray())
        {
            if (!dimEl.TryGetInt64(out var dimSize) || dimSize < 0)
            {
                error = "multidimensional array declares an invalid dimension size";
                return false;
            }

            if (!TryCheckedMultiply(ref count, dimSize, out error))
            {
                return false;
            }
        }

        elementCount = count;
        return true;
    }

    private static bool TryMultiplyDimensionRefs(
        JsonElement dims,
        Dictionary<string, long> groupDimSizes,
        out long? elementCount,
        out string error)
    {
        error = string.Empty;
        elementCount = null;
        long count = 1;
        foreach (var dimRef in dims.EnumerateArray())
        {
            if (!TryResolveDimensionSize(dimRef, groupDimSizes, out var dimSize))
            {
                elementCount = null;
                return true;
            }

            if (!TryCheckedMultiply(ref count, dimSize, out error))
            {
                return false;
            }
        }

        elementCount = count;
        return true;
    }

    private static bool TryResolveDimensionSize(
        JsonElement dimRef,
        Dictionary<string, long> groupDimSizes,
        out long dimSize)
    {
        if (dimRef.ValueKind == JsonValueKind.String &&
            dimRef.GetString() is { Length: > 0 } dimName &&
            groupDimSizes.TryGetValue(dimName, out dimSize))
        {
            return true;
        }

        if (dimRef.ValueKind == JsonValueKind.Object &&
            dimRef.TryGetProperty("size", out var sizeEl) &&
            sizeEl.TryGetInt64(out dimSize) &&
            dimSize >= 0)
        {
            return true;
        }

        dimSize = 0;
        return false;
    }

    private static bool TryCheckedMultiply(ref long count, long factor, out string error)
    {
        error = string.Empty;
        try
        {
            count = checked(count * factor);
            return true;
        }
        catch (OverflowException)
        {
            error = "multidimensional array dimensions overflow element count";
            return false;
        }
    }

    private static bool TryGetShapeArray(
        JsonElement array,
        string propertyName,
        out JsonElement element)
        => array.TryGetProperty(propertyName, out element)
            && element.ValueKind == JsonValueKind.Array;

    private static long ResolveDatatypeBytes(JsonElement array)
    {
        if (!array.TryGetProperty("datatype", out var dt))
        {
            return 8;
        }

        if (dt.ValueKind == JsonValueKind.Object &&
            dt.TryGetProperty("size", out var sizeEl) &&
            sizeEl.TryGetInt64(out var size) &&
            size > 0)
        {
            return size;
        }

        if (dt.ValueKind != JsonValueKind.String)
        {
            return 8;
        }

        return dt.GetString()?.ToUpperInvariant() switch
        {
            "BYTE" or "UINT8" or "INT8" => 1,
            "INT16" or "UINT16" or "FLOAT16" => 2,
            "INT32" or "UINT32" or "FLOAT32" or "CINT16" => 4,
            "INT64" or "UINT64" or "FLOAT64" or "CFLOAT32" or "CINT32" => 8,
            "CFLOAT64" => 16,
            _ => 8,
        };
    }
}

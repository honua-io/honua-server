// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.Worker.Gdal.Execution;

internal static class GdalMultidimConvertSizeGuard
{
    private readonly record struct ArrayElementCount(long? Count, string? Error);

    private readonly record struct ProductResult(long Value, string? Error);

    private readonly record struct ArraySpec(string Name, JsonElement Element);

    public static string? Validate(string mdimJson, GdalWorkerOptions opts)
    {
        if (string.IsNullOrWhiteSpace(mdimJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(mdimJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var state = new SizeGuardState(opts);
            return TryAccumulateGroupArrays(document.RootElement, depth: 0, state)
                ? null
                : state.Error;
        }
        catch (JsonException)
        {
            return null;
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
                    !TryAccumulateSingleArray(new ArraySpec(arrayProp.Name, arrayProp.Value), dimSizes, state))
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
        ArraySpec spec,
        Dictionary<string, long> groupDimSizes,
        SizeGuardState state)
    {
        var count = ReadArrayElementCount(spec.Element, groupDimSizes);
        if (count.Error is not null)
        {
            state.Error = count.Error;
            return false;
        }

        if (!count.Count.HasValue)
        {
            return true;
        }

        return TryAddArrayTotals(spec.Name, new ArrayTotals(count.Count.Value, ResolveDatatypeBytes(spec.Element)), state);
    }

    private readonly record struct ArrayTotals(long ElementCount, long ElementBytes);

    private static bool TryAddArrayTotals(
        string arrayName,
        ArrayTotals totals,
        SizeGuardState state)
    {
        try
        {
            var arrayBytes = checked(totals.ElementCount * totals.ElementBytes);
            state.TotalElements = checked(state.TotalElements + totals.ElementCount);
            state.TotalDecodedBytes = checked(state.TotalDecodedBytes + arrayBytes);
        }
        catch (OverflowException)
        {
            state.Error = $"array '{arrayName}' dimensions overflow Zarr conversion size limits";
            return false;
        }

        return CheckLimits(state);
    }

    private static bool CheckLimits(SizeGuardState state)
    {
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

    private static ArrayElementCount ReadArrayElementCount(
        JsonElement array,
        Dictionary<string, long> groupDimSizes)
    {
        var shape = FindShapeArray(array, "dimension_size") ?? FindShapeArray(array, "shape");
        if (shape is { } shapeEl)
        {
            return MultiplyExplicitShape(shapeEl);
        }

        if (array.TryGetProperty("dimensions", out var dims) &&
            dims.ValueKind == JsonValueKind.Array &&
            dims.GetArrayLength() > 0)
        {
            return MultiplyDimensionRefs(dims, groupDimSizes);
        }

        return default;
    }

    private static ArrayElementCount MultiplyExplicitShape(JsonElement shapeEl)
    {
        if (shapeEl.GetArrayLength() == 0)
        {
            return default;
        }

        long count = 1;
        foreach (var dimEl in shapeEl.EnumerateArray())
        {
            if (!dimEl.TryGetInt64(out var dimSize) || dimSize < 0)
            {
                return new(null, "multidimensional array declares an invalid dimension size");
            }

            var product = CheckedMultiply(count, dimSize);
            if (product.Error is not null)
            {
                return new(null, product.Error);
            }

            count = product.Value;
        }

        return new(count, null);
    }

    private static ArrayElementCount MultiplyDimensionRefs(
        JsonElement dims,
        Dictionary<string, long> groupDimSizes)
    {
        long count = 1;
        foreach (var dimRef in dims.EnumerateArray())
        {
            var dimSize = ResolveDimensionSize(dimRef, groupDimSizes);
            if (!dimSize.HasValue)
            {
                return default;
            }

            var product = CheckedMultiply(count, dimSize.Value);
            if (product.Error is not null)
            {
                return new(null, product.Error);
            }

            count = product.Value;
        }

        return new(count, null);
    }

    private static long? ResolveDimensionSize(
        JsonElement dimRef,
        Dictionary<string, long> groupDimSizes)
    {
        if (dimRef.ValueKind == JsonValueKind.String &&
            dimRef.GetString() is { Length: > 0 } dimName &&
            groupDimSizes.TryGetValue(dimName, out var namedSize))
        {
            return namedSize;
        }

        if (dimRef.ValueKind == JsonValueKind.Object &&
            dimRef.TryGetProperty("size", out var sizeEl) &&
            sizeEl.TryGetInt64(out var size) &&
            size >= 0)
        {
            return size;
        }

        return null;
    }

    private static ProductResult CheckedMultiply(long count, long factor)
    {
        try
        {
            return new(checked(count * factor), null);
        }
        catch (OverflowException)
        {
            return new(0, "multidimensional array dimensions overflow element count");
        }
    }

    private static JsonElement? FindShapeArray(JsonElement array, string propertyName)
        => array.TryGetProperty(propertyName, out var element) && element.ValueKind == JsonValueKind.Array
            ? element
            : null;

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

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Core.Features.Raster.ZarrParser;

internal static class ZarrCfPacking
{
    private const string ScaleAttribute = "scale_factor";
    private const string OffsetAttribute = "add_offset";

    public static ZarrPacking? Read(JsonElement? attributes, string arrayName)
    {
        if (attributes is not { ValueKind: JsonValueKind.Object } declared)
        {
            return null;
        }

        var scale = ReadFactor(declared, ScaleAttribute, arrayName);
        var offset = ReadFactor(declared, OffsetAttribute, arrayName);
        if (scale is null && offset is null)
        {
            return null;
        }

        if (scale is { } factor && !(Math.Abs(factor) > 0))
        {
            throw new InvalidDataException($"Zarr array '{arrayName}' declares a zero {ScaleAttribute}.");
        }

        return new ZarrPacking(scale ?? 1, offset ?? 0);
    }

    // The fill value is declared in stored units, so it is matched before scaling.
    public static byte[] Unpack(byte[] stored, ZarrArrayMetadata array, ZarrPacking packing)
    {
        var elementSize = ZarrSubsetReader.ResolveElementSize(array.DataType);
        var unpacked = new byte[checked(stored.Length / elementSize * sizeof(double))];
        var values = MemoryMarshal.Cast<byte, double>(unpacked.AsSpan());
        var spec = new ZarrBufferDecodeSpec
        {
            NormalizedDtype = ZarrTileRenderer.Normalize(array.DataType),
            FillValue = array.FillValue,
        };
        if (!ZarrValueDecoder.TryDecodeBufferWithFill(stored, spec, values))
        {
            throw new ZarrSubsetValidationException($"Packed Zarr dtype '{array.DataType}' is not supported.");
        }

        for (var index = 0; index < values.Length; index++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(
                unpacked.AsSpan(index * sizeof(double)),
                (values[index] * packing.ScaleFactor) + packing.AddOffset);
        }

        return unpacked;
    }

    // Some writers store a scalar attribute as a one-element array.
    private static double? ReadFactor(JsonElement attributes, string name, string arrayName)
    {
        if (!attributes.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 1)
        {
            value = value[0];
        }

        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var factor) && double.IsFinite(factor)
            ? factor
            : throw new InvalidDataException($"Zarr array '{arrayName}' has an unusable {name} attribute.");
    }
}

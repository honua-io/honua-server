// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Multidimensional.Domain;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed record ZarrFillValueRecord(
    string Kind,
    bool? BoolValue = null,
    long? Int64Value = null,
    ulong? UInt64Value = null,
    uint? Float32Bits = null,
    ulong? Float64Bits = null,
    string? StringValue = null);

internal sealed record ZarrArrayMetadataRecord(
    string Name,
    ZarrFormatVersion ZarrFormat,
    string RelativePath,
    int[] Shape,
    int[] Chunks,
    string DataType,
    string Order,
    string? Compressor,
    ZarrFillValueRecord? FillValue,
    string[] DimensionNames,
    ZarrChunkKeyEncoding ChunkKeyEncoding);

internal sealed record ZarrStoreMetadataRecord(
    ZarrFormatVersion ZarrFormat,
    int Srid,
    RasterExtent Extent,
    ZarrArrayMetadataRecord[] Arrays,
    string? PrimaryVariable,
    string? SpatialXDimension,
    string? SpatialYDimension,
    string? TemporalDimension,
    TemporalExtent? Temporal,
    ZarrAxis[] Axes,
    bool YAxisAscending);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ZarrStoreMetadataRecord))]
internal sealed partial class ZarrStoreCatalogJsonContext : JsonSerializerContext
{
    public static string Serialize(ZarrStoreMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var record = new ZarrStoreMetadataRecord(
            metadata.ZarrFormat,
            metadata.Srid,
            metadata.Extent,
            metadata.Arrays.Select(ToArrayRecord).ToArray(),
            metadata.PrimaryVariable,
            metadata.SpatialXDimension,
            metadata.SpatialYDimension,
            metadata.TemporalDimension,
            metadata.Temporal,
            metadata.Axes,
            metadata.YAxisAscending);
        return JsonSerializer.Serialize(record, Default.ZarrStoreMetadataRecord);
    }

    public static ZarrStoreMetadata Deserialize(string json)
    {
        var record = JsonSerializer.Deserialize(json, Default.ZarrStoreMetadataRecord)
            ?? throw new InvalidDataException("Stored Zarr metadata JSON could not be deserialized.");
        return new ZarrStoreMetadata(
            record.ZarrFormat,
            record.Srid,
            record.Extent,
            record.Arrays.Select(FromArrayRecord).ToArray(),
            record.PrimaryVariable,
            record.SpatialXDimension,
            record.SpatialYDimension,
            record.TemporalDimension,
            record.Temporal,
            record.Axes,
            record.YAxisAscending);
    }

    private static ZarrArrayMetadataRecord ToArrayRecord(ZarrArrayMetadata array)
        => new(
            array.Name,
            array.ZarrFormat,
            array.RelativePath,
            array.Shape,
            array.Chunks,
            array.DataType,
            array.Order,
            array.Compressor,
            EncodeFillValue(array.FillValue),
            array.DimensionNames,
            array.ChunkKeyEncoding);

    private static ZarrArrayMetadata FromArrayRecord(ZarrArrayMetadataRecord record)
        => new(
            record.Name,
            record.ZarrFormat,
            record.RelativePath,
            record.Shape,
            record.Chunks,
            record.DataType,
            record.Order,
            record.Compressor,
            DecodeFillValue(record.FillValue),
            record.DimensionNames,
            record.ChunkKeyEncoding);

    // Encode floating-point fill values by exact IEEE 754 bit pattern so NaN, Infinity, -Infinity,
    // and signed zeros survive PostgreSQL jsonb and restore their exact CLR type.
    private static ZarrFillValueRecord? EncodeFillValue(object? value) => value switch
    {
        null => null,
        bool boolean => new("bool", BoolValue: boolean),
        long signed => new("i64", Int64Value: signed),
        ulong unsigned => new("u64", UInt64Value: unsigned),
        int signed32 => new("i32", Int64Value: signed32),
        float single => new("f32", Float32Bits: BitConverter.SingleToUInt32Bits(single)),
        double number => new("f64", Float64Bits: BitConverter.DoubleToUInt64Bits(number)),
        string text => new("str", StringValue: text),
        _ => throw new InvalidOperationException($"Unsupported Zarr fill value type '{value.GetType().Name}'.")
    };

    private static object? DecodeFillValue(ZarrFillValueRecord? record) => record switch
    {
        null => null,
        { Kind: "bool", BoolValue: { } boolean } => boolean,
        { Kind: "i64", Int64Value: { } signed } => signed,
        { Kind: "u64", UInt64Value: { } unsigned } => unsigned,
        { Kind: "i32", Int64Value: { } signed32 } => checked((int)signed32),
        { Kind: "f32", Float32Bits: { } bits32 } => BitConverter.UInt32BitsToSingle(bits32),
        { Kind: "f64", Float64Bits: { } bits64 } => BitConverter.UInt64BitsToDouble(bits64),
        { Kind: "str", StringValue: { } text } => text,
        _ => throw new InvalidDataException($"Unknown stored Zarr fill value kind '{record.Kind}'.")
    };
}

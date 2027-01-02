// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Multidimensional.Domain;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed class ZarrFillValueRecord
{
    public required string Kind { get; init; }
    public bool? BoolValue { get; init; }
    public long? Int64Value { get; init; }
    public ulong? UInt64Value { get; init; }
    public uint? Float32Bits { get; init; }
    public ulong? Float64Bits { get; init; }
    public string? StringValue { get; init; }
}

internal sealed class ZarrArrayMetadataRecord
{
    public required string Name { get; init; }
    public required ZarrFormatVersion ZarrFormat { get; init; }
    public required string RelativePath { get; init; }
    public required int[] Shape { get; init; }
    public required int[] Chunks { get; init; }
    public required string DataType { get; init; }
    public required string Order { get; init; }
    public string? Compressor { get; init; }
    public ZarrFillValueRecord? FillValue { get; init; }
    public required string[] DimensionNames { get; init; }
    public required ZarrChunkKeyEncoding ChunkKeyEncoding { get; init; }
    public ZarrPackingRecord? Packing { get; init; }
}

internal sealed class ZarrPackingRecord
{
    public required double ScaleFactor { get; init; }
    public required double AddOffset { get; init; }
}

internal sealed class ZarrStoreMetadataRecord
{
    public required ZarrFormatVersion ZarrFormat { get; init; }
    public required int Srid { get; init; }
    public required RasterExtent Extent { get; init; }
    public required ZarrArrayMetadataRecord[] Arrays { get; init; }
    public string? PrimaryVariable { get; init; }
    public string? SpatialXDimension { get; init; }
    public string? SpatialYDimension { get; init; }
    public string? TemporalDimension { get; init; }
    public TemporalExtent? Temporal { get; init; }
    public required ZarrAxis[] Axes { get; init; }
    public bool YAxisAscending { get; init; }
    public GeoZarrConventionsMetadata? GeoZarr { get; init; }
    public bool EnrichedFromSource { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ZarrStoreMetadataRecord))]
internal sealed partial class ZarrStoreCatalogJsonContext : JsonSerializerContext
{
    public static string Serialize(ZarrStoreMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var record = new ZarrStoreMetadataRecord
        {
            ZarrFormat = metadata.ZarrFormat,
            Srid = metadata.Srid,
            Extent = metadata.Extent,
            Arrays = metadata.Arrays.Select(ToArrayRecord).ToArray(),
            PrimaryVariable = metadata.PrimaryVariable,
            SpatialXDimension = metadata.SpatialXDimension,
            SpatialYDimension = metadata.SpatialYDimension,
            TemporalDimension = metadata.TemporalDimension,
            Temporal = metadata.Temporal,
            Axes = metadata.Axes,
            YAxisAscending = metadata.YAxisAscending,
            GeoZarr = metadata.GeoZarr,
            EnrichedFromSource = metadata.EnrichedFromSource,
        };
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
            record.YAxisAscending)
        {
            GeoZarr = record.GeoZarr,
            EnrichedFromSource = record.EnrichedFromSource,
        };
    }

    private static ZarrArrayMetadataRecord ToArrayRecord(ZarrArrayMetadata array) => new()
    {
        Name = array.Name,
        ZarrFormat = array.ZarrFormat,
        RelativePath = array.RelativePath,
        Shape = array.Shape,
        Chunks = array.Chunks,
        DataType = array.DataType,
        Order = array.Order,
        Compressor = array.Compressor,
        FillValue = EncodeFillValue(array.FillValue),
        DimensionNames = array.DimensionNames,
        ChunkKeyEncoding = array.ChunkKeyEncoding,
        Packing = array.Packing is { } packing
            ? new() { ScaleFactor = packing.ScaleFactor, AddOffset = packing.AddOffset }
            : null,
    };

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
            record.ChunkKeyEncoding)
        {
            Packing = record.Packing is { } packing
                ? new ZarrPacking(packing.ScaleFactor, packing.AddOffset)
                : null,
        };

    // Encode floating-point fill values by exact IEEE 754 bit pattern so NaN, Infinity, -Infinity,
    // and signed zeros survive PostgreSQL jsonb and restore their exact CLR type.
    private static ZarrFillValueRecord? EncodeFillValue(object? value) => value switch
    {
        null => null,
        bool boolean => new() { Kind = "bool", BoolValue = boolean },
        long signed => new() { Kind = "i64", Int64Value = signed },
        ulong unsigned => new() { Kind = "u64", UInt64Value = unsigned },
        int signed32 => new() { Kind = "i32", Int64Value = signed32 },
        float single => new() { Kind = "f32", Float32Bits = BitConverter.SingleToUInt32Bits(single) },
        double number => new() { Kind = "f64", Float64Bits = BitConverter.DoubleToUInt64Bits(number) },
        string text => new() { Kind = "str", StringValue = text },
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

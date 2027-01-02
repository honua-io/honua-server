// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text.Json;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Services;

namespace Honua.Protocols.Ogc.Api.Coverages.Services;

internal sealed record CoverageJsonAxis(string Name, double Start, double Stop, int Count);

internal readonly record struct CoverageJsonEncoding(string? Crs, object? FillValue = null);

internal static class CoverageJsonWriter
{
    public static byte[] Write(
        ZarrSubsetResult result,
        IReadOnlyList<CoverageJsonAxis> axes,
        CoverageJsonEncoding encoding)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(axes);

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "Coverage");

            WriteDomain(writer, axes, encoding.Crs);
            WriteParameters(writer, result.Variable);
            WriteRanges(writer, result, (axes, encoding.FillValue));

            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private static void WriteDomain(
        Utf8JsonWriter writer,
        IReadOnlyList<CoverageJsonAxis> axes,
        string? crs)
    {
        writer.WriteStartObject("domain");
        writer.WriteString("type", "Domain");
        var hasSpatialAxes = axes.Any(static axis => axis.Name == "x") && axes.Any(static axis => axis.Name == "y");
        CrsDefinition? definition = hasSpatialAxes && SpatialReferenceHelpers.TryParseCrsDefinition(crs, out var parsed)
            ? parsed
            : null;

        // A Grid domain requires referencing for its horizontal axes, and may add only z and t
        // with referenced heights and times; other axes or unreferenced stores omit domainType.
        if (definition is not null && axes.Count == 2)
        {
            writer.WriteString("domainType", "Grid");
        }

        writer.WriteStartObject("axes");
        foreach (var axis in axes)
        {
            writer.WriteStartObject(axis.Name);
            writer.WriteNumber("start", axis.Start);
            writer.WriteNumber("stop", axis.Stop);
            writer.WriteNumber("num", axis.Count);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();

        if (definition is { } resolved)
        {
            WriteReferencing(writer, resolved);
        }

        writer.WriteEndObject();
    }

    private static void WriteReferencing(Utf8JsonWriter writer, CrsDefinition crs)
    {
        string[] coordinates = crs.AxisOrder == AxisOrder.NorthEast ? ["y", "x"] : ["x", "y"];
        writer.WriteStartArray("referencing");
        writer.WriteStartObject();
        writer.WriteStartArray("coordinates");
        foreach (var coordinate in coordinates)
        {
            writer.WriteStringValue(coordinate);
        }
        writer.WriteEndArray();
        writer.WriteStartObject("system");
        writer.WriteString("type", crs.IsGeographic ? "GeographicCRS" : "ProjectedCRS");
        writer.WriteString("id", crs.Uri);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndArray();
    }

    private static void WriteParameters(Utf8JsonWriter writer, string variable)
    {
        writer.WriteStartObject("parameters");
        writer.WriteStartObject(variable);
        writer.WriteString("type", "Parameter");
        writer.WriteStartObject("observedProperty");
        writer.WriteStartObject("label");
        writer.WriteString("en", variable);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteRanges(
        Utf8JsonWriter writer,
        ZarrSubsetResult result,
        (IReadOnlyList<CoverageJsonAxis> Axes, object? FillValue) range)
    {
        writer.WriteStartObject("ranges");
        writer.WriteStartObject(result.Variable);
        writer.WriteString("type", "NdArray");
        writer.WriteString("dataType", ResolveCovJsonDataType(result.DataType));

        writer.WriteStartArray("axisNames");
        foreach (var axis in range.Axes)
        {
            writer.WriteStringValue(axis.Name);
        }
        writer.WriteEndArray();

        writer.WriteStartArray("shape");
        foreach (var size in result.Shape)
        {
            writer.WriteNumberValue(size);
        }
        writer.WriteEndArray();

        writer.WriteStartArray("values");
        WriteValues(writer, result, range.FillValue);
        writer.WriteEndArray();

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static string ResolveCovJsonDataType(string dtype)
        => NormalizeDataType(dtype) is ['f', ..] ? "float" : "integer";

    private static void WriteValues(Utf8JsonWriter writer, ZarrSubsetResult result, object? fillValue)
    {
        var data = result.Data.AsSpan();
        var dtype = NormalizeDataType(result.DataType);
        switch (dtype)
        {
            case "f4":
            case "f8":
                WriteFloatValues(writer, data, (dtype, fillValue));
                break;
            case "i1":
            case "i2":
            case "i4":
            case "i8":
                WriteSignedValues(writer, data, (dtype, fillValue));
                break;
            case "u1":
            case "b1":
            case "u2":
            case "u4":
            case "u8":
                WriteUnsignedValues(writer, data, (dtype, fillValue));
                break;
            default:
                throw new InvalidOperationException(
                    $"Zarr dtype '{result.DataType}' is not supported for CoverageJSON output.");
        }
    }

    private static void WriteFloatValues(
        Utf8JsonWriter writer,
        ReadOnlySpan<byte> data,
        (string Dtype, object? FillValue) spec)
    {
        var hasFill = ZarrValueDecoder.TryGetFiniteFillValue(spec.FillValue, out var fill);
        var stride = spec.Dtype == "f4" ? 4 : 8;
        for (var offset = 0; offset + stride <= data.Length; offset += stride)
        {
            double value = stride == 4
                ? BinaryPrimitives.ReadSingleLittleEndian(data[offset..])
                : BinaryPrimitives.ReadDoubleLittleEndian(data[offset..]);
            if ((hasFill && value.CompareTo(fill) == 0) || !double.IsFinite(value))
            {
                writer.WriteNullValue();
            }
            else
            {
                writer.WriteNumberValue(value);
            }
        }
    }

    private static void WriteSignedValues(
        Utf8JsonWriter writer,
        ReadOnlySpan<byte> data,
        (string Dtype, object? FillValue) spec)
    {
        var fill = ZarrValueDecoder.GetSignedFillValue(spec.FillValue);
        var stride = spec.Dtype switch { "i1" => 1, "i2" => 2, "i4" => 4, _ => 8 };
        for (var offset = 0; offset + stride <= data.Length; offset += stride)
        {
            long value = stride switch
            {
                1 => (sbyte)data[offset],
                2 => BinaryPrimitives.ReadInt16LittleEndian(data[offset..]),
                4 => BinaryPrimitives.ReadInt32LittleEndian(data[offset..]),
                _ => BinaryPrimitives.ReadInt64LittleEndian(data[offset..]),
            };
            if (fill.HasValue && value == fill.Value)
            {
                writer.WriteNullValue();
            }
            else
            {
                writer.WriteNumberValue(value);
            }
        }
    }

    private static void WriteUnsignedValues(
        Utf8JsonWriter writer,
        ReadOnlySpan<byte> data,
        (string Dtype, object? FillValue) spec)
    {
        var fill = ZarrValueDecoder.GetUnsignedFillValue(spec.FillValue);
        var stride = spec.Dtype switch { "u1" or "b1" => 1, "u2" => 2, "u4" => 4, _ => 8 };
        for (var offset = 0; offset + stride <= data.Length; offset += stride)
        {
            ulong value = stride switch
            {
                1 => data[offset],
                2 => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]),
                4 => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]),
                _ => BinaryPrimitives.ReadUInt64LittleEndian(data[offset..]),
            };
            if (fill.HasValue && value == fill.Value)
            {
                writer.WriteNullValue();
            }
            else
            {
                writer.WriteNumberValue(value);
            }
        }
    }

    private static string NormalizeDataType(string dtype)
        => dtype.Length > 0 && dtype[0] is '<' or '|' or '=' ? dtype[1..] : dtype;
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Core.Features.Raster.Rendering;

public enum RasterResampling
{
    Nearest,
    Bilinear
}

public enum RasterOutputFormat
{
    Png,
    Jpeg,
    Webp,
    Tif,
    Npy
}

public readonly record struct RasterRescaleRange(double Min, double Max);

public readonly record struct RasterColormapInterval
{
    public required double Min { get; init; }
    public required double Max { get; init; }
    public required byte Red { get; init; }
    public required byte Green { get; init; }
    public required byte Blue { get; init; }
    public required byte Alpha { get; init; }
}

public sealed record RasterRenderSpec
{
    public const int MaxBands = 16;
    public const int MaxRescaleEntries = 16;

    public IReadOnlyList<int>? Bands { get; init; }

    public RasterExpression? Expression { get; init; }

    public IReadOnlyList<RasterRescaleRange>? Rescale { get; init; }

    public string? ColormapName { get; init; }

    public RasterColormap? Colormap { get; init; }

    public IReadOnlyList<RasterColormapInterval>? ColormapIntervals { get; init; }

    public double? NoData { get; init; }

    public RasterResampling Resampling { get; init; } = RasterResampling.Nearest;

    public bool ReturnMask { get; init; } = true;

    public string? Algorithm { get; init; }

    public JsonElement? AlgorithmParams { get; init; }

    public RasterOutputFormat Format { get; init; } = RasterOutputFormat.Png;

    public bool IsDefault { get; init; } = true;

    public string? CanonicalHash => IsDefault ? null : ComputeCanonicalHash();

    public static RasterRenderSpec Default { get; } = new() { IsDefault = true };

    public string ToCanonicalJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            WriteCanonicalJson(writer);
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private string ComputeCanonicalHash()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            WriteCanonicalJson(writer);
        }

        var hash = SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length));
        return Convert.ToHexStringLower(hash);
    }

    private void WriteCanonicalJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        WriteBands(writer);
        WriteExpression(writer);
        WriteRescale(writer);
        WriteColormap(writer);
        WriteOptions(writer);
        WriteAlgorithm(writer);
        if (Format != RasterOutputFormat.Png)
        {
            writer.WriteString("format", Format.ToString().ToLowerInvariant());
        }

        writer.WriteEndObject();
    }

    private void WriteBands(Utf8JsonWriter writer)
    {
        if (Bands is not { Count: > 0 } bands)
        {
            return;
        }

        writer.WriteStartArray("bands");
        foreach (var band in bands)
        {
            writer.WriteNumberValue(band);
        }

        writer.WriteEndArray();
    }

    private void WriteExpression(Utf8JsonWriter writer)
    {
        if (Expression is null)
        {
            return;
        }

        writer.WritePropertyName("expression");
        Expression.WriteCanonicalJson(writer);
    }

    private void WriteRescale(Utf8JsonWriter writer)
    {
        if (Rescale is not { Count: > 0 } rescale)
        {
            return;
        }

        writer.WriteStartArray("rescale");
        foreach (var range in rescale)
        {
            writer.WriteStartArray();
            RasterLiteralNode.WriteCanonicalNumber(writer, range.Min);
            RasterLiteralNode.WriteCanonicalNumber(writer, range.Max);
            writer.WriteEndArray();
        }

        writer.WriteEndArray();
    }

    private void WriteColormap(Utf8JsonWriter writer)
    {
        if (!string.IsNullOrWhiteSpace(ColormapName))
        {
            writer.WriteString("colormapName", ColormapName.Trim().ToLowerInvariant());
            return;
        }

        if (ColormapIntervals is { Count: > 0 } intervals)
        {
            WriteColormapIntervals(writer, intervals);
            return;
        }

        if (Colormap is not null)
        {
            WriteColormapEntries(writer, Colormap);
        }
    }

    private static void WriteColormapIntervals(Utf8JsonWriter writer, IReadOnlyList<RasterColormapInterval> intervals)
    {
        writer.WriteStartArray("colormapIntervals");
        foreach (var entry in intervals.OrderBy(static e => e.Min).ThenBy(static e => e.Max))
        {
            writer.WriteStartArray();
            RasterLiteralNode.WriteCanonicalNumber(writer, entry.Min);
            RasterLiteralNode.WriteCanonicalNumber(writer, entry.Max);
            writer.WriteNumberValue(entry.Red);
            writer.WriteNumberValue(entry.Green);
            writer.WriteNumberValue(entry.Blue);
            writer.WriteNumberValue(entry.Alpha);
            writer.WriteEndArray();
        }

        writer.WriteEndArray();
    }

    private static void WriteColormapEntries(Utf8JsonWriter writer, RasterColormap colormap)
    {
        writer.WriteStartArray("colormap");
        foreach (var entry in colormap.Entries.OrderBy(static e => e.Value))
        {
            writer.WriteStartArray();
            RasterLiteralNode.WriteCanonicalNumber(writer, entry.Value);
            writer.WriteNumberValue(entry.Red);
            writer.WriteNumberValue(entry.Green);
            writer.WriteNumberValue(entry.Blue);
            writer.WriteNumberValue(entry.Alpha);
            writer.WriteEndArray();
        }

        writer.WriteEndArray();
    }

    private void WriteOptions(Utf8JsonWriter writer)
    {
        if (NoData is { } noData)
        {
            writer.WritePropertyName("nodata");
            RasterLiteralNode.WriteCanonicalNumber(writer, noData);
        }

        if (Resampling != RasterResampling.Nearest)
        {
            writer.WriteString("resampling", Resampling.ToString().ToLowerInvariant());
        }

        if (!ReturnMask)
        {
            writer.WriteBoolean("returnMask", false);
        }
    }

    private void WriteAlgorithm(Utf8JsonWriter writer)
    {
        if (!string.IsNullOrWhiteSpace(Algorithm))
        {
            writer.WriteString("algorithm", Algorithm.Trim().ToLowerInvariant());
        }

        if (AlgorithmParams is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } algParams)
        {
            writer.WritePropertyName("algorithmParams");
            WriteSortedJsonElement(writer, algParams);
        }
    }

    internal static string CanonicalizeJson(JsonElement element)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            WriteSortedJsonElement(writer, element);
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteSortedJsonElement(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(static p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteSortedJsonElement(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteSortedJsonElement(writer, item);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.Number:
                WriteCanonicalJsonNumber(writer, element);
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static void WriteCanonicalJsonNumber(Utf8JsonWriter writer, JsonElement element)
    {
        if (element.TryGetInt64(out var integer))
        {
            writer.WriteNumberValue(integer);
            return;
        }

        if (element.TryGetDouble(out var number) && double.IsFinite(number))
        {
            if (BitConverter.DoubleToInt64Bits(number) == unchecked((long)0x8000_0000_0000_0000))
            {
                number = 0;
            }

            writer.WriteNumberValue(number);
            return;
        }

        element.WriteTo(writer);
    }
}

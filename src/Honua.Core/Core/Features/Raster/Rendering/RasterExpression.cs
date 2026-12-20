// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;

namespace Honua.Core.Features.Raster.Rendering;

public static class RasterExpressionLimits
{
    public const int MaxInfixLength = 512;
    public const int MaxJsonBytes = 8192;
    public const int MaxNodes = 128;
    public const int MaxDepth = 16;
    public const int MaxDistinctBands = 16;
    public const int MaxOutputBands = 4;
}

public sealed class RasterExpressionException : Exception
{
    public RasterExpressionException(string message, int? position = null, string? jsonPointer = null)
        : base(message)
    {
        Position = position;
        JsonPointer = jsonPointer;
    }

    public string Code => "expression_invalid";

    public int? Position { get; }

    public string? JsonPointer { get; }
}

public abstract record RasterExpressionNode
{
    internal abstract void WriteCanonicalJson(Utf8JsonWriter writer);
}

public sealed record RasterLiteralNode(double Value) : RasterExpressionNode
{
    internal override void WriteCanonicalJson(Utf8JsonWriter writer)
    {
        writer.WriteStartArray();
        writer.WriteStringValue("lit");
        WriteCanonicalNumber(writer, Value);
        writer.WriteEndArray();
    }

    internal static void WriteCanonicalNumber(Utf8JsonWriter writer, double value)
    {
        if (double.IsNaN(value))
        {
            writer.WriteStringValue("nan");
            return;
        }

        if (BitConverter.DoubleToInt64Bits(value) == unchecked((long)0x8000_0000_0000_0000))
        {
            value = 0;
        }

        writer.WriteStringValue(value.ToString("R", CultureInfo.InvariantCulture));
    }
}

public sealed record RasterBandNode(int Band) : RasterExpressionNode
{
    internal override void WriteCanonicalJson(Utf8JsonWriter writer)
    {
        writer.WriteStartArray();
        writer.WriteStringValue("band");
        writer.WriteNumberValue(Band);
        writer.WriteEndArray();
    }
}

public sealed record RasterAssetBandNode(string Asset, int Band) : RasterExpressionNode
{
    internal override void WriteCanonicalJson(Utf8JsonWriter writer)
    {
        writer.WriteStartArray();
        writer.WriteStringValue("asset");
        writer.WriteStringValue(Asset.ToLowerInvariant());
        writer.WriteNumberValue(Band);
        writer.WriteEndArray();
    }
}

public sealed record RasterUnaryNode(string Operator, RasterExpressionNode Operand) : RasterExpressionNode
{
    internal override void WriteCanonicalJson(Utf8JsonWriter writer)
    {
        writer.WriteStartArray();
        writer.WriteStringValue(Operator);
        Operand.WriteCanonicalJson(writer);
        writer.WriteEndArray();
    }
}

public sealed record RasterBinaryNode(string Operator, RasterExpressionNode Left, RasterExpressionNode Right)
    : RasterExpressionNode
{
    internal override void WriteCanonicalJson(Utf8JsonWriter writer)
    {
        writer.WriteStartArray();
        writer.WriteStringValue(Operator);
        Left.WriteCanonicalJson(writer);
        Right.WriteCanonicalJson(writer);
        writer.WriteEndArray();
    }
}

public sealed record RasterCallNode(string Function, IReadOnlyList<RasterExpressionNode> Arguments)
    : RasterExpressionNode
{
    internal override void WriteCanonicalJson(Utf8JsonWriter writer)
    {
        writer.WriteStartArray();
        writer.WriteStringValue(Function.ToLowerInvariant());
        foreach (var argument in Arguments)
        {
            argument.WriteCanonicalJson(writer);
        }

        writer.WriteEndArray();
    }
}

public sealed class RasterExpression
{
    public RasterExpression(IReadOnlyList<RasterExpressionNode> outputs)
    {
        ArgumentNullException.ThrowIfNull(outputs);
        if (outputs.Count is 0 or > RasterExpressionLimits.MaxOutputBands)
        {
            throw new RasterExpressionException(
                $"Expression must define between 1 and {RasterExpressionLimits.MaxOutputBands} output bands.");
        }

        Outputs = outputs;
    }

    public IReadOnlyList<RasterExpressionNode> Outputs { get; }

    public static RasterExpression Parse(string infix) => RasterExpressionParser.Parse(infix);

    internal void WriteCanonicalJson(Utf8JsonWriter writer)
    {
        writer.WriteStartArray();
        foreach (var output in Outputs)
        {
            output.WriteCanonicalJson(writer);
        }

        writer.WriteEndArray();
    }
}

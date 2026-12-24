// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;

namespace Honua.Core.Features.Raster.Rendering;

// Array-form expressions, such as ["/", ["band", 4], 2], lowered to the nodes the infix parser builds.
internal static partial class RasterJsonExpressionParser
{
    private static readonly JsonDocumentOptions ReadOptions = new() { MaxDepth = 2 * RasterExpressionLimits.MaxDepth };

    public static RasterExpression Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (Encoding.UTF8.GetByteCount(json) > RasterExpressionLimits.MaxJsonBytes)
        {
            throw Fail($"Expression exceeds maximum size of {RasterExpressionLimits.MaxJsonBytes} bytes.", string.Empty);
        }

        try
        {
            using var document = JsonDocument.Parse(json, ReadOptions);
            return new RasterExpression(new ParseState().ParseOutputs(document.RootElement));
        }
        catch (JsonException)
        {
            throw Fail("Expression is not valid JSON or is nested too deeply.", string.Empty);
        }
    }

    private static RasterExpressionException Fail(string message, string pointer) => new(message, jsonPointer: pointer);

    private sealed partial class ParseState
    {
        private readonly HashSet<string> _distinctBands = new(StringComparer.OrdinalIgnoreCase);
        private int _nodeCount;

        // An array that starts with an operator name is one expression; any other array lists one expression per output band.
        public RasterExpressionNode[] ParseOutputs(JsonElement root)
        {
            var isOutputList = root.ValueKind == JsonValueKind.Array
                && root.GetArrayLength() > 0
                && root[0].ValueKind != JsonValueKind.String;
            if (!isOutputList)
            {
                return [ParseNode(new Operand(root, string.Empty, 0))];
            }

            if (root.GetArrayLength() > RasterExpressionLimits.MaxOutputBands)
            {
                throw Fail(
                    $"Expression exceeds maximum of {RasterExpressionLimits.MaxOutputBands} output bands.",
                    $"/{RasterExpressionLimits.MaxOutputBands}");
            }

            return root.EnumerateArray().Select((output, index) => ParseNode(new Operand(output, $"/{index}", 0))).ToArray();
        }

        private RasterExpressionNode ParseNode(Operand operand)
        {
            if (operand.Depth > RasterExpressionLimits.MaxDepth)
            {
                throw Fail($"Expression exceeds maximum depth of {RasterExpressionLimits.MaxDepth}.", operand.Pointer);
            }

            return operand.Element.ValueKind switch
            {
                JsonValueKind.Number => ParseLiteral(operand),
                JsonValueKind.Array => ParseOperation(ReadOperation(operand)),
                _ => throw Fail("Expected a number or an array that starts with an operator name.", operand.Pointer),
            };
        }

        // The infix form has no negative literals: a minus sign is an operator there.
        private RasterExpressionNode ParseLiteral(Operand operand)
        {
            if (!operand.Element.TryGetDouble(out var value) || !double.IsFinite(value))
            {
                throw Fail("Numeric literal is out of range.", operand.Pointer);
            }

            var magnitude = Count(new RasterLiteralNode(Math.Abs(value)), operand.Pointer);
            return double.IsNegative(value) ? Count(new RasterUnaryNode("-", magnitude), operand.Pointer) : magnitude;
        }

        private static Operation ReadOperation(Operand operand)
        {
            var element = operand.Element;
            if (element.GetArrayLength() == 0 || element[0].ValueKind != JsonValueKind.String)
            {
                throw Fail("Expected an operator name as the first array entry.", operand.Pointer);
            }

            var operands = element.EnumerateArray().Skip(1)
                .Select((child, index) => new Operand(child, $"{operand.Pointer}/{index + 1}", operand.Depth + 1))
                .ToArray();
            return new Operation(ReadText(element[0], $"{operand.Pointer}/0"), operands, operand.Pointer);
        }

        private static string ReadText(JsonElement text, string pointer)
        {
            try
            {
                return text.GetString()!;
            }
            catch (InvalidOperationException)
            {
                throw Fail("Text contains an escape sequence that is not a valid character.", pointer);
            }
        }

        private RasterExpressionNode Count(RasterExpressionNode node, string pointer)
            => ++_nodeCount <= RasterExpressionLimits.MaxNodes
                ? node
                : throw Fail($"Expression exceeds maximum of {RasterExpressionLimits.MaxNodes} AST nodes.", pointer);

        private void RegisterBand(string key, string pointer)
        {
            _distinctBands.Add(key);
            if (_distinctBands.Count > RasterExpressionLimits.MaxDistinctBands)
            {
                throw Fail($"Expression exceeds maximum of {RasterExpressionLimits.MaxDistinctBands} distinct band references.", pointer);
            }
        }
    }

    private readonly record struct Operand(JsonElement Element, string Pointer, int Depth);

    private readonly record struct Operation(string Name, Operand[] Operands, string Pointer);
}

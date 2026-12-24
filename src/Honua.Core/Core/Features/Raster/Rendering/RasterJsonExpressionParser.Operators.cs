// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.Core.Features.Raster.Rendering;

internal static partial class RasterJsonExpressionParser
{
    // Style-expression names for operators and functions the infix form spells differently.
    private static readonly Dictionary<string, string> InfixNames = new(StringComparer.Ordinal)
    {
        ["^"] = "**",
        ["!"] = "~",
        ["all"] = "&",
        ["any"] = "|",
        ["ln"] = "log",
        ["asin"] = "arcsin",
        ["acos"] = "arccos",
        ["atan"] = "arctan",
    };

    private static readonly HashSet<string> BinaryOperators = new(StringComparer.Ordinal)
    {
        "-", "/", "%", "**", "<", "<=", ">", ">=", "==", "!=",
    };

    private static readonly HashSet<string> RepeatableOperators = new(StringComparer.Ordinal) { "+", "*", "&", "|" };

    private static readonly HashSet<string> RepeatableFunctions = new(StringComparer.Ordinal) { "min", "max" };

    private sealed partial class ParseState
    {
        private RasterExpressionNode ParseOperation(Operation operation)
        {
            switch (operation.Name)
            {
                case "band":
                    return ParseBand(operation);
                case "asset":
                    return ParseAssetBand(operation);
                case "case":
                    return ParseCase(operation);
                case "pi" or "e":
                    RequireCount(operation, 0);
                    return Count(new RasterLiteralNode(operation.Name == "pi" ? Math.PI : Math.E), operation.Pointer);
                default:
                    var name = InfixNames.GetValueOrDefault(operation.Name, operation.Name);
                    return ParseArithmetic(operation with { Name = name });
            }
        }

        private RasterExpressionNode ParseArithmetic(Operation operation)
        {
            var (name, operands, pointer) = operation;
            if (name == "~" || (name == "-" && operands.Length == 1))
            {
                RequireCount(operation, 1);
                return Count(new RasterUnaryNode(name, ParseNode(operands[0])), pointer);
            }

            if (RepeatableOperators.Contains(name))
            {
                return Fold(operation, static (function, left, right) => new RasterBinaryNode(function, left, right));
            }

            if (RepeatableFunctions.Contains(name))
            {
                return Fold(operation, static (function, left, right) => new RasterCallNode(function, [left, right]));
            }

            if (BinaryOperators.Contains(name))
            {
                RequireCount(operation, 2);
                return Count(new RasterBinaryNode(name, ParseNode(operands[0]), ParseNode(operands[1])), pointer);
            }

            if (!RasterExpressionParser.FunctionArities.TryGetValue(name, out var arity))
            {
                throw Fail($"Unknown operator '{name}'.", pointer + "/0");
            }

            RequireCount(operation, arity);
            return Count(new RasterCallNode(name.ToLowerInvariant(), operands.Select(ParseNode).ToArray()), pointer);
        }

        private RasterExpressionNode Fold(
            Operation operation,
            Func<string, RasterExpressionNode, RasterExpressionNode, RasterExpressionNode> combine)
        {
            if (operation.Operands.Length < 2)
            {
                throw Fail($"Operator '{operation.Name}' expects at least 2 operands.", operation.Pointer);
            }

            var result = ParseNode(operation.Operands[0]);
            foreach (var operand in operation.Operands.AsSpan(1))
            {
                result = Count(combine(operation.Name, result, ParseNode(operand)), operation.Pointer);
            }

            return result;
        }

        // ["case", condition, value, ..., fallback] becomes nested where() calls.
        private RasterExpressionNode ParseCase(Operation operation)
        {
            var operands = operation.Operands;
            if (operands.Length < 3 || operands.Length % 2 == 0)
            {
                throw Fail("Operator 'case' expects condition and value pairs followed by a fallback.", operation.Pointer);
            }

            // Each further pair is a conditional inside the one before it.
            var lastPair = (operands.Length / 2) - 1;
            var parsed = operands
                .Select((operand, index) => ParseNode(operand with { Depth = operand.Depth + Math.Min(index / 2, lastPair) }))
                .ToArray();
            var result = parsed[^1];
            for (var pair = parsed.Length - 3; pair >= 0; pair -= 2)
            {
                result = Count(new RasterCallNode("where", [parsed[pair], parsed[pair + 1], result]), operation.Pointer);
            }

            return result;
        }

        private RasterExpressionNode ParseBand(Operation operation)
        {
            RequireCount(operation, 1);
            var band = ReadBandNumber(operation.Operands[0]);
            RegisterBand($"b{band}", operation.Pointer);
            return Count(new RasterBandNode(band), operation.Pointer);
        }

        private RasterExpressionNode ParseAssetBand(Operation operation)
        {
            RequireCount(operation, 2);
            var name = operation.Operands[0];
            if (name.Element.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(ReadText(name.Element, name.Pointer)))
            {
                throw Fail("Expected an asset name.", name.Pointer);
            }

            var band = ReadBandNumber(operation.Operands[1]);
            var asset = ReadText(name.Element, name.Pointer);
            RegisterBand($"{asset}_b{band}", operation.Pointer);
            return Count(new RasterAssetBandNode(asset, band), operation.Pointer);
        }

        private static int ReadBandNumber(Operand operand)
            => operand.Element.ValueKind == JsonValueKind.Number && operand.Element.TryGetInt32(out var band) && band >= 1
                ? band
                : throw Fail("Expected a band number of 1 or more.", operand.Pointer);

        private static void RequireCount(Operation operation, int expected)
        {
            if (operation.Operands.Length != expected)
            {
                throw Fail($"Operator '{operation.Name}' expects {expected} operand(s), got {operation.Operands.Length}.", operation.Pointer);
            }
        }
    }
}

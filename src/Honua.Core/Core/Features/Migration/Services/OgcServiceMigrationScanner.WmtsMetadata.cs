// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Numerics;
using System.Xml.Linq;

namespace Honua.Core.Features.Migration.Services;

public sealed partial class OgcServiceMigrationScanner
{
    private enum GridDimensionKind
    {
        Omitted,
        Standard,
        NonStandard
    }

    private enum GridCompatibilityKind
    {
        Unknown,
        Compatible,
        NonStandard
    }

    private sealed class ParsedTileMatrix
    {
        public required string Identifier { get; init; }

        public double? ScaleDenominator { get; init; }

        public int? MatrixWidth { get; init; }

        public int? MatrixHeight { get; init; }

        public int DocumentIndex { get; init; }
    }

    private readonly record struct MatrixDimensionEvaluation
    {
        public GridDimensionKind Kind { get; init; }

        public int? Zoom { get; init; }

        public int? ZoomZeroColumns { get; init; }
    }

    private readonly record struct GridCompatibilityState
    {
        public GridCompatibilityKind Kind { get; init; }

        public int? ZoomZeroColumns { get; init; }

        public GridCompatibilityState Apply(MatrixDimensionEvaluation evaluation)
        {
            if (evaluation.Kind == GridDimensionKind.Omitted)
            {
                return this;
            }

            if (Kind == GridCompatibilityKind.NonStandard ||
                evaluation.Kind == GridDimensionKind.NonStandard ||
                evaluation.ZoomZeroColumns is null)
            {
                return new GridCompatibilityState { Kind = GridCompatibilityKind.NonStandard };
            }

            if (ZoomZeroColumns.HasValue && ZoomZeroColumns.Value != evaluation.ZoomZeroColumns.Value)
            {
                return new GridCompatibilityState { Kind = GridCompatibilityKind.NonStandard };
            }

            return new GridCompatibilityState
            {
                Kind = GridCompatibilityKind.Compatible,
                ZoomZeroColumns = evaluation.ZoomZeroColumns.Value
            };
        }
    }

    private static Dictionary<string, string> BuildWmtsTileMatrixSetMetadata(XElement tileMatrixSet)
    {
        var metadata = BuildOptionalMetadata(
            (OgcWmtsMigrationPlanner.WellKnownScaleSetMetadataKey, ChildValue(tileMatrixSet, "WellKnownScaleSet")),
            (OgcWmtsMigrationPlanner.SupportedCrsMetadataKey, ChildValue(tileMatrixSet, "SupportedCRS")));

        var parsedMatrices = ParseTileMatrices(tileMatrixSet);
        if (parsedMatrices.Count == 0)
        {
            return metadata;
        }

        var ordered = OrderTileMatricesCoarsestFirst(parsedMatrices);
        metadata[OgcWmtsMigrationPlanner.TileMatrixCountMetadataKey] =
            ordered.Count.ToString(CultureInfo.InvariantCulture);

        PopulateTileMatrixIdentifiersAndGrid(metadata, ordered);
        return metadata;
    }

    private static List<ParsedTileMatrix> ParseTileMatrices(XElement tileMatrixSet)
    {
        var matrices = new List<ParsedTileMatrix>();
        var index = 0;
        foreach (var matrix in Elements(tileMatrixSet, "TileMatrix"))
        {
            var identifier = ChildValue(matrix, "Identifier");
            if (string.IsNullOrWhiteSpace(identifier))
            {
                continue;
            }

            matrices.Add(new ParsedTileMatrix
            {
                Identifier = identifier,
                ScaleDenominator = TryParsePositiveDouble(ChildValue(matrix, "ScaleDenominator")),
                MatrixWidth = TryParsePositiveInt(ChildValue(matrix, "MatrixWidth")),
                MatrixHeight = TryParsePositiveInt(ChildValue(matrix, "MatrixHeight")),
                DocumentIndex = index++
            });
        }

        return matrices;
    }

    private static IReadOnlyList<ParsedTileMatrix> OrderTileMatricesCoarsestFirst(IReadOnlyList<ParsedTileMatrix> matrices)
    {
        if (matrices.All(static item => item.ScaleDenominator.HasValue))
        {
            return matrices
                .OrderByDescending(static item => item.ScaleDenominator!.Value)
                .ThenBy(static item => item.DocumentIndex)
                .ToArray();
        }

        if (matrices.All(static item => item.MatrixHeight.HasValue && item.MatrixWidth.HasValue))
        {
            return matrices
                .OrderBy(static item => item.MatrixHeight!.Value)
                .ThenBy(static item => item.MatrixWidth!.Value)
                .ThenBy(static item => item.DocumentIndex)
                .ToArray();
        }

        return matrices;
    }

    private static void PopulateTileMatrixIdentifiersAndGrid(
        Dictionary<string, string> metadata,
        IReadOnlyList<ParsedTileMatrix> ordered)
    {
        var gridState = new GridCompatibilityState { Kind = GridCompatibilityKind.Unknown };

        for (var i = 0; i < ordered.Count; i++)
        {
            var matrix = ordered[i];
            var evaluation = EvaluateMatrixDimensions(matrix);
            gridState = gridState.Apply(evaluation);

            var resolvedZoom = evaluation.Zoom ?? TryExtractTrailingZoomLevel(matrix.Identifier) ?? i;
            var key = string.Create(CultureInfo.InvariantCulture, $"{OgcWmtsMigrationPlanner.TileMatrixIdentifierPrefix}{resolvedZoom}");
            metadata.TryAdd(key, matrix.Identifier);
        }

        if (gridState.Kind == GridCompatibilityKind.Unknown)
        {
            return;
        }

        metadata[OgcWmtsMigrationPlanner.TileMatrixZoomZeroColumnsMetadataKey] =
            gridState.Kind == GridCompatibilityKind.Compatible && gridState.ZoomZeroColumns is 1 or 2
                ? gridState.ZoomZeroColumns.Value.ToString(CultureInfo.InvariantCulture)
                : OgcWmtsMigrationPlanner.NonStandardGridValue;
    }

    private static MatrixDimensionEvaluation EvaluateMatrixDimensions(ParsedTileMatrix matrix)
    {
        if (!matrix.MatrixWidth.HasValue && !matrix.MatrixHeight.HasValue)
        {
            return new MatrixDimensionEvaluation { Kind = GridDimensionKind.Omitted };
        }

        if (!matrix.MatrixWidth.HasValue || !matrix.MatrixHeight.HasValue)
        {
            return new MatrixDimensionEvaluation { Kind = GridDimensionKind.NonStandard };
        }

        var width = matrix.MatrixWidth.Value;
        var height = matrix.MatrixHeight.Value;
        if (!BitOperations.IsPow2(height))
        {
            return new MatrixDimensionEvaluation { Kind = GridDimensionKind.NonStandard };
        }

        var zoom = BitOperations.Log2((uint)height);
        if (width == height)
        {
            return new MatrixDimensionEvaluation { Kind = GridDimensionKind.Standard, Zoom = zoom, ZoomZeroColumns = 1 };
        }

        if (width == checked(height * 2))
        {
            return new MatrixDimensionEvaluation { Kind = GridDimensionKind.Standard, Zoom = zoom, ZoomZeroColumns = 2 };
        }

        return new MatrixDimensionEvaluation { Kind = GridDimensionKind.NonStandard };
    }

    private static int? TryExtractTrailingZoomLevel(string identifier)
    {
        var lastSeparator = identifier.LastIndexOfAny([':', '/']);
        var token = lastSeparator >= 0 ? identifier[(lastSeparator + 1)..] : identifier;
        return int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static double? TryParsePositiveDouble(string? value)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
           double.IsFinite(parsed) &&
           parsed > 0
            ? parsed
            : null;

    private static int? TryParsePositiveInt(string? value)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : null;

    private static bool IsXmlBooleanTrue(string? value)
    {
        var trimmed = value?.Trim();
        return string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "1", StringComparison.Ordinal);
    }
}

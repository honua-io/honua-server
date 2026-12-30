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

    private const double StandardZoomZeroScale256 = 559082264.0287178;
    private const double StandardTileSizePixels = 256.0;
    private const double ScaleRelativeTolerance = 0.01;
    private const double WebMercatorWorldHalfSpanMeters = 20037508.342789244;
    private const double WebMercatorOriginToleranceMeters = 1000.0;
    private const double GeographicOriginToleranceDegrees = 0.01;

    private sealed class ParsedTileMatrix
    {
        public required string Identifier { get; init; }

        public double? ScaleDenominator { get; init; }

        public (double X, double Y)? TopLeftCorner { get; init; }

        public int? TileWidth { get; init; }

        public int? TileHeight { get; init; }

        public int? MatrixWidth { get; init; }

        public int? MatrixHeight { get; init; }

        public int DocumentIndex { get; init; }
    }

    private readonly record struct TileMatrixSetSourceInfo(string? MatrixSetName, string? SupportedCrs);

    private readonly record struct TileMatrixSetGridContext
    {
        public string? MatrixSetName { get; init; }

        public string? SupportedCrs { get; init; }

        public int ZoomZeroColumns { get; init; }

        public bool IsWebMercator { get; init; }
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
        var sourceInfo = new TileMatrixSetSourceInfo(
            ChildValue(tileMatrixSet, "Identifier"),
            ChildValue(tileMatrixSet, "SupportedCRS"));
        var metadata = BuildOptionalMetadata(
            (OgcWmtsMigrationPlanner.WellKnownScaleSetMetadataKey, ChildValue(tileMatrixSet, "WellKnownScaleSet")),
            (OgcWmtsMigrationPlanner.SupportedCrsMetadataKey, sourceInfo.SupportedCrs));

        var parsedMatrices = ParseTileMatrices(tileMatrixSet);
        if (parsedMatrices.Count == 0)
        {
            return metadata;
        }

        var ordered = OrderTileMatricesCoarsestFirst(parsedMatrices);
        metadata[OgcWmtsMigrationPlanner.TileMatrixCountMetadataKey] =
            ordered.Count.ToString(CultureInfo.InvariantCulture);

        PopulateTileMatrixIdentifiersAndGrid(metadata, ordered, sourceInfo);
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
                TopLeftCorner = TryParseTopLeftCorner(ChildValue(matrix, "TopLeftCorner")),
                TileWidth = TryParsePositiveInt(ChildValue(matrix, "TileWidth")),
                TileHeight = TryParsePositiveInt(ChildValue(matrix, "TileHeight")),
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
        IReadOnlyList<ParsedTileMatrix> ordered,
        TileMatrixSetSourceInfo sourceInfo)
    {
        var gridState = new GridCompatibilityState { Kind = GridCompatibilityKind.Unknown };
        var resolvedMatrices = new List<(ParsedTileMatrix Matrix, int Zoom)>(ordered.Count);

        for (var i = 0; i < ordered.Count; i++)
        {
            var matrix = ordered[i];
            var evaluation = EvaluateMatrixDimensions(matrix);
            gridState = gridState.Apply(evaluation);

            var resolvedZoom = evaluation.Zoom ?? TryExtractTrailingZoomLevel(matrix.Identifier) ?? i;
            resolvedMatrices.Add((matrix, resolvedZoom));
            var key = string.Create(CultureInfo.InvariantCulture, $"{OgcWmtsMigrationPlanner.TileMatrixIdentifierPrefix}{resolvedZoom}");
            metadata.TryAdd(key, matrix.Identifier);
        }

        if (gridState.Kind == GridCompatibilityKind.Unknown)
        {
            return;
        }

        var isCompatible = gridState.Kind == GridCompatibilityKind.Compatible && gridState.ZoomZeroColumns is 1 or 2;
        metadata[OgcWmtsMigrationPlanner.TileMatrixZoomZeroColumnsMetadataKey] = isCompatible
            ? gridState.ZoomZeroColumns!.Value.ToString(CultureInfo.InvariantCulture)
            : OgcWmtsMigrationPlanner.NonStandardGridValue;

        if (isCompatible)
        {
            metadata[OgcWmtsMigrationPlanner.TileMatrixStandardOriginAndScaleMetadataKey] =
                MatchesStandardOriginAndScale(sourceInfo, gridState.ZoomZeroColumns!.Value, resolvedMatrices) ? "true" : "false";
        }
    }

    private static bool MatchesStandardOriginAndScale(
        TileMatrixSetSourceInfo sourceInfo,
        int zoomZeroColumns,
        IReadOnlyList<(ParsedTileMatrix Matrix, int Zoom)> resolvedMatrices)
    {
        if (resolvedMatrices.Count == 0)
        {
            return false;
        }

        var isWebMercator = zoomZeroColumns == 1 &&
            (OgcWmtsMigrationPlanner.IsWebMercatorToken(sourceInfo.SupportedCrs) ||
             OgcWmtsMigrationPlanner.IsWebMercatorToken(sourceInfo.MatrixSetName));
        var isGeographic = !isWebMercator &&
            (OgcWmtsMigrationPlanner.IsGeographicWgs84Token(sourceInfo.SupportedCrs) ||
             OgcWmtsMigrationPlanner.IsGeographicWgs84Token(sourceInfo.MatrixSetName));
        if (!isWebMercator && !isGeographic)
        {
            return false;
        }

        var context = new TileMatrixSetGridContext
        {
            MatrixSetName = sourceInfo.MatrixSetName,
            SupportedCrs = sourceInfo.SupportedCrs,
            ZoomZeroColumns = zoomZeroColumns,
            IsWebMercator = isWebMercator
        };
        foreach (var (matrix, zoom) in resolvedMatrices)
        {
            if (!MatchesMatrixScaleAndOrigin(context, matrix, zoom))
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesMatrixScaleAndOrigin(
        TileMatrixSetGridContext context,
        ParsedTileMatrix matrix,
        int zoom)
    {
        if (zoom < 0 ||
            matrix.ScaleDenominator is not { } scale ||
            matrix.TopLeftCorner is not { } corner ||
            matrix.TileWidth is not { } tileWidth ||
            matrix.TileHeight is not { } tileHeight ||
            tileWidth != tileHeight)
        {
            return false;
        }

        var expectedScale = (StandardZoomZeroScale256 * StandardTileSizePixels)
            / (context.ZoomZeroColumns * tileWidth * Math.Pow(2.0, zoom));
        if (!double.IsFinite(expectedScale) || expectedScale <= 0)
        {
            return false;
        }

        if (Math.Abs(scale - expectedScale) / expectedScale > ScaleRelativeTolerance)
        {
            return false;
        }

        return context.IsWebMercator
            ? MatchesWebMercatorOrigin(corner)
            : MatchesGeographicOrigin(context, corner);
    }

    private static bool MatchesWebMercatorOrigin((double X, double Y) corner)
        => Math.Abs(corner.X + WebMercatorWorldHalfSpanMeters) <= WebMercatorOriginToleranceMeters &&
           Math.Abs(corner.Y - WebMercatorWorldHalfSpanMeters) <= WebMercatorOriginToleranceMeters;

    private static bool MatchesGeographicOrigin(TileMatrixSetGridContext context, (double X, double Y) corner)
    {
        if (Math.Abs(corner.X + 180.0) <= GeographicOriginToleranceDegrees &&
            MatchesGeographicTopLatitude(corner.Y, context.ZoomZeroColumns))
        {
            return true;
        }

        var isStrictCrs84 = context.SupportedCrs?.Contains("CRS84", StringComparison.OrdinalIgnoreCase) == true;
        return !isStrictCrs84 &&
               Math.Abs(corner.Y + 180.0) <= GeographicOriginToleranceDegrees &&
               MatchesGeographicTopLatitude(corner.X, context.ZoomZeroColumns);
    }

    private static bool MatchesGeographicTopLatitude(double latitude, int zoomZeroColumns)
        => zoomZeroColumns == 1
            ? Math.Abs(latitude - 180.0) <= GeographicOriginToleranceDegrees ||
              Math.Abs(latitude - 90.0) <= GeographicOriginToleranceDegrees
            : Math.Abs(latitude - 90.0) <= GeographicOriginToleranceDegrees;

    private static (double X, double Y)? TryParseTopLeftCorner(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return null;
        }

        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
            !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ||
            !double.IsFinite(x) ||
            !double.IsFinite(y))
        {
            return null;
        }

        return (x, y);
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

        if ((long)width == (long)height * 2L)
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

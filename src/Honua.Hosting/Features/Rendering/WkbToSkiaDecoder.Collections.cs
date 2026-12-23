// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using SkiaSharp;

namespace Honua.Infrastructure.Rendering;

internal ref partial struct WkbToSkiaDecoder
{
    private WkbToSkiaConverter.GeometryConversionResult ReadMultiLineString(int depth)
    {
        var combinedPath = new SKPath();
        try
        {
            AppendMultiLineStringChildren(combinedPath, depth);
            return new WkbToSkiaConverter.GeometryConversionResult { Path = combinedPath };
        }
        catch
        {
            combinedPath.Dispose();
            throw;
        }
    }

    private void AppendMultiLineStringChildren(SKPath combinedPath, int depth)
    {
        var numGeometries = ReadElementCount();
        for (var i = 0; i < numGeometries; i++)
        {
            EnsureDepth(depth + 1);
            var header = ReadGeometryHeader();
            if (header.GeometryType == WkbLineString)
            {
                AppendLineStringToPath(combinedPath, header.Dimensions);
                continue;
            }

            var result = ReadGeometryBody(header, depth + 1);
            using var resultPath = result.Path;
            if (resultPath != null)
            {
                combinedPath.AddPath(resultPath);
            }
        }
    }

    private WkbToSkiaConverter.GeometryConversionResult ReadMultiPolygon(int depth)
    {
        var combinedPath = new SKPath { FillType = SKPathFillType.EvenOdd };
        try
        {
            AppendMultiPolygonChildren(combinedPath, depth);
            return new WkbToSkiaConverter.GeometryConversionResult { Path = combinedPath, IsPolygon = true };
        }
        catch
        {
            combinedPath.Dispose();
            throw;
        }
    }

    private void AppendMultiPolygonChildren(SKPath combinedPath, int depth)
    {
        var numGeometries = ReadElementCount();
        for (var i = 0; i < numGeometries; i++)
        {
            EnsureDepth(depth + 1);
            var header = ReadGeometryHeader();
            if (header.GeometryType == WkbPolygon)
            {
                AppendPolygonToPath(combinedPath, header.Dimensions);
                continue;
            }

            var result = ReadGeometryBody(header, depth + 1);
            using var resultPath = result.Path;
            if (resultPath != null)
            {
                combinedPath.AddPath(resultPath);
            }
        }
    }

    private WkbToSkiaConverter.GeometryConversionResult ReadGeometryCollection(int depth)
    {
        var numGeometries = ReadElementCount();
        SKPath? combinedPath = new SKPath { FillType = SKPathFillType.EvenOdd };
        try
        {
            var state = new CollectionAccumulator(combinedPath);
            for (var i = 0; i < numGeometries; i++)
            {
                EnsureDepth(depth + 1);
                AppendCollectionChild(state, depth);
            }

            if (combinedPath.PointCount == 0)
            {
                combinedPath.Dispose();
                combinedPath = null;
            }

            return new WkbToSkiaConverter.GeometryConversionResult
            {
                Path = combinedPath,
                Points = state.Points.Count > 0 ? [.. state.Points] : null,
                IsPoint = state.IsPoint && state.Points.Count > 0,
                IsPolygon = state.IsPolygon
            };
        }
        catch
        {
            combinedPath?.Dispose();
            throw;
        }
    }

    private void AppendCollectionChild(CollectionAccumulator state, int depth)
    {
        var header = ReadGeometryHeader();
        switch (header.GeometryType)
        {
            case WkbPoint:
                var (x, y) = _reader.ReadCoordinate();
                SkipExtraDimensions(header.Dimensions);
                state.Points.Add(_transform(x, y));
                return;
            case WkbLineString:
                AppendLineStringChild(state, header);
                return;
            case WkbPolygon:
                AppendPolygonChild(state, header);
                return;
            case WkbMultiPoint:
                AppendMultiPointToList(state.Points, ReadElementCount(), depth + 1);
                return;
            case WkbMultiLineString:
                AppendMultiLineStringChild(state, depth + 1);
                return;
            case WkbMultiPolygon:
                AppendMultiPolygonChild(state, depth + 1);
                return;
            default:
                MergeFallbackChild(state, header, depth + 1);
                return;
        }
    }

    private void AppendLineStringChild(CollectionAccumulator state, WkbGeometryHeader header)
    {
        var pointsBefore = state.CombinedPath.PointCount;
        AppendLineStringToPath(state.CombinedPath, header.Dimensions);
        if (state.CombinedPath.PointCount > pointsBefore)
        {
            state.IsPoint = false;
        }
    }

    private void AppendPolygonChild(CollectionAccumulator state, WkbGeometryHeader header)
    {
        var pointsBefore = state.CombinedPath.PointCount;
        if (AppendPolygonToPath(state.CombinedPath, header.Dimensions)
            && state.CombinedPath.PointCount > pointsBefore)
        {
            state.IsPolygon = true;
            state.IsPoint = false;
        }
    }

    private void AppendMultiLineStringChild(CollectionAccumulator state, int depth)
    {
        var pointsBefore = state.CombinedPath.PointCount;
        AppendMultiLineStringChildren(state.CombinedPath, depth);
        if (state.CombinedPath.PointCount > pointsBefore)
        {
            state.IsPoint = false;
        }
    }

    private void AppendMultiPolygonChild(CollectionAccumulator state, int depth)
    {
        var pointsBefore = state.CombinedPath.PointCount;
        AppendMultiPolygonChildren(state.CombinedPath, depth);
        if (state.CombinedPath.PointCount > pointsBefore)
        {
            state.IsPolygon = true;
            state.IsPoint = false;
        }
    }

    private void MergeFallbackChild(CollectionAccumulator state, WkbGeometryHeader header, int depth)
    {
        var result = ReadGeometryBody(header, depth);
        using var resultPath = result.Path;
        if (resultPath is { PointCount: > 0 })
        {
            state.CombinedPath.AddPath(resultPath);
            state.IsPoint = false;
        }

        if (result.Points is { Length: > 0 })
        {
            state.Points.AddRange(result.Points);
            if (!result.IsPoint)
            {
                state.IsPoint = false;
            }
        }

        if (result.IsPolygon && resultPath is { PointCount: > 0 })
        {
            state.IsPolygon = true;
        }
    }

    private sealed class CollectionAccumulator(SKPath combinedPath)
    {
        public SKPath CombinedPath { get; } = combinedPath;

        public List<SKPoint> Points { get; } = [];

        public bool IsPolygon { get; set; }

        public bool IsPoint { get; set; } = true;
    }
}

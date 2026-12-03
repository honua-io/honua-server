// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using SkiaSharp;

namespace Honua.Infrastructure.Rendering;

internal enum MarkerShape
{
    DefaultMarker = 0,
    Square,
    Triangle,
    Star,
    Cross,
    X
}

internal sealed record ResolvedIconMarker
{
    public required MarkerShape Shape { get; init; }

    public required float Size { get; init; }

    public required SKColor Color { get; init; }

    public float Rotation { get; init; }
}

// The well-known SLD marks are plain shapes, so server-rendered maps draw them without a sprite sheet.
internal static class SymbolMarkerShapes
{
    public const string WellKnownMarkPrefix = "honua-mark-";
    public const float WellKnownMarkBaseSize = 16f;
    public const float DefaultMarkerSize = 10f;

    private const float CrossArmRatio = 0.25f;
    private const float StarInnerRatio = 0.4f;
    private const int StarPoints = 5;

    public static MarkerShape Parse(string? iconImage)
    {
        if (iconImage is null || !iconImage.StartsWith(WellKnownMarkPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return MarkerShape.DefaultMarker;
        }

        return iconImage[WellKnownMarkPrefix.Length..].ToLowerInvariant() switch
        {
            "square" => MarkerShape.Square,
            "triangle" => MarkerShape.Triangle,
            "star" => MarkerShape.Star,
            "cross" => MarkerShape.Cross,
            "x" => MarkerShape.X,
            _ => MarkerShape.DefaultMarker
        };
    }

    public static void Draw(SKCanvas canvas, IReadOnlyList<SKPoint> points, ResolvedIconMarker marker)
    {
        if (marker.Size <= 0)
        {
            return;
        }

        using var path = BuildPath(marker.Shape, marker.Size / 2f);
        using var paint = new SKPaint { Style = SKPaintStyle.Fill, Color = marker.Color, IsAntialias = true };
        foreach (var point in points)
        {
            var saved = canvas.Save();
            canvas.Translate(point.X, point.Y);
            canvas.RotateDegrees(marker.Rotation);
            canvas.DrawPath(path, paint);
            canvas.RestoreToCount(saved);
        }
    }

    private static SKPath BuildPath(MarkerShape shape, float radius)
    {
        var path = new SKPath();
        switch (shape)
        {
            case MarkerShape.Square:
                path.AddRect(new SKRect(-radius, -radius, radius, radius));
                break;
            case MarkerShape.Triangle:
                path.AddPoly([new SKPoint(0, -radius), new SKPoint(radius, radius), new SKPoint(-radius, radius)]);
                break;
            case MarkerShape.Star:
                path.AddPoly(StarVertices(radius));
                break;
            case MarkerShape.Cross:
                AddCross(path, radius);
                break;
            case MarkerShape.X:
                AddCross(path, radius);
                path.Transform(SKMatrix.CreateRotationDegrees(45));
                break;
            default:
                path.AddCircle(0, 0, radius);
                break;
        }

        return path;
    }

    private static void AddCross(SKPath path, float radius)
    {
        var arm = radius * CrossArmRatio;
        path.AddRect(new SKRect(-radius, -arm, radius, arm));
        path.AddRect(new SKRect(-arm, -radius, arm, radius));
    }

    private static SKPoint[] StarVertices(float radius)
    {
        var vertices = new SKPoint[StarPoints * 2];
        for (var i = 0; i < vertices.Length; i++)
        {
            var vertexRadius = i % 2 == 0 ? radius : radius * StarInnerRatio;
            var angle = (Math.PI * i / StarPoints) - (Math.PI / 2);
            vertices[i] = new SKPoint((float)(vertexRadius * Math.Cos(angle)), (float)(vertexRadius * Math.Sin(angle)));
        }

        return vertices;
    }
}

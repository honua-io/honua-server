// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Features.Styling;

// GeoServices drawingInfo specifies marker sizes, line/outline widths, and font/halo sizes in points (pt),
// whereas MapLibre style properties use pixels (px) at 96 dpi (96 / 72 = 4 / 3).
internal static class StyleUnitConversions
{
    public const double PixelsPerPoint = 96d / 72d;
    public const double PointsPerPixel = 72d / 96d;

    public static double PointsToPixels(double points) => points * PixelsPerPoint;

    public static double PixelsToPoints(double pixels) => pixels * PointsPerPixel;
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;

namespace Honua.Core.Features.Raster.Rendering;

public static class RasterBandArithmeticExpression
{
    private const double SaviSoilFactor = 0.5;
    private const double SaviScaleFactor = 1.5;

    public static RasterExpression ToRasterExpression(this RasterBandArithmetic arithmetic)
    {
        if (arithmetic.InfraredBand < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(arithmetic), arithmetic.InfraredBand, "InfraredBand must be at least 1.");
        }

        if (arithmetic.VisibleBand < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(arithmetic), arithmetic.VisibleBand, "VisibleBand must be at least 1.");
        }

        var first = new RasterBandNode(arithmetic.InfraredBand);
        var second = new RasterBandNode(arithmetic.VisibleBand);
        var diff = new RasterBinaryNode("-", first, second);
        var sum = new RasterBinaryNode("+", first, second);

        RasterExpressionNode root = arithmetic.Method switch
        {
            RasterBandArithmeticMethod.Ndvi or RasterBandArithmeticMethod.Ndwi => new RasterBinaryNode("/", diff, sum),
            RasterBandArithmeticMethod.Savi => new RasterBinaryNode(
                "/",
                new RasterBinaryNode("*", diff, new RasterLiteralNode(SaviScaleFactor)),
                new RasterBinaryNode("+", sum, new RasterLiteralNode(SaviSoilFactor))),
            _ => throw new ArgumentOutOfRangeException(nameof(arithmetic), arithmetic.Method, "Unsupported band arithmetic method."),
        };

        return new RasterExpression([root]);
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Rasters.Warp;

namespace Honua.Core.Features.Raster.Rendering;

// The source bands a block holds, when it holds only some of them.
public readonly record struct RasterBandSelection(IReadOnlyList<int>? BandNumbers)
{
    public int IndexOf(int band)
    {
        if (BandNumbers is null)
        {
            return band - 1;
        }

        for (var i = 0; i < BandNumbers.Count; i++)
        {
            if (BandNumbers[i] == band)
            {
                return i;
            }
        }

        throw new ArgumentOutOfRangeException(nameof(band), band, "The block does not hold this band.");
    }
}

internal sealed class RasterOutputPlanes
{
    public required double[][] Bands { get; init; }

    public required bool[] IsVisible { get; init; }

    public required bool IsSinglePrecision { get; init; }

    // 0.1 written by a user and 0.1 stored in single precision are different doubles.
    public double AtSamplePrecision(double value) => IsSinglePrecision ? (float)value : value;
}

// Selects bands or evaluates the expression, and marks the pixels that have a value.
internal static class RasterBandEvaluator
{
    private const int CancellationCheckMask = 63;

    public static RasterOutputPlanes Evaluate(RasterRenderInput input, CancellationToken cancellationToken = default)
        => input.Spec.Expression is not null
            ? EvaluateExpression(input, cancellationToken)
            : SelectBands(input, cancellationToken);

    private static RasterOutputPlanes SelectBands(RasterRenderInput input, CancellationToken cancellationToken)
    {
        var (block, spec, held) = input;
        var selected = spec.Bands is { Count: > 0 } bands
            ? bands.Select(band => block.Bands[held.IndexOf(band)]).ToArray()
            : block.Bands.ToArray();
        var visible = new bool[block.Mask.Length];
        for (var pixel = 0; pixel < visible.Length; pixel++)
        {
            if ((pixel & CancellationCheckMask) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            visible[pixel] = block.Mask[pixel] != 0 && HasDrawableValue(selected, pixel, block.NoData);
        }

        return new RasterOutputPlanes { Bands = selected, IsVisible = visible, IsSinglePrecision = block.SourceSampleType == RasterSampleType.Floating32 };
    }

    // A pixel is hidden when every selected band holds the nodata value or any of them is not a number.
    private static bool HasDrawableValue(double[][] bands, int pixel, double? noData)
    {
        var hasData = false;
        foreach (var band in bands)
        {
            if (!double.IsFinite(band[pixel]))
            {
                return false;
            }

            hasData |= noData is not { } code || !CogNoData.Matches(band[pixel], code);
        }

        return hasData;
    }

    // A pixel has a result only where every band the expression names has a value.
    private static RasterOutputPlanes EvaluateExpression(RasterRenderInput input, CancellationToken cancellationToken)
    {
        var (block, spec, held) = input;
        var pixelCount = block.Mask.Length;
        var expression = spec.Expression!;
        var operands = RasterRenderRules.ReferencedBands(spec)!.Select(band => block.Bands[held.IndexOf(band)]).ToArray();
        var outputs = expression.Outputs.Select(_ => new double[pixelCount]).ToArray();
        var visible = new bool[pixelCount];
        var pixel = 0;
        Predicate<double[]> hasValue = HasValue;
        Func<string?, int, double> readOperand = ReadOperand;
        for (; pixel < pixelCount; pixel++)
        {
            if ((pixel & CancellationCheckMask) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            visible[pixel] = block.Mask[pixel] != 0 && Array.TrueForAll(operands, hasValue);
            for (var output = 0; output < outputs.Length && visible[pixel]; output++)
            {
                var value = (float)RasterExpressionEvaluator.EvaluateNode(expression.Outputs[output], readOperand);
                outputs[output][pixel] = value;
                visible[pixel] = float.IsFinite(value);
            }
        }

        return new RasterOutputPlanes { Bands = outputs, IsVisible = visible, IsSinglePrecision = true };

        double ReadOperand(string? asset, int band) => block.Bands[held.IndexOf(band)][pixel];

        bool HasValue(double[] band)
            => double.IsFinite(band[pixel]) && (block.NoData is not { } code || !CogNoData.Matches(band[pixel], code));
    }
}

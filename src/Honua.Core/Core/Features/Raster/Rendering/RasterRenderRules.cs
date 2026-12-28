// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Rasters.Warp;

namespace Honua.Core.Features.Raster.Rendering;

public readonly record struct RasterSourceBands(int Count, RasterSampleType SampleType);

// Refuses render parameters that cannot produce an image tile, before any source pixel is read.
public static class RasterRenderRules
{
    // Problems that do not depend on the source.
    public static RasterRenderError? Validate(RasterRenderSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (spec.IsDefault)
        {
            return null;
        }

        return FindUnsupportedOption(spec)
            ?? FindUndrawableExpression(spec)
            ?? (OutputBandCount(spec) is { } outputs ? ValidateOutputBands(spec, outputs) : null)
            ?? (spec.Expression is not null && !HasDisplayRange(spec) ? RescaleRequired("Expression output") : null);
    }

    public static RasterRenderError? Validate(RasterRenderSpec spec, RasterSourceBands source)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (spec.IsDefault)
        {
            return null;
        }

        if (ReferencedBands(spec) is { } bands && bands.Any(band => band > source.Count))
        {
            return new RasterRenderError(
                RasterRenderErrorCodes.InvalidParameter,
                $"Band {bands.First(band => band > source.Count)} does not exist; the raster has {source.Count} band(s).")
            {
                Parameters = [spec.Expression is not null ? "expression" : "bands"],
            };
        }

        return Validate(spec)
            ?? ValidateOutputBands(spec, OutputBandCount(spec) ?? source.Count)
            ?? (source.SampleType != RasterSampleType.Unsigned8 && !HasDisplayRange(spec) ? RescaleRequired($"{source.SampleType} output") : null);
    }

    // The 1-based source bands a render reads, or null when it draws every band.
    public static IReadOnlyList<int>? ReferencedBands(RasterRenderSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return spec.Expression is { } expression
            ? expression.EnumerateNodes().OfType<RasterBandNode>().Select(static node => node.Band).Distinct().Order().ToArray()
            : spec.Bands is { Count: > 0 } bands ? bands.Distinct().Order().ToArray() : null;
    }

    // An inline colormap is keyed by sample values, so it draws any sample type without a rescale.
    private static bool HasDisplayRange(RasterRenderSpec spec)
        => spec.Rescale is { Count: > 0 } || spec.Colormap is not null || spec.ColormapIntervals is not null;

    private static int? OutputBandCount(RasterRenderSpec spec)
        => spec.Expression?.Outputs.Count ?? (spec.Bands is { Count: > 0 } bands ? bands.Count : null);

    private static RasterRenderError? ValidateOutputBands(RasterRenderSpec spec, int outputs)
    {
        var hasColormap = spec.ColormapName is not null || spec.Colormap is not null || spec.ColormapIntervals is not null;
        var parameter = spec.Expression is not null ? "expression" : "bands";
        if (hasColormap && outputs != 1)
        {
            return new RasterRenderError(
                RasterRenderErrorCodes.BandCountUnsupported,
                $"A colormap draws one output band; this request produces {outputs}. Select one with 'bands' or 'expression'.")
            {
                Parameters = [parameter],
            };
        }

        return outputs is 1 or 3 or 4
            ? null
            : new RasterRenderError(
                RasterRenderErrorCodes.BandCountUnsupported,
                $"An image tile needs 1, 3 or 4 output bands; this request produces {outputs}. Select them with 'bands' or 'expression'.")
            {
                Parameters = [parameter],
            };
    }

    private static RasterRenderError RescaleRequired(string output)
        => new(RasterRenderErrorCodes.RescaleRequired, $"{output} is not 8-bit; add 'rescale=min,max' to map it to colours.")
        {
            Parameters = ["rescale"],
        };

    private static RasterRenderError? FindUnsupportedOption(RasterRenderSpec spec)
    {
        var parameter = spec.Algorithm is not null ? "algorithm" : spec.AlgorithmParams is not null ? "algorithmParams" : null;
        return parameter is null
            ? null
            : new RasterRenderError(RasterRenderErrorCodes.UnsupportedParameter, $"Parameter '{parameter}' is not supported.")
            {
                Parameters = [parameter],
            };
    }

    private static RasterRenderError? FindUndrawableExpression(RasterRenderSpec spec)
    {
        if (spec.Expression?.EnumerateNodes().ToArray() is not { } nodes)
        {
            return null;
        }

        if (nodes.OfType<RasterAssetBandNode>().FirstOrDefault() is { } asset)
        {
            return new RasterRenderError(
                RasterRenderErrorCodes.ExpressionInvalid,
                $"'{asset.Asset}_b{asset.Band}' names an asset, but this route draws a single raster; use 'b{asset.Band}'.")
            {
                Parameters = ["expression"],
            };
        }

        return nodes.OfType<RasterBandNode>().Any()
            ? null
            : new RasterRenderError(RasterRenderErrorCodes.ExpressionInvalid, "The expression names no band; use at least one, such as 'b1'.")
            {
                Parameters = ["expression"],
            };
    }
}

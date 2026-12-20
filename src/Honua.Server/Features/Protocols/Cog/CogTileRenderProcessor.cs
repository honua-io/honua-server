// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;

namespace Honua.Server.Features.Protocols.Cog;

internal static class CogTileRenderProcessor
{
    private static readonly HashSet<string> NonRenderQueryKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "async",
    };

    public static RasterRenderSpecBindResult BindQuery(IQueryCollection query)
    {
        if (query.ContainsKey("format"))
        {
            return RasterRenderSpecBindResult.Fail(
                "unsupported_parameter",
                "Parameter 'format' is not supported on this endpoint; specify the format in the route extension.");
        }

        var filtered = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query)
        {
            if (NonRenderQueryKeys.Contains(pair.Key))
            {
                continue;
            }

            var values = new string[pair.Value.Count];
            for (var i = 0; i < pair.Value.Count; i++)
            {
                values[i] = pair.Value[i] ?? string.Empty;
            }

            filtered[pair.Key] = values;
        }

        var bound = RasterRenderSpecQueryBinder.TryBind(filtered);
        return bound.IsSuccess && bound.Spec is { IsDefault: false } spec
            ? ValidateCogSupportedSpec(bound, spec)
            : bound;
    }

    public static RasterSampleRenderResult? Apply(
        CogMetadata metadata,
        byte[] samples,
        RasterRenderSpec spec)
        => RasterSampleRenderPipeline.Apply(metadata, samples, spec);

    private static RasterRenderSpecBindResult ValidateCogSupportedSpec(
        RasterRenderSpecBindResult bound,
        RasterRenderSpec spec)
    {
        if (FindUnsupportedOption(spec) is { } unsupported)
        {
            return RasterRenderSpecBindResult.Fail(
                "unsupported_parameter",
                $"Parameter '{unsupported}' is not supported by COG tile rendering.");
        }

        var outputBandCount = spec.Expression?.Outputs.Count ?? spec.Bands?.Count;
        if (outputBandCount is { } count && count is not (1 or 3))
        {
            return RasterRenderSpecBindResult.Fail(
                "unsupported_parameter",
                $"COG tile rendering supports 1 or 3 output bands; requested {count}.");
        }

        return bound;
    }

    private static string? FindUnsupportedOption(RasterRenderSpec spec)
    {
        if (spec.ColormapName is not null)
        {
            return "colormap_name";
        }

        if (spec.Colormap is not null || spec.ColormapIntervals is not null)
        {
            return "colormap";
        }

        if (spec.Algorithm is not null)
        {
            return "algorithm";
        }

        if (spec.AlgorithmParams is not null)
        {
            return "algorithm_params";
        }

        if (spec.NoData is not null)
        {
            return "nodata";
        }

        if (spec.Resampling != RasterResampling.Nearest)
        {
            return "resampling";
        }

        return spec.ReturnMask ? null : "return_mask";
    }
}

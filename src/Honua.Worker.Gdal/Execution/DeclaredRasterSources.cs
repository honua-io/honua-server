// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Geoprocessing.Raster;

namespace Honua.Worker.Gdal.Execution;

// The raster sources a job names, with the grids the submitter declared for them.
internal sealed class DeclaredRasterSources
{
    private readonly IReadOnlyList<RasterSourceDescriptor> _sources;

    private DeclaredRasterSources(IReadOnlyList<RasterSourceDescriptor> sources) => _sources = sources;

    public IReadOnlyList<RasterInputResidency> Residencies
        => _sources.Count == 0 ? [RasterInputResidency.Unknown] : [.. _sources.Select(ResidencyOf).Distinct()];

    public static DeclaredRasterSources Read(IReadOnlyDictionary<string, string> parameters)
    {
        var sources = new List<RasterSourceDescriptor>();
        foreach (var (key, value) in parameters)
        {
            if (!key.StartsWith(GdalWorkerParameterKeys.StepRasterSourcePrefix, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                sources.Add(RasterSourceJson.Deserialize(value));
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
            {
                // The executor's input reader reports an invalid descriptor.
            }
        }

        return new DeclaredRasterSources(sources);
    }

    // The opened inputs stand in when a source declares no grid.
    public RasterExecutionEstimateSummary Estimate(
        IReadOnlyCollection<GdalRasterDimensionGuard.RasterDimensions> openedInputs)
    {
        var declaredGrids = _sources.Select(DeclaredGridOf).OfType<GdalRasterDimensionGuard.RasterDimensions>().ToList();
        var declared = declaredGrids.Count == _sources.Count ? RasterInputTotals.Of(declaredGrids) : null;
        var totals = declared ?? RasterInputTotals.Of(openedInputs);
        var stagedBytes = _sources.OfType<StagedArtifactRasterSourceDescriptor>().Select(source => source.Content?.SizeBytes ?? 0);
        return new RasterExecutionEstimateSummary
        {
            SourceCount = _sources.Count > 0 ? _sources.Count : openedInputs.Count,
            BandCount = totals?.Bands,
            InputCells = totals?.Cells,
            DecodedBytes = totals?.DecodedBytes,
            ExpectedScratchBytes = totals is null ? null : RasterMagnitude.Sum([.. stagedBytes, totals.DecodedBytes]),
            UsesMeasuredInput = declared is null && totals is not null,
        };
    }

    private static GdalRasterDimensionGuard.RasterDimensions? DeclaredGridOf(RasterSourceDescriptor source)
    {
        var declared = source switch
        {
            StagedArtifactRasterSourceDescriptor staged => staged.DeclaredDimensions,
            ObjectStoreCogRasterSourceDescriptor cog => cog.DeclaredDimensions,
            _ => null,
        };
        return declared is { Width: > 0, Height: > 0, BandCount: > 0, BitsPerSample: > 0 }
            ? new(declared.Width, declared.Height, declared.BandCount, declared.BitsPerSample)
            : null;
    }

    private static RasterInputResidency ResidencyOf(RasterSourceDescriptor source) => source switch
    {
        StagedArtifactRasterSourceDescriptor => RasterInputResidency.StagedArtifact,
        ObjectStoreCogRasterSourceDescriptor or ObjectStoreZarrRasterSourceDescriptor => RasterInputResidency.ObjectStore,
        InlineRasterSourceDescriptor => RasterInputResidency.Inline,
        PostgisRasterSourceDescriptor => RasterInputResidency.External,
        _ => RasterInputResidency.Unknown,
    };
}

internal sealed record RasterInputTotals(long Bands, long Cells, long DecodedBytes)
{
    public static RasterInputTotals? Of(IReadOnlyCollection<GdalRasterDimensionGuard.RasterDimensions> grids)
        => grids.Count == 0
            ? null
            : new RasterInputTotals(
                RasterMagnitude.Sum(grids.Select(grid => (long)grid.Bands)),
                RasterMagnitude.Sum(grids.Select(grid => RasterMagnitude.Product(grid.Width, grid.Height))),
                RasterMagnitude.Sum(grids.Select(grid =>
                    RasterMagnitude.Product(grid.Width, grid.Height, grid.Bands, ((long)grid.BitsPerSample + 7) / 8))));
}

// A declared grid is untrusted, so its totals stop at the largest representable value.
internal static class RasterMagnitude
{
    public static long Product(params ReadOnlySpan<long> factors)
    {
        Int128 product = 1;
        foreach (var factor in factors)
        {
            product = Clamp(product * factor);
        }

        return (long)product;
    }

    public static long Sum(IEnumerable<long> values)
        => (long)values.Aggregate(Int128.Zero, (total, value) => Clamp(total + value));

    private static Int128 Clamp(Int128 value) => Int128.Min(value, long.MaxValue);
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

internal sealed class OverlayClipExecutor(
    IOptionsMonitor<GeoprocessingExecutorOptions> options,
    CrsMeasurementFrame? measurementFrame = null)
    : FeatureCollectionTransformExecutor(options)
{
    internal const string HandledProcessId = "overlay.clip";

    private readonly CrsMeasurementFrame _measurementFrame = measurementFrame ?? new CrsMeasurementFrame();

    protected override string ProcessId => HandledProcessId;

    protected override async Task<List<IFeature>> ApplyAsync(
        FeatureCollection source,
        StepInputReader inputs,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        var opts = _options.CurrentValue;
        var clipLayer = await OverlayExecutorSupport.ReadLayerAsync(
            inputs, "clip", opts.MaxArtifactBytes, opts.OutputRootDirectory, context, cancellationToken).ConfigureAwait(false);
        await OverlayExecutorSupport.AlignToInputSridAsync(clipLayer, (source, _measurementFrame), cancellationToken).ConfigureAwait(false);
        var clipGeometry = OverlayExecutorSupport.UnionGeometry(clipLayer);

        var output = new List<IFeature>(source.Count);
        if (clipGeometry is null)
        {
            return output; // Nothing to clip against — empty result.
        }

        foreach (var feature in source)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var geometry = feature.Geometry;
            if (geometry is null || geometry.IsEmpty || !geometry.Intersects(clipGeometry))
            {
                continue;
            }

            var clipped = OverlayExecutorSupport.OverlayIntersection(geometry, clipGeometry);
            if (clipped is null)
            {
                continue;
            }

            output.Add(new Feature(clipped, OverlayExecutorSupport.CopyAttributes(feature)));
        }

        return output;
    }
}

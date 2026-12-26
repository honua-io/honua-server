// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

internal sealed class ProximityNearExecutor(
    IOptionsMonitor<GeoprocessingExecutorOptions> options,
    CrsMeasurementFrame? measurementFrame = null)
    : FeatureCollectionTransformExecutor(options)
{
    internal const string HandledProcessId = "proximity.near";

    private readonly CrsMeasurementFrame _measurementFrame = measurementFrame ?? new CrsMeasurementFrame();

    protected override string ProcessId => HandledProcessId;

    protected override async Task<List<IFeature>> ApplyAsync(
        FeatureCollection source,
        StepInputReader inputs,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        var opts = _options.CurrentValue;
        var nearLayer = await OverlayExecutorSupport.ReadLayerAsync(
            inputs, "near", opts.MaxArtifactBytes, opts.OutputRootDirectory, context, cancellationToken).ConfigureAwait(false);
        await OverlayExecutorSupport.AlignToInputSridAsync(nearLayer, (source, _measurementFrame), cancellationToken).ConfigureAwait(false);
        var nearSearch = await ProximityNearSupport.NearSearch.CreateAsync(
            new ProximityNearSupport.NearSearchRequest
            {
                NearLayer = nearLayer,
                Inputs = inputs,
                MeasurementFrame = _measurementFrame,
            },
            cancellationToken).ConfigureAwait(false);

        var output = new List<IFeature>(source.Count);
        foreach (var feature in source)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = nearSearch.FindNearest(feature.Geometry, cancellationToken);

            var attributes = OverlayExecutorSupport.CopyAttributes(feature);
            OverlayExecutorSupport.Upsert(attributes, "NEAR_FID", result.NearFid);
            OverlayExecutorSupport.Upsert(
                attributes,
                "NEAR_DIST",
                result.Found ? result.NearDist : (double)ProximityNearSupport.NoNeighbourFid);
            output.Add(new Feature(feature.Geometry, attributes));
        }

        return output;
    }
}

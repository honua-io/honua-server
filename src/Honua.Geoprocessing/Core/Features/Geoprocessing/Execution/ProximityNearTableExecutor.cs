// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

internal sealed class ProximityNearTableExecutor(
    IOptionsMonitor<GeoprocessingExecutorOptions> options,
    CrsMeasurementFrame? measurementFrame = null)
    : FeatureCollectionTransformExecutor(options)
{
    internal const string HandledProcessId = "proximity.near-table";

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
        var inputIdField = inputs.GetOrDefault("inputIdField", string.Empty);
        var searchRequest = new ProximityNearSupport.NearSearchRequest { NearLayer = nearLayer, Inputs = inputs, MeasurementFrame = _measurementFrame };
        var nearSearch = await ProximityNearSupport.NearSearch.CreateAsync(searchRequest, cancellationToken).ConfigureAwait(false);

        var output = new List<IFeature>();
        for (var i = 0; i < source.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var feature = source[i];
            var result = nearSearch.FindNearest(feature.Geometry, cancellationToken);
            if (!result.Found)
            {
                continue; // GenerateNearTable omits inputs with no neighbour in range.
            }

            var inFid = ProximityNearSupport.ResolveId(feature, string.IsNullOrWhiteSpace(inputIdField) ? null : inputIdField, i);
            output.Add(OverlayExecutorSupport.TableRow(new (string, object?)[]
            {
                ("IN_FID", inFid),
                ("NEAR_FID", result.NearFid),
                ("NEAR_DIST", result.NearDist),
            }));
        }

        return output;
    }
}

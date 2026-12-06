// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Geoprocessing.Execution;

internal sealed class OverlayUnionExecutor(
    IOptionsMonitor<GeoprocessingExecutorOptions> options)
    : FeatureCollectionTransformExecutor(options)
{
    internal const string HandledProcessId = "overlay.union";

    private const string OverlayPrefix = "OVERLAY_";

    protected override string ProcessId => HandledProcessId;

    protected override async Task<List<IFeature>> ApplyAsync(
        FeatureCollection source,
        StepInputReader inputs,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        var opts = _options.CurrentValue;
        var overlayLayer = await OverlayExecutorSupport.ReadLayerAsync(
            inputs, "overlay", opts.MaxArtifactBytes, opts.OutputRootDirectory, context, cancellationToken).ConfigureAwait(false);
        OverlayExecutorSupport.AlignToInputSrid(overlayLayer, source);

        var inputUnion = OverlayExecutorSupport.UnionGeometry(source);
        var overlayUnion = OverlayExecutorSupport.UnionGeometry(overlayLayer);

        var output = new List<IFeature>();

        // Input-only remainder + intersection pieces.
        foreach (var feature in source)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var geometry = feature.Geometry;
            if (geometry is null || geometry.IsEmpty)
            {
                continue;
            }

            AddRemainder(output, geometry, overlayUnion, feature, overlayLayer, cancellationToken);
        }

        // Overlay-only remainder (intersection pieces already emitted above).
        foreach (var feature in overlayLayer)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var geometry = feature.Geometry;
            if (geometry is null || geometry.IsEmpty)
            {
                continue;
            }

            var remainder = inputUnion is null ? geometry : geometry.Difference(inputUnion);
            if (remainder is not null && !remainder.IsEmpty)
            {
                output.Add(new Feature(remainder, OverlayExecutorSupport.CopyAttributes(feature, OverlayPrefix)));
            }
        }

        return output;
    }

    private static void AddRemainder(
        List<IFeature> output,
        NtsGeometry geometry,
        NtsGeometry? overlayUnion,
        IFeature inputFeature,
        FeatureCollection overlayLayer,
        CancellationToken cancellationToken)
    {
        // Input-only remainder.
        var remainder = overlayUnion is null ? geometry : geometry.Difference(overlayUnion);
        if (remainder is not null && !remainder.IsEmpty)
        {
            output.Add(new Feature(remainder, OverlayExecutorSupport.CopyAttributes(inputFeature)));
        }

        if (overlayUnion is null || !geometry.Intersects(overlayUnion))
        {
            return;
        }

        // Intersection pieces, one per overlapping overlay feature, with merged attributes.
        foreach (var other in overlayLayer)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var otherGeometry = other.Geometry;
            if (otherGeometry is null || otherGeometry.IsEmpty || !geometry.Intersects(otherGeometry))
            {
                continue;
            }

            var piece = OverlayExecutorSupport.OverlayIntersection(geometry, otherGeometry);
            if (piece is null)
            {
                continue;
            }

            var attributes = OverlayExecutorSupport.CopyAttributes(inputFeature);
            OverlayExecutorSupport.MergePrefixedAttributes(attributes, other, OverlayPrefix);
            output.Add(new Feature(piece, attributes));
        }
    }
}

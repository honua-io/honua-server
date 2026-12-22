// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Index.Strtree;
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

        var overlayNames = OverlayExecutorSupport.PrefixedOverlayNames(overlayLayer, source, OverlayPrefix);
        var inputUnion = OverlayExecutorSupport.UnionGeometry(source);
        var overlayUnion = OverlayExecutorSupport.UnionGeometry(overlayLayer);

        var overlayIndex = SpatialJoinSupport.BuildIndex(overlayLayer, cancellationToken);
        var budget = new SpatialJoinSupport.MatchBudget(SpatialJoinSupport.DefaultMaxCarriedMatchValues);
        var output = new List<IFeature>();
        var overlay = new OverlaySide(overlayIndex, overlayUnion, overlayNames, budget);

        // Input-only remainder + intersection pieces.
        foreach (var feature in source)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var geometry = feature.Geometry;
            if (geometry is null || geometry.IsEmpty)
            {
                continue;
            }

            AddInputPieces(output, feature, overlay, cancellationToken);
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
                var attributes = new AttributesTable();
                OverlayExecutorSupport.AddRenamedAttributes(attributes, feature, overlayNames);
                output.Add(new Feature(remainder, attributes));
            }
        }

        return output;
    }

    internal static void AddInputPieces(
        List<IFeature> output,
        IFeature inputFeature,
        OverlaySide overlay,
        CancellationToken cancellationToken)
    {
        var geometry = inputFeature.Geometry!;
        var remainder = overlay.Union is null ? geometry : geometry.Difference(overlay.Union);
        if (remainder is not null && !remainder.IsEmpty)
        {
            output.Add(new Feature(remainder, OverlayExecutorSupport.CopyAttributes(inputFeature)));
        }

        if (overlay.Union is null || !geometry.Intersects(overlay.Union))
        {
            return;
        }

        foreach (var other in overlay.Index.Query(geometry.EnvelopeInternal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            overlay.Budget.ChargeCandidate();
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
            OverlayExecutorSupport.AddRenamedAttributes(attributes, other, overlay.FieldNames);
            output.Add(new Feature(piece, attributes));
        }
    }

    internal sealed record OverlaySide(
        STRtree<IFeature> Index,
        NtsGeometry? Union,
        IReadOnlyDictionary<string, string> FieldNames,
        SpatialJoinSupport.MatchBudget Budget);
}

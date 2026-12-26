// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Index.Strtree;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Geoprocessing.Execution;

internal sealed class OverlayUnionExecutor(
    IOptionsMonitor<GeoprocessingExecutorOptions> options,
    CrsMeasurementFrame? measurementFrame = null)
    : FeatureCollectionTransformExecutor(options)
{
    internal const string HandledProcessId = "overlay.union";

    private readonly CrsMeasurementFrame _measurementFrame = measurementFrame ?? new CrsMeasurementFrame();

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
        await OverlayExecutorSupport.AlignToInputSridAsync(overlayLayer, (source, _measurementFrame), cancellationToken).ConfigureAwait(false);

        var overlayNames = OverlayExecutorSupport.PrefixedOverlayNames(overlayLayer, source, OverlayPrefix);
        var inputUnion = OverlayExecutorSupport.UnionGeometry(source);
        var overlayUnion = OverlayExecutorSupport.UnionGeometry(overlayLayer);

        var overlayIndex = SpatialCandidateBudget.BuildIndexedOrdinals(overlayLayer, cancellationToken);
        var budget = new SpatialCandidateBudget(HandledProcessId);
        var output = new List<IFeature>();
        var overlay = new OverlaySide(
            new IndexedLayer(overlayLayer, overlayIndex, budget),
            overlayUnion,
            overlayNames);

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

        var candidateIndices = overlay.Indexed.Index.Query(geometry.EnvelopeInternal);
        overlay.Indexed.Budget.ChargeCandidates(candidateIndices.Count);
        AppendIntersectionPieces(output, new IntersectionRequest(inputFeature, overlay, candidateIndices), cancellationToken);
    }

    private static void AppendIntersectionPieces(
        List<IFeature> output,
        IntersectionRequest request,
        CancellationToken cancellationToken)
    {
        var geometry = request.InputFeature.Geometry!;
        foreach (var otherIndex in request.CandidateIndices.Order())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var other = request.Overlay.Indexed.Layer[otherIndex];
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

            var attributes = OverlayExecutorSupport.CopyAttributes(request.InputFeature);
            OverlayExecutorSupport.AddRenamedAttributes(attributes, other, request.Overlay.FieldNames);
            output.Add(new Feature(piece, attributes));
        }
    }

    internal sealed record IndexedLayer(
        FeatureCollection Layer,
        STRtree<int> Index,
        SpatialCandidateBudget Budget);

    internal sealed record OverlaySide(
        IndexedLayer Indexed,
        NtsGeometry? Union,
        IReadOnlyDictionary<string, string> FieldNames);

    private sealed record IntersectionRequest(
        IFeature InputFeature,
        OverlaySide Overlay,
        IList<int> CandidateIndices);
}

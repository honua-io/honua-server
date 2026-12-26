// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

internal sealed class OverlaySplitExecutor(
    IOptionsMonitor<GeoprocessingExecutorOptions> options,
    CrsMeasurementFrame? measurementFrame = null)
    : FeatureCollectionTransformExecutor(options)
{
    internal const string HandledProcessId = "overlay.split";

    private readonly CrsMeasurementFrame _measurementFrame = measurementFrame ?? new CrsMeasurementFrame();

    private const string SplitTargetAttribute = "SPLIT_TARGET";

    protected override string ProcessId => HandledProcessId;

    protected override async Task<List<IFeature>> ApplyAsync(
        FeatureCollection source,
        StepInputReader inputs,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        var splitField = inputs.GetOrDefault("splitField", string.Empty);
        var opts = _options.CurrentValue;

        if (inputs.TryGet("split", out _))
        {
            var splitLayer = await OverlayExecutorSupport.ReadLayerAsync(
                inputs, "split", opts.MaxArtifactBytes, opts.OutputRootDirectory, context, cancellationToken).ConfigureAwait(false);
            await OverlayExecutorSupport.AlignToInputSridAsync(splitLayer, (source, _measurementFrame), cancellationToken).ConfigureAwait(false);
            return SplitByFeatures(new SplitRequest(source, splitLayer, splitField), budget: null, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(splitField))
        {
            throw new TransformInputException(
                "overlay.split requires either a 'split' layer or a 'splitField' attribute");
        }

        return SplitByField(source, splitField, cancellationToken);
    }

    internal static List<IFeature> SplitByFeatures(
        SplitRequest request,
        SpatialCandidateBudget? budget,
        CancellationToken cancellationToken)
    {
        budget ??= new SpatialCandidateBudget(HandledProcessId);
        var sourceIndex = SpatialCandidateBudget.BuildIndexedOrdinals(request.Source, cancellationToken);
        var output = new List<IFeature>();
        for (var zoneIndex = 0; zoneIndex < request.SplitLayer.Count; zoneIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var zone = request.SplitLayer[zoneIndex];
            if (zone.Geometry is not { IsEmpty: false } zoneGeometry)
            {
                continue;
            }

            var zoneKey = ResolveZoneKey(zone, request.SplitField, zoneIndex);
            var candidateIndices = sourceIndex.Query(zoneGeometry.EnvelopeInternal);
            budget.ChargeCandidates(candidateIndices.Count);
            var context = new ZoneSplitContext(zoneGeometry, zoneKey, new ZoneSplitTarget(request.Source, candidateIndices));
            AppendZoneSplits(output, context, cancellationToken);
        }

        return output;
    }

    private static void AppendZoneSplits(
        List<IFeature> output,
        ZoneSplitContext context,
        CancellationToken cancellationToken)
    {
        foreach (var sourceIndexOrdinal in context.Target.CandidateIndices.Order())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var feature = context.Target.Source[sourceIndexOrdinal];
            var geometry = feature.Geometry;
            if (geometry is null || geometry.IsEmpty || !geometry.Intersects(context.ZoneGeometry))
            {
                continue;
            }

            var clipped = OverlayExecutorSupport.OverlayIntersection(geometry, context.ZoneGeometry);
            if (clipped is null)
            {
                continue;
            }

            var attributes = OverlayExecutorSupport.CopyAttributes(feature);
            OverlayExecutorSupport.Upsert(attributes, SplitTargetAttribute, context.ZoneKey);
            output.Add(new Feature(clipped, attributes));
        }
    }

    internal sealed record SplitRequest(
        FeatureCollection Source,
        FeatureCollection SplitLayer,
        string SplitField);

    private sealed record ZoneSplitTarget(FeatureCollection Source, IList<int> CandidateIndices);

    private sealed record ZoneSplitContext(
        NetTopologySuite.Geometries.Geometry ZoneGeometry,
        string ZoneKey,
        ZoneSplitTarget Target);

    private static List<IFeature> SplitByField(
        FeatureCollection source,
        string splitField,
        CancellationToken cancellationToken)
    {
        var output = new List<IFeature>(source.Count);
        foreach (var feature in source)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = feature.Attributes is not null && feature.Attributes.Exists(splitField)
                ? feature.Attributes.GetOptionalValue(splitField)
                : null;

            var attributes = OverlayExecutorSupport.CopyAttributes(feature);
            OverlayExecutorSupport.Upsert(attributes, SplitTargetAttribute, ToKey(value));
            output.Add(new Feature(feature.Geometry, attributes));
        }

        return output;
    }

    private static string ResolveZoneKey(IFeature zone, string splitField, int ordinal)
    {
        if (!string.IsNullOrWhiteSpace(splitField)
            && zone.Attributes is not null
            && zone.Attributes.Exists(splitField))
        {
            return ToKey(zone.Attributes.GetOptionalValue(splitField));
        }

        return ordinal.ToString(CultureInfo.InvariantCulture);
    }

    private static string ToKey(object? value)
        => value is null ? string.Empty : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
}

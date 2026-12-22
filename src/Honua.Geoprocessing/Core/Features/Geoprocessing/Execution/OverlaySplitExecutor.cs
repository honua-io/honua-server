// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

internal sealed class OverlaySplitExecutor(
    IOptionsMonitor<GeoprocessingExecutorOptions> options)
    : FeatureCollectionTransformExecutor(options)
{
    internal const string HandledProcessId = "overlay.split";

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
            OverlayExecutorSupport.AlignToInputSrid(splitLayer, source);
            return SplitByFeatures(source, splitLayer, splitField, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(splitField))
        {
            throw new TransformInputException(
                "overlay.split requires either a 'split' layer or a 'splitField' attribute");
        }

        return SplitByField(source, splitField, cancellationToken);
    }

    internal static List<IFeature> SplitByFeatures(
        FeatureCollection source,
        FeatureCollection splitLayer,
        string splitField,
        CancellationToken cancellationToken,
        SpatialCandidateBudget? budget = null)
    {
        budget ??= new SpatialCandidateBudget(HandledProcessId);
        var sourceIndex = SpatialCandidateBudget.BuildIndexedOrdinals(source, cancellationToken);
        var output = new List<IFeature>();
        for (var zoneIndex = 0; zoneIndex < splitLayer.Count; zoneIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var zone = splitLayer[zoneIndex];
            var zoneGeometry = zone.Geometry;
            if (zoneGeometry is null || zoneGeometry.IsEmpty)
            {
                continue;
            }

            var zoneKey = ResolveZoneKey(zone, splitField, zoneIndex);
            var candidateIndices = sourceIndex.Query(zoneGeometry.EnvelopeInternal);
            budget.ChargeCandidates(candidateIndices.Count);
            var orderedIndices = candidateIndices.Order().ToArray();
            foreach (var sourceIndexOrdinal in orderedIndices)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var feature = source[sourceIndexOrdinal];
                var geometry = feature.Geometry;
                if (geometry is null || geometry.IsEmpty || !geometry.Intersects(zoneGeometry))
                {
                    continue;
                }

                var clipped = OverlayExecutorSupport.OverlayIntersection(geometry, zoneGeometry);
                if (clipped is null)
                {
                    continue;
                }

                var attributes = OverlayExecutorSupport.CopyAttributes(feature);
                OverlayExecutorSupport.Upsert(attributes, SplitTargetAttribute, zoneKey);
                output.Add(new Feature(clipped, attributes));
            }
        }

        return output;
    }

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

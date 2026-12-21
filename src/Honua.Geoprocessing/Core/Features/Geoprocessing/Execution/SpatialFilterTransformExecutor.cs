// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Geoprocessing.Execution;

internal sealed class SpatialFilterTransformExecutor(
    IOptionsMonitor<GeoprocessingExecutorOptions> options)
    : FeatureCollectionTransformExecutor(options)
{
    internal const string HandledProcessId = "transform.spatial-filter";

    protected override string ProcessId => HandledProcessId;

    protected override async IAsyncEnumerable<IFeature> ApplyStream(
        IAsyncEnumerable<IFeature> source,
        StepInputReader inputs,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var region = FeatureRegion.Read(inputs);
        var predicate = ReadPredicate(inputs);

        await foreach (var feature in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var geometry = feature.Geometry;
            if (geometry is null || geometry.IsEmpty)
            {
                continue;
            }

            if (Matches(geometry, region.GeometryFor(geometry), predicate))
            {
                yield return feature;
            }
        }
    }

    private static bool Matches(NtsGeometry geometry, NtsGeometry region, SpatialPredicate predicate) =>
        predicate switch
        {
            // within: the feature geometry lies inside the region.
            SpatialPredicate.Within => geometry.Within(region),
            // contains: the feature geometry contains the region.
            SpatialPredicate.Contains => geometry.Contains(region),
            _ => geometry.Intersects(region),
        };

    private static SpatialPredicate ReadPredicate(StepInputReader inputs)
    {
        var raw = inputs.GetOrDefault("predicate", "intersects");
        return raw.Trim().ToLowerInvariant() switch
        {
            "intersects" => SpatialPredicate.Intersects,
            "contains" => SpatialPredicate.Contains,
            "within" => SpatialPredicate.Within,
            _ => throw new TransformInputException(
                $"predicate '{raw}' is not supported (allowed: intersects, contains, within)"),
        };
    }

    private enum SpatialPredicate
    {
        Intersects,
        Contains,
        Within,
    }
}

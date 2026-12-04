// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

internal sealed class ReprojectTransformExecutor(
    IOptionsMonitor<GeoprocessingExecutorOptions> options)
    : FeatureCollectionTransformExecutor(options)
{
    internal const string HandledProcessId = "transform.reproject";

    protected override string ProcessId => HandledProcessId;

    // NOTE: managed accept-set vs. native-escalation are kept in lock-step by the
    // shared ManagedReprojectFastPath predicate. This executor rejects any pair the
    // submit path should have escalated to the native worker; the submit path
    // escalates exactly the pairs this executor rejects.
    protected override async IAsyncEnumerable<IFeature> ApplyStream(
        IAsyncEnumerable<IFeature> source,
        StepInputReader inputs,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var fromSrid = ReadSrid(inputs, "fromSrid");
        var toSrid = ReadSrid(inputs, "toSrid");

        if (!ManagedReprojectFastPath.IsManagedFastPath(fromSrid, toSrid))
        {
            throw new TransformInputException(
                $"reproject from SRID {fromSrid} to {toSrid} is not supported by the managed transform path. " +
                "Supported: identity, Web Mercator aliases (3857/900913/102100/102113/3785), and " +
                "WGS 84 (4326) ↔ Web Mercator. Datum-shift pairs require the native worker profile.");
        }

        await foreach (var feature in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var geometry = feature.Geometry;
            if (geometry is null)
            {
                yield return feature;
                continue;
            }

            yield return geometry.SRID == toSrid && geometry.IsEmpty
                ? feature
                : new Feature(ManagedGeometryReprojection.Reproject(geometry, fromSrid, toSrid), feature.Attributes);
        }
    }

    private static int ReadSrid(StepInputReader inputs, string key)
    {
        if (!inputs.TryGet(key, out var raw)
            || !int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var srid)
            || srid <= 0)
        {
            throw new TransformInputException($"missing or invalid input '{key}'; expected a positive integer");
        }

        return srid;
    }

}

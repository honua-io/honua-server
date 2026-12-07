// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Geoprocessing.Execution;
using Microsoft.AspNetCore.WebUtilities;

namespace Honua.Protocols.GeoServices.GPServer;

internal static partial class GPServerEndpoints
{
    private sealed record FeatureStreamOutSrRequest
    {
        public required ExecutionJobRecord Job { get; init; }

        public required string Value { get; init; }

        public required int WorkingSrid { get; init; }

        public required int OutSrid { get; init; }

        public ICoordinateTransformService? Transforms { get; init; }
    }

    // Large feature-stream outputs stay as links to the authenticated content route rather than
    // inline data URIs; carry outSR on the link so the content endpoint reprojects while streaming.
    private static GPServerOutputReprojection.ReprojectionOutcome? TryResolveFeatureStreamOutSr(
        FeatureStreamOutSrRequest request)
    {
        if (!IsLinkedFeatureStreamRoute(request.Job, request.Value))
        {
            return null;
        }

        var inMemoryOnly = request.Transforms is null or WellKnownCoordinateTransformService;
        if (request.WorkingSrid > 0
            && inMemoryOnly
            && !GPServerOutputReprojection.IsTransformSupported(request.WorkingSrid, request.OutSrid))
        {
            return new GPServerOutputReprojection.ReprojectionOutcome(
                Reprojected: false,
                Value: request.Value,
                CapabilityMessage:
                    $"env:outSR={request.OutSrid.ToString(CultureInfo.InvariantCulture)} is not supported for the in-memory transform path from SRID {request.WorkingSrid.ToString(CultureInfo.InvariantCulture)}. " +
                    "Supported pairs: identity, Web Mercator aliases (3857/900913/102100/102113/3785), and " +
                    "WGS 84 (4326) <-> Web Mercator. Datum-shift pairs requiring ST_Transform are not yet supported.");
        }

        var linked = QueryHelpers.AddQueryString(
            request.Value,
            "outSR",
            request.OutSrid.ToString(CultureInfo.InvariantCulture));
        return new GPServerOutputReprojection.ReprojectionOutcome(
            Reprojected: true,
            Value: linked,
            CapabilityMessage: null);
    }

    private static GPServerOutputReprojection.ReprojectionOutcome ResolveAsyncOutSrOutcome(
        HttpContext context,
        ExecutionJobRecord job,
        (string Value, int WorkingSrid, int OutSrid) target)
    {
        if (TryResolveFeatureStreamOutSr(new FeatureStreamOutSrRequest
            {
                Job = job,
                Value = target.Value,
                WorkingSrid = target.WorkingSrid,
                OutSrid = target.OutSrid,
                Transforms = context.RequestServices.GetService<ICoordinateTransformService>(),
            }) is { } streamOutcome)
        {
            return streamOutcome;
        }

        var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(GPServerEndpoints));
        return GPServerOutputReprojection.TryReprojectGeoJsonValue(
            new() { Value = target.Value, FromSrid = target.WorkingSrid, OutSrid = target.OutSrid, Logger = logger });
    }

    private static bool IsLinkedFeatureStreamRoute(ExecutionJobRecord job, string value)
    {
        if (string.IsNullOrEmpty(value)
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            return false;
        }

        for (var index = 0; index < job.ArtifactReferences.Count; index++)
        {
            if (!FeatureStreamArtifact.IsStreamReference(job.ArtifactReferences[index]))
            {
                continue;
            }

            var expectedPath = RasterOutputContentRoutes.BuildRelative(job.OperationId, index);
            if (uri.AbsolutePath.EndsWith(expectedPath, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}

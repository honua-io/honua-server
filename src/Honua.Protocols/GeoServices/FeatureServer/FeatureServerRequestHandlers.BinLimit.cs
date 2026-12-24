// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private static int ResolveMaxBins(HttpContext context)
        => Math.Max(1, EffectiveLimits.For(context.RequestServices).Query.MaxRecordCount);

    // One bin past the maximum tells a full response from a cut one.
    private static FeatureQuery LimitBins(FeatureQuery query, int maxBins)
        => query with { Limit = maxBins < int.MaxValue ? maxBins + 1 : maxBins };

    private static IResult CreateBinsResponse(
        GeoServicesFieldInfo[] fields,
        ImmutableArray<IReadOnlyDictionary<string, object?>> rows,
        int maxBins)
    {
        var response = new QueryResponse
        {
            Fields = fields,
            Features = [.. rows.Take(maxBins).Select(static row => new GeoServicesFeature
            {
                Attributes = new Dictionary<string, object?>(row)
            })],
            ExceededTransferLimit = rows.Length > maxBins
        };

        return Results.Json(response, FeatureServerJsonContext.Default.QueryResponse, contentType: "application/json");
    }
}

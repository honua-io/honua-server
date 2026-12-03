// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Microsoft.AspNetCore.Http;

namespace Honua.Protocols.GeoServices.FeatureServer;

// File formats carry no exceededTransferLimit flag, so a request that did not ask for a page
// must hold the whole result or be refused; a silently cut file would look like the layer.
internal sealed partial class FeatureServerQueryHandler
{
    private static readonly FrozenSet<string> _formatsWithoutTransferLimitFlag =
        new[] { "fgb", "geobuf", "parquet", "arrow" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private sealed record UnpagedFileRequest
    {
        public required QueryLayerContext Layer { get; init; }
        public required string ServiceId { get; init; }
        public required FeatureQuery Query { get; init; }
        public required QueryParameters RequestedParams { get; init; }
        public required string Format { get; init; }
    }

    private async Task<string?> FindUnpagedFileTruncationAsync(
        UnpagedFileRequest request,
        CancellationToken cancellationToken)
    {
        var requested = request.RequestedParams;
        if (!_formatsWithoutTransferLimitFlag.Contains(request.Format)
            || requested.ResultOffset.HasValue
            || requested.ResultRecordCount.HasValue
            || requested.ObjectIds is { Length: > 0 }
            || requested.ReturnDistinctValues
            || request.Query.Limit is not int pageSize)
        {
            return null;
        }

        var beyondPage = await _queryExecutor.QueryObjectIdsWithLimitProbeAsync(
            new V2LayerQueryTarget
            {
                Service = request.Layer.Service,
                Resource = request.Layer.Resource,
                Publication = request.Layer.Publication,
                StorageLayerId = request.Layer.StorageLayerId
            },
            request.Query with { Offset = (request.Query.Offset ?? 0) + pageSize, Limit = 0 },
            cancellationToken).ConfigureAwait(false);
        if (!beyondPage.ExceededTransferLimit)
        {
            return null;
        }

        var layerId = request.Layer.PublicLayerId.ToString(CultureInfo.InvariantCulture);
        return $"The query matches more than {pageSize.ToString(CultureInfo.InvariantCulture)} features, " +
            $"the most one f={request.Format} response returns without paging. Request pages with resultOffset " +
            "and resultRecordCount, narrow the query, or download the whole layer with the layer export " +
            $"(/api/v1/admin/services/{request.ServiceId}/layers/{layerId}/export?format=geoparquet).";
    }
}

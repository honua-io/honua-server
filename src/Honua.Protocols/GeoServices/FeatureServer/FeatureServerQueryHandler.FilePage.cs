// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Infrastructure.Models;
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

    private async Task<IResult?> RefuseUnpagedFileAsync(
        HttpContext context,
        UnpagedFileRequest request,
        CancellationToken cancellationToken)
        => await FindUnpagedFileTruncationAsync(request, cancellationToken).ConfigureAwait(false) is { } truncation
            ? TruncatedFileResult(context, truncation)
            : null;

    private static IResult? RefuseDistinctFile(HttpContext context, UnpagedFileRequest request, QueryResult<Feature> distinctPage)
        => FindDistinctFileTruncation(request, distinctPage) is { } truncation ? TruncatedFileResult(context, truncation) : null;

    private static IResult TruncatedFileResult(HttpContext context, string truncation)
        => StandardErrorHelpers.CreateBadRequest(context, "Result exceeds one page", [truncation]);

    private async Task<string?> FindUnpagedFileTruncationAsync(
        UnpagedFileRequest request,
        CancellationToken cancellationToken)
    {
        if (!IsUnpagedFile(request) || request.RequestedParams.ReturnDistinctValues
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
        return beyondPage.ExceededTransferLimit ? TruncationMessage(request, pageSize) : null;
    }

    // Distinct values are counted only after the scan, so the cut is known from the materialized page.
    private static string? FindDistinctFileTruncation(UnpagedFileRequest request, QueryResult<Feature> distinctPage)
        => IsUnpagedFile(request) && distinctPage.HasMoreResults && request.Query.Limit is int pageSize
            ? TruncationMessage(request, pageSize)
            : null;

    private static bool IsUnpagedFile(UnpagedFileRequest request)
        => _formatsWithoutTransferLimitFlag.Contains(request.Format)
            && !request.RequestedParams.ResultOffset.HasValue
            && !request.RequestedParams.ResultRecordCount.HasValue
            && request.RequestedParams.ObjectIds is not { Length: > 0 };

    private static string TruncationMessage(UnpagedFileRequest request, int pageSize)
    {
        var layerId = request.Layer.PublicLayerId.ToString(CultureInfo.InvariantCulture);
        return $"The query matches more than {pageSize.ToString(CultureInfo.InvariantCulture)} features, " +
            $"the most one f={request.Format} response returns without paging. Request pages with resultOffset " +
            "and resultRecordCount, narrow the query, or download the whole layer with the layer export " +
            $"(/api/v1/admin/services/{request.ServiceId}/layers/{layerId}/export?format=geoparquet).";
    }
}

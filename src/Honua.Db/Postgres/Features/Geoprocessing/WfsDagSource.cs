// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Migration.Services;
using Microsoft.Extensions.Logging;

namespace Honua.Db.Postgres.Features.Geoprocessing;

internal sealed partial class WfsDagSource : IDagFeatureSource
{
    private const int DefaultMaxPages = 1000;
    private const string DefaultVersion = "2.0.0";
    private const string Crs84Urn = "urn:ogc:def:crs:OGC:1.3:CRS84";

    private readonly HttpClient _httpClient;
    private readonly ILogger<WfsDagSource> _logger;

    public WfsDagSource(HttpClient httpClient, ILogger<WfsDagSource> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public string SourceId => "source.wfs";

    public async IAsyncEnumerable<DagSourceFeature> ReadAsync(
        DagSourceRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.ServiceUrl))
        {
            throw new InvalidOperationException("source.wfs requires a serviceUrl.");
        }

        if (string.IsNullOrWhiteSpace(request.CollectionId))
        {
            throw new InvalidOperationException("source.wfs requires a typeName (collectionId).");
        }

        var pageSize = request.PageSize <= 0 ? 1000 : request.PageSize;
        var maxPages = request.MaxPages is > 0 ? request.MaxPages.Value : DefaultMaxPages;

        var startIndex = 0;
        var page = 0;
        string? previousFirstFeatureRaw = null;
        var hasMore = true;

        while (hasMore)
        {
            cancellationToken.ThrowIfCancellationRequested();

            page++;
            var url = BuildGetFeatureUri(request, startIndex, pageSize);
            var fetched = await GeoJsonPageReader
                .FetchPageAsync(_httpClient, url, (request.Username, request.Password), cancellationToken)
                .ConfigureAwait(false);

            if (fetched.Features.Count == 0)
            {
                yield break;
            }

            // The request after the last allowed page tells a complete result from a truncated one.
            if (page > maxPages)
            {
                Log.PageCapReached(_logger, SourceId, maxPages);
                throw new DagSourceIncompleteReadException(
                    $"{SourceId} stopped before reading all features: reached maxPages={maxPages}. Increase maxPages or narrow the filter.");
            }

            if (page > 1 && fetched.FirstFeatureRaw is not null
                && string.Equals(fetched.FirstFeatureRaw, previousFirstFeatureRaw, StringComparison.Ordinal))
            {
                Log.RepeatedPageDetected(_logger, SourceId, page);
                throw new DagSourceIncompleteReadException(
                    $"{SourceId} stopped because the upstream service repeated the first feature on page {page} (startIndex may be ignored).");
            }

            previousFirstFeatureRaw = fetched.FirstFeatureRaw;

            foreach (var feature in fetched.Features)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return feature;
            }

            startIndex += fetched.Features.Count;

            // Do not infer "done" from a short page (many WFS servers cap below the
            // requested count). Advance until an empty page, or past numberMatched.
            hasMore = fetched.NumberMatched is null || startIndex < fetched.NumberMatched.Value;
        }
    }

    private static Uri BuildGetFeatureUri(DagSourceRequest request, int startIndex, int count)
    {
        var version = DefaultVersion;
        var builder = new UriBuilder(request.ServiceUrl!);

        var query = new Dictionary<string, string?>
        {
            ["service"] = "WFS",
            ["version"] = version,
            ["request"] = "GetFeature",
            ["typeNames"] = request.CollectionId!,
            ["outputFormat"] = "application/json",
            ["srsName"] = Crs84Urn,
            ["count"] = count.ToString(CultureInfo.InvariantCulture),
            ["startIndex"] = startIndex.ToString(CultureInfo.InvariantCulture)
        };

        if (!string.IsNullOrWhiteSpace(request.Bbox))
        {
            query["bbox"] = FormatBboxParameter(request.Bbox);
        }

        if (!string.IsNullOrWhiteSpace(request.Where))
        {
            // Explicit CQL_FILTER extension, documented on the source catalog input.
            query["CQL_FILTER"] = request.Where;
        }

        builder.Query = MigrationSourceUrls.BuildQuery(builder.Query, query);
        return builder.Uri;
    }

    private static string FormatBboxParameter(string bbox)
    {
        var parts = bbox.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 4
            ? $"{string.Join(',', parts)},{Crs84Urn}"
            : bbox.Trim();
    }

    private static partial class Log
    {
        [LoggerMessage(9272, LogLevel.Warning,
            "DAG source {SourceId} stopped after reaching the page cap of {MaxPages}")]
        public static partial void PageCapReached(ILogger logger, string sourceId, int maxPages);

        [LoggerMessage(9273, LogLevel.Warning,
            "DAG source {SourceId} stopped because page {Page} repeated the first feature")]
        public static partial void RepeatedPageDetected(ILogger logger, string sourceId, int page);
    }
}

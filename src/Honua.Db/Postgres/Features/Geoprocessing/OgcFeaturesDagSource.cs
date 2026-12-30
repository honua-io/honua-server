// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Microsoft.Extensions.Logging;

namespace Honua.Db.Postgres.Features.Geoprocessing;

internal sealed partial class OgcFeaturesDagSource : IDagFeatureSource
{
    private const int DefaultMaxPages = 1000;

    private readonly HttpClient _httpClient;
    private readonly ILogger<OgcFeaturesDagSource> _logger;

    public OgcFeaturesDagSource(HttpClient httpClient, ILogger<OgcFeaturesDagSource> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public string SourceId => "source.ogc-features";

    public async IAsyncEnumerable<DagSourceFeature> ReadAsync(
        DagSourceRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.ServiceUrl))
        {
            throw new InvalidOperationException("source.ogc-features requires a serviceUrl.");
        }

        if (string.IsNullOrWhiteSpace(request.CollectionId))
        {
            throw new InvalidOperationException("source.ogc-features requires a collectionId.");
        }

        var maxPages = request.MaxPages is > 0 ? request.MaxPages.Value : DefaultMaxPages;
        Uri? nextUri = BuildItemsUri(request);
        string? previousFirstFeatureRaw = null;
        var page = 0;

        while (nextUri is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();

            page++;
            var fetched = await GeoJsonPageReader
                .FetchPageAsync(_httpClient, nextUri, (request.Username, request.Password), cancellationToken)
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

            // Guard against a non-advancing server returning the same first page.
            if (page > 1 && fetched.FirstFeatureRaw is not null
                && string.Equals(fetched.FirstFeatureRaw, previousFirstFeatureRaw, StringComparison.Ordinal))
            {
                Log.RepeatedPageDetected(_logger, SourceId, page);
                throw new DagSourceIncompleteReadException(
                    $"{SourceId} stopped because the upstream service repeated the first feature on page {page}.");
            }

            previousFirstFeatureRaw = fetched.FirstFeatureRaw;

            foreach (var feature in fetched.Features)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return feature;
            }

            nextUri = string.IsNullOrWhiteSpace(fetched.NextLink)
                ? null
                : SameOriginNextPage(nextUri, fetched.NextLink);
        }
    }

    // Paging stays on the origin of the page that linked it (and so on the service URL's origin), so
    // configured credentials are never sent to another host or over a downgraded scheme.
    private static Uri SameOriginNextPage(Uri current, string nextLink)
    {
        var next = new Uri(current, nextLink);
        if (Uri.Compare(current, next, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) != 0)
        {
            throw new DagSourceIncompleteReadException(
                $"source.ogc-features stopped paging: the next link is on a different origin ({Origin(next)}) than the page that returned it ({Origin(current)}). Set serviceUrl to the origin the service links to.");
        }

        return next;
    }

    private static string Origin(Uri uri) => uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);

    private static Uri BuildItemsUri(DagSourceRequest request)
    {
        var builder = new UriBuilder(request.ServiceUrl!);
        var basePath = builder.Path.TrimEnd('/');
        builder.Path = $"{basePath}/collections/{Uri.EscapeDataString(request.CollectionId!)}/items";

        var query = new List<string>
        {
            $"limit={(request.PageSize <= 0 ? 1000 : request.PageSize).ToString(CultureInfo.InvariantCulture)}"
        };

        if (!string.IsNullOrWhiteSpace(request.Bbox))
        {
            query.Add($"bbox={Uri.EscapeDataString(request.Bbox)}");
        }

        // Where is interpreted as a CQL2-text filter on the OGC API Features path.
        if (!string.IsNullOrWhiteSpace(request.Where))
        {
            query.Add($"filter={Uri.EscapeDataString(request.Where)}");
            query.Add("filter-lang=cql2-text");
        }

        // Watermark (incremental extract) maps to the standard datetime open-interval.
        if (!string.IsNullOrWhiteSpace(request.Since))
        {
            query.Add($"datetime={Uri.EscapeDataString(request.Since)}/..");
        }

        builder.Query = GeoJsonPageReader.MergeQueryParameters(builder.Query, query);
        return builder.Uri;
    }

    private static partial class Log
    {
        [LoggerMessage(9271, LogLevel.Warning,
            "DAG source {SourceId} stopped after reaching the page cap of {MaxPages}")]
        public static partial void PageCapReached(ILogger logger, string sourceId, int maxPages);

        [LoggerMessage(9274, LogLevel.Warning,
            "DAG source {SourceId} stopped because page {Page} repeated the first feature")]
        public static partial void RepeatedPageDetected(ILogger logger, string sourceId, int page);
    }
}

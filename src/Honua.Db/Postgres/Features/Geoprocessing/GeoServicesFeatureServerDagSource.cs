// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Migration;
using Microsoft.Extensions.Logging;

namespace Honua.Db.Postgres.Features.Geoprocessing;

internal sealed partial class GeoServicesFeatureServerDagSource : IDagFeatureSource
{
    private const int DefaultMaxPages = 1000;

    private readonly GeoServicesRestClient _restClient;
    private readonly ILogger<GeoServicesFeatureServerDagSource> _logger;

    public GeoServicesFeatureServerDagSource(
        GeoServicesRestClient restClient,
        ILogger<GeoServicesFeatureServerDagSource> logger)
    {
        _restClient = restClient;
        _logger = logger;
    }

    public string SourceId => "source.esri-featureserver";

    public async IAsyncEnumerable<DagSourceFeature> ReadAsync(
        DagSourceRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.ServiceUrl))
        {
            throw new InvalidOperationException("source.esri-featureserver requires a serviceUrl.");
        }

        var layerId = request.GeoServicesLayerId ?? 0;
        var batchSize = request.PageSize <= 0 ? 1000 : request.PageSize;
        var maxPages = request.MaxPages is > 0 ? request.MaxPages.Value : DefaultMaxPages;
        var where = BuildWhereClause(request);
        var outFields = string.IsNullOrWhiteSpace(request.OutFields)
            ? null
            : request.OutFields.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var offset = 0;
        var page = 0;
        var hasMore = true;

        while (hasMore)
        {
            cancellationToken.ThrowIfCancellationRequested();

            page++;

            // REUSE: the migration GeoServices REST client owns the query URL build, retry,
            // SSRF guard, credential/token handling, and exceededTransferLimit paging.
            var result = await _restClient.QueryFeaturesAsync(
                request.ServiceUrl,
                layerId,
                offset,
                batchSize,
                where,
                outFields,
                request.OutputSrid,
                request.TimeoutSeconds,
                maxRetries: 3,
                cancellationToken,
                request.GeoServicesCredentials).ConfigureAwait(false);

            if (result.Features.Length == 0)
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

            foreach (var feature in result.Features)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return ProjectFeature(feature, ResponseSrid(result.SpatialReferenceWkid ?? request.OutputSrid));
            }

            offset += result.Features.Length;
            hasMore = result.ExceededTransferLimit || result.Features.Length == batchSize;
        }
    }

    private static string BuildWhereClause(DagSourceRequest request)
    {
        var clauses = new List<string>(3);
        var hasWatermark = !string.IsNullOrWhiteSpace(request.Since) && !string.IsNullOrWhiteSpace(request.WatermarkField);
        if (!string.IsNullOrWhiteSpace(request.Where))
        {
            clauses.Add(hasWatermark ? $"({request.Where})" : request.Where);
        }

        // Watermark (incremental extract): narrow to features changed at/after the
        // cursor. The persistence of the next watermark is owned by the
        // incremental-extract orchestration; the reader only applies it.
        if (hasWatermark)
        {
            if (!WatermarkFieldPattern().IsMatch(request.WatermarkField!))
            {
                throw new DagSourceSelectionException("'watermarkField' must name a single layer field.");
            }

            clauses.Add($"{request.WatermarkField} >= TIMESTAMP '{EscapeSqlLiteral(request.Since!)}'");
        }

        // Bbox is expressed as a geometry envelope filter via the where clause for the
        // GeoServices query path; the FeatureServer query honours a standard envelope.
        if (!string.IsNullOrWhiteSpace(request.Bbox))
        {
            // The GeoServices REST client does not currently surface a geometry= envelope
            // parameter; callers pass an attribute where clause. A spatial bbox push-down
            // is deferred to the streaming-source reconciliation.
        }

        return clauses.Count == 0 ? "1=1" : string.Join(" AND ", clauses);
    }

    private static string EscapeSqlLiteral(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex WatermarkFieldPattern();

    private static DagSourceFeature ProjectFeature(GeoServicesSourceFeature feature, int? responseSrid)
    {
        var attributes = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (feature.Attributes is { } source)
        {
            foreach (var (key, value) in source)
            {
                attributes[key] = ConvertScalar(value);
            }
        }

        string? geometryGeoJson = null;
        if (feature.Geometry is { ValueKind: JsonValueKind.Object } geometry)
        {
            geometryGeoJson = GeoservicesImportService.ConvertEsriGeometryToGeoJson(geometry);
        }

        return new DagSourceFeature
        {
            GeometryGeoJson = geometryGeoJson,
            Srid = responseSrid,
            Attributes = attributes
        };
    }

    private static int? ResponseSrid(int? wkid)
        => wkid is { } value ? SpatialReferenceExtensions.NormalizeWebMercatorSrid(value) : null;

    internal static object? ConvertScalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.TryGetInt64(out var l)
            ? (object)l
            : value.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => value.GetRawText()
    };

    private static partial class Log
    {
        [LoggerMessage(9270, LogLevel.Warning,
            "DAG source {SourceId} stopped after reaching the page cap of {MaxPages}")]
        public static partial void PageCapReached(ILogger logger, string sourceId, int maxPages);
    }
}

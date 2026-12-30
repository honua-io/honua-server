// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Geometries;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Db.Postgres.Features.Geoprocessing;

internal sealed partial class HonuaLayerDagSource : IDagFeatureSource
{
    private readonly IStreamingFeatureStore _streamingStore;
    private readonly IMetadataV2GraphProvider? _metadata;
    private readonly ILayerSelectionFilterTranslator? _selectionTranslator;

    public HonuaLayerDagSource(
        IStreamingFeatureStore streamingStore,
        IMetadataV2GraphProvider? metadata = null,
        ILayerSelectionFilterTranslator? selectionTranslator = null)
    {
        _streamingStore = streamingStore;
        _metadata = metadata;
        _selectionTranslator = selectionTranslator;
    }

    // Reads a layer published from a customer's table from that table as it is now.
    public FeatureProviderQueryRouter? Router { get; init; }

    public string SourceId => "source.honua-layer";

    public async IAsyncEnumerable<DagSourceFeature> ReadAsync(
        DagSourceRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.LayerId is not { } layerId)
        {
            throw new InvalidOperationException("source.honua-layer requires a layerId.");
        }

        // Fail closed on a background read that cannot be constrained to its submitter.
        // This connector is THE seam every layer-sourced geoprocessing
        // process reads a catalog layer through, so the guard covers the whole family
        // (analytics.*, generalization.*, conversion.feature-project, enrichment, and the
        // source.honua-layer connector itself) without any per-executor opt-in.
        //
        // An active job scope with no submitter snapshot means the record predates the
        // snapshot, or was written by a path that does not capture one. Reading anyway would
        // resolve no RLS predicate and an empty field mask, i.e. hand back every row and every
        // attribute; refusing is the only safe outcome.
        if (JobSecurityScope.Current is { Submitter: null })
        {
            throw new UnauthorizedAccessException(
                "This job carries no submitter security context, so its layer reads cannot be constrained to the submitting caller.");
        }

        var query = BuildQuery(request);
        MetadataV2Object? resource = null;
        MetadataV2GraphSnapshot? snapshot = null;
        var stream = _streamingStore;
        if (_metadata is not null)
        {
            snapshot = await _metadata.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            resource = LayerDefinitionFilterScope.ResolveJobInputDataset(snapshot, layerId)
                ?? throw new InvalidOperationException("Source layer does not exist.");
            query = query with { SpatialReferenceSrid = LayerDefinitionFilterScope.ResolveJobInputSrid(snapshot, layerId) };
            stream = await ResolveStreamAsync(snapshot, layerId, cancellationToken).ConfigureAwait(false);
        }

        var canTranslateWhere = _selectionTranslator is not null
            && resource is not null
            && !string.IsNullOrWhiteSpace(request.Where);
        if (request.HasCanonicalSelectors || HasWatermark(request) || canTranslateWhere)
        {
            query = await ApplyCanonicalSelectionAsync(request, resource, query, cancellationToken).ConfigureAwait(false);
        }

        // Coordinates arrive in the requested output CRS, otherwise in the layer's storage CRS.
        var coordinateSrid = request.OutputSrid ?? query.SpatialReferenceSrid;
        var wkbReader = new WKBReader { HandleSRID = true };
        var geoJsonWriter = new GeoJsonWriter();

        await foreach (var feature in UnsupportedWhereSelection.Explain(
                LayerDefinitionFilterScope.PushJobInputForStream(
                    snapshot, layerId, () => stream.StreamFeaturesAsync(layerId, query, cancellationToken)),
                query.SqlFilter is null ? request.Where : null,
                cancellationToken)
            .ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();

            string? geometryGeoJson = null;
            var geometrySrid = coordinateSrid;
            if (feature.Geometry is { Length: > 0 } wkb)
            {
                var geometry = wkbReader.Read(wkb);
                if (geometry is not null && !geometry.IsEmpty)
                {
                    geometryGeoJson = geoJsonWriter.Write(geometry);
                    geometrySrid = geometry.SRID > 0 ? geometry.SRID : coordinateSrid;
                }
            }

            yield return new DagSourceFeature
            {
                GeometryGeoJson = geometryGeoJson,
                Srid = geometrySrid,
                Attributes = feature.Attributes
            };
        }
    }

    private async Task<IStreamingFeatureStore> ResolveStreamAsync(
        MetadataV2GraphSnapshot snapshot,
        int layerId,
        CancellationToken cancellationToken)
    {
        var sourceReader = Router is null
            ? null
            : await FindSourceReaderAsync(Router, snapshot, layerId, cancellationToken).ConfigureAwait(false);
        return sourceReader switch
        {
            null => _streamingStore,
            IStreamingFeatureStore sourceStream => sourceStream,
            _ => throw new InvalidOperationException(
                "source.honua-layer cannot stream this layer: its data provider does not support streaming reads.")
        };
    }

    private static Task<IFeatureReader?> FindSourceReaderAsync(
        FeatureProviderQueryRouter router,
        MetadataV2GraphSnapshot snapshot,
        int layerId,
        CancellationToken cancellationToken)
        => LayerDefinitionFilterScope.RecordedJobInputLayer(snapshot, layerId) is { } layer
            && snapshot.ResolveResource(layer) is { } resource
            && snapshot.Index.ServicesById.TryGetValue(layer.ServiceId, out var service)
                ? router.ResolveSourceReaderAsync(
                    new MetadataV2ServiceLayerTriple(service, layer, resource) { StorageLayerId = layerId, Snapshot = snapshot },
                    FeatureProviderReadOperation.Query,
                    cancellationToken)
                : router.ResolveSourceReaderAsync(snapshot, layerId, cancellationToken);

    private async Task<FeatureQuery> ApplyCanonicalSelectionAsync(
        DagSourceRequest request,
        MetadataV2Object? resource,
        FeatureQuery query,
        CancellationToken cancellationToken)
    {
        if (_selectionTranslator is null || resource is null)
        {
            // Never drop a selector the caller supplied: reading without it would return a
            // broader feature set than requested.
            throw new DagSourceSelectionException(
                "'geometry', 'time' and 'since' selection filters need the canonical layer selection translator and catalog " +
                "metadata, which are not configured in this deployment; narrow the input with 'where' or 'objectIds', and read without 'since'.");
        }

        if (!string.IsNullOrWhiteSpace(request.Bbox) && !string.IsNullOrWhiteSpace(request.Geometry))
        {
            throw new DagSourceSelectionException("supply either 'bbox' or 'geometry', not both.");
        }

        var translation = await _selectionTranslator.TranslateAsync(
            new LayerSelectionFilter
            {
                Where = BuildWhereClause(request),
                ObjectIds = request.ObjectIds,
                Geometry = request.Geometry,
                GeometryType = request.GeometryType,
                InSr = request.InSr,
                SpatialRel = request.SpatialRel,
                Time = request.Time,
                TimeRelation = request.TimeRelation,
            },
            resource,
            cancellationToken).ConfigureAwait(false);

        if (translation.Query is not { } selected)
        {
            throw new DagSourceSelectionException($"{translation.ErrorTitle}: {translation.ErrorDetail}");
        }

        return query with
        {
            Where = selected.Where,
            SqlFilter = selected.SqlFilter,
            ObjectIds = selected.ObjectIds,
            SpatialFilter = selected.SpatialFilter ?? query.SpatialFilter,
        };
    }

    private static FeatureQuery BuildQuery(DagSourceRequest request)
    {
        var where = BuildWhereClause(request);

        ImmutableArray<string>? outFields = string.IsNullOrWhiteSpace(request.OutFields)
            ? null
            : request.OutFields
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToImmutableArray();

        return new FeatureQuery
        {
            Where = where,
            OutFields = outFields,
            ObjectIds = BuildObjectIds(request),
            OutputSrid = request.OutputSrid,
            SpatialFilter = BuildSpatialFilter(request),
            IncludeZ = true,
            IncludeM = false
        };
    }

    private static ImmutableArray<long>? BuildObjectIds(DagSourceRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ObjectIds))
        {
            return null;
        }

        // The executor already validated every token is a parseable long; a token
        // that still fails here is skipped rather than throwing mid-stream.
        return request.ObjectIds
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(token => (
                Accepted: long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id),
                Id: id))
            .Where(parsed => parsed.Accepted)
            .Select(parsed => parsed.Id)
            .ToImmutableArray();
    }

    private static string? BuildWhereClause(DagSourceRequest request)
    {
        if (!HasWatermark(request))
        {
            return string.IsNullOrWhiteSpace(request.Where) ? null : request.Where;
        }

        if (!WatermarkFieldPattern().IsMatch(request.WatermarkField!))
        {
            throw new DagSourceSelectionException("'watermarkField' must name a single layer field.");
        }

        var watermark = $"{request.WatermarkField} >= TIMESTAMP '{request.Since!.Replace("'", "''", StringComparison.Ordinal)}'";
        return string.IsNullOrWhiteSpace(request.Where) ? watermark : $"({request.Where}) AND {watermark}";
    }

    // The storage WHERE grammar has no TIMESTAMP literal, so the watermark predicate is only
    // applied through the canonical translator, which binds it as a typed timestamp parameter.
    private static bool HasWatermark(DagSourceRequest request)
        => !string.IsNullOrWhiteSpace(request.Since) && !string.IsNullOrWhiteSpace(request.WatermarkField);

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex WatermarkFieldPattern();

    internal static SpatialFilter? BuildSpatialFilter(DagSourceRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Bbox))
        {
            return null;
        }

        var parts = request.Bbox.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 4
            || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var minX)
            || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var minY)
            || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var maxX)
            || !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var maxY)
            || !double.IsFinite(minX)
            || !double.IsFinite(minY)
            || !double.IsFinite(maxX)
            || !double.IsFinite(maxY)
            || minX > maxX
            || minY > maxY)
        {
            throw new InvalidOperationException("source.honua-layer bbox must be finite 'minX,minY,maxX,maxY' with min <= max.");
        }

        var srid = request.OutputSrid ?? 4326;
        var factory = new GeometryFactory(new PrecisionModel(), srid);
        var envelope = factory.ToGeometry(new Envelope(minX, maxX, minY, maxY));
        var wkb = new GeometryWkbWriter().Write(envelope);
        return SpatialFilter.Create(wkb, SpatialRelationship.Intersects, srid, isSimpleEnvelope: true);
    }
}

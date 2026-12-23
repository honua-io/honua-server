// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Helpers;
using Honua.Plugins.Abstractions;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

[RequiresPublishedLayerScope]
internal sealed partial class FeatureServerQueryExecutor
{
    private const int FlushInterval = 64;

    // A provider that cannot stream buffers the whole id list, so returnIdsOnly is capped and reports exceededTransferLimit when more ids match.
    internal const int MaxNonStreamingObjectIds = 100_000;

    private readonly IFeatureReader _featureReader;
    private readonly IStreamingFeatureStore _streamingFeatureStore;
    private readonly StreamingQueryFormatter _streamingFormatter;
    private readonly FeatureProviderQueryRouter? _providerQueryRouter;
    private readonly IMetadataV2GraphProvider? _metadataGraphProvider;
    private readonly IComputedFieldPipeline _computedFieldPipeline;

    public FeatureServerQueryExecutor(
        IFeatureReader featureReader,
        IStreamingFeatureStore streamingFeatureStore,
        StreamingQueryFormatter streamingFormatter,
        FeatureProviderQueryRouter? providerQueryRouter = null,
        IMetadataV2GraphProvider? metadataGraphProvider = null,
        IComputedFieldPipeline? computedFieldPipeline = null)
    {
        _featureReader = featureReader ?? throw new ArgumentNullException(nameof(featureReader));
        _streamingFeatureStore = streamingFeatureStore ?? throw new ArgumentNullException(nameof(streamingFeatureStore));
        _streamingFormatter = streamingFormatter ?? throw new ArgumentNullException(nameof(streamingFormatter));
        _providerQueryRouter = providerQueryRouter;
        _metadataGraphProvider = metadataGraphProvider;
        // Plugin computed-field projection. Optional so direct-construction tests keep
        // working; defaults to the zero-overhead no-op pipeline when no Enterprise plugin SDK is
        // present. Applied at the materialized-Feature query seam in the V2 overload below.
        _computedFieldPipeline = computedFieldPipeline ?? NoOpComputedFieldPipeline.Instance;
    }

    public bool SupportsGeobufOutput => _featureReader is IGeobufFeatureStore;
    public bool SupportsFlatGeobufOutput => _featureReader is IFlatGeobufFeatureStore;
    public bool SupportsRawGeoServicesPointOutput => _featureReader is IPagedRawGeoServicesFeatureStore;
    public bool SupportsDistinctValues => _featureReader is IDistinctFeatureReader;
    public bool HasComputedFields => _computedFieldPipeline.HasComputedFields;

    public Task<long> CountAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken)
        => _featureReader.CountAsync(layerId, query, cancellationToken);

    public Task<FeatureExtent?> GetExtentAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken)
        => _featureReader.GetExtentAsync(layerId, query, cancellationToken);

    public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryStatisticsAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken)
        => _featureReader.QueryStatisticsAsync(layerId, query, cancellationToken);

    public async Task<QueryResult<Feature>> QueryWithValidationAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken)
        => await QueryWithValidationAsync(_featureReader, layerId, query, cancellationToken).ConfigureAwait(false);

    // returnIdsOnly reads object ids only and must not materialize geometry or attributes.
    public async Task<ImmutableArray<long>> QueryObjectIdsWithValidationAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken)
        => await QueryObjectIdsWithValidationAsync(_featureReader, layerId, query, cancellationToken).ConfigureAwait(false);

    public async Task<BoundedObjectIds> QueryObjectIdsWithLimitProbeAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken)
        => await QueryObjectIdsWithLimitProbeAsync(
            _featureReader,
            new ObjectIdProbeQuery(layerId, query),
            cancellationToken).ConfigureAwait(false);

    private static async Task<BoundedObjectIds> QueryObjectIdsWithLimitProbeAsync(
        IFeatureReader reader,
        ObjectIdProbeQuery probe,
        CancellationToken cancellationToken)
    {
        var effectiveLimit = probe.Query.Limit is int limit && limit >= 0 && limit < MaxNonStreamingObjectIds
            ? limit
            : MaxNonStreamingObjectIds;

        var probeQuery = probe.Query with { Limit = checked(effectiveLimit + 1) };
        var ids = await QueryObjectIdsWithValidationAsync(reader, probe.LayerId, probeQuery, cancellationToken).ConfigureAwait(false);
        if (ids.IsDefault)
        {
            ids = ImmutableArray<long>.Empty;
        }

        var exceeded = ids.Length > effectiveLimit;
        return new BoundedObjectIds(exceeded ? ids[..effectiveLimit] : ids, exceeded);
    }

    private readonly record struct ObjectIdProbeQuery(int LayerId, FeatureQuery Query);

    private static async Task<ImmutableArray<long>> QueryObjectIdsWithValidationAsync(
        IFeatureReader reader,
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken)
    {
        try
        {
            return await reader.QueryObjectIdsAsync(layerId, query with { ReturnPublicObjectIds = true }, cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException("Invalid query.", ex);
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException("Invalid query format.", ex);
        }
    }

    private static async Task<QueryResult<Feature>> QueryWithValidationAsync(
        IFeatureReader reader,
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken)
    {
        try
        {
            if (ShouldUsePagedQuery(query) && reader is IPagedFeatureReader pagedFeatureReader)
            {
                var pagedResult = await pagedFeatureReader.QueryPageAsync(layerId, query, cancellationToken);
                return QueryResult<Feature>.Create(
                    totalCount: pagedResult.TotalCount ?? GetLowerBoundTotalCount(pagedResult.Items.Length, pagedResult.HasMoreResults),
                    items: pagedResult.Items,
                    hasMoreResults: pagedResult.HasMoreResults);
            }

            return await reader.QueryAsync(layerId, query, cancellationToken);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException("Invalid query.", ex);
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException("Invalid query format.", ex);
        }
    }

    internal static PooledByteBuffer CreateRawGeoServicesPointPayload(
        PagedQueryResult<RawGeoServicesFeature> result,
        MetadataV2Object resource,
        in FeatureQuery query)
    {
        var objectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource);
        var queryFields = QueryFormatter.BuildQueryFields(resource, outFields: null, objectIdFieldName);
        var selection = new RawAttributeSelection(
            queryFields.Select(field => field.Name).ToHashSet(StringComparer.OrdinalIgnoreCase),
            GeoServicesFieldConventions.ResolveTemporalFieldTypes(resource),
            objectIdFieldName)
        {
            PageSize = result.Items.Length
        };
        var displayFieldName = QueryFormatter.ResolveDisplayFieldName(resource, queryFields, objectIdFieldName);
        var srid = query.OutputSrid ?? resource.ReadSrid() ?? SpatialReference.WGS84.Wkid;
        PooledByteBuffer? buffer = new PooledByteBuffer(EstimateRawGeoServicesPointPayloadCapacity(result, queryFields));
        try
        {
            using (var writer = new Utf8JsonWriter((IBufferWriter<byte>)buffer))
            {
                WriteRawPointHeader(writer, queryFields, new RawPointHeader(objectIdFieldName, displayFieldName, srid));
                WriteRawPointFeatures(writer, result.Items, selection, !query.ExcludeGeometry);
                // The GeoServices paginator requires the flag even on the last page.
                writer.WriteBoolean("exceededTransferLimit", result.HasMoreResults);
                writer.WriteEndObject();
            }

            var payload = buffer;
            buffer = null; // Transfer ownership only after the writer has flushed and disposed.
            return payload;
        }
        finally
        {
            buffer?.Dispose();
        }
    }

    private readonly record struct RawPointHeader(string ObjectIdFieldName, string DisplayFieldName, int Srid);

    private static void WriteRawPointHeader(Utf8JsonWriter writer, GeoServicesFieldInfo[] queryFields, RawPointHeader header)
    {
        writer.WriteStartObject();
        writer.WriteString("geometryType", "esriGeometryPoint");
        writer.WritePropertyName("spatialReference");
        JsonSerializer.Serialize(
            writer,
            new GeoServicesSpatialReference { Wkid = header.Srid, LatestWkid = header.Srid },
            FeatureServerJsonContext.Default.GeoServicesSpatialReference);
        writer.WriteString("displayFieldName", header.DisplayFieldName);
        writer.WritePropertyName("fields");
        JsonSerializer.Serialize(writer, queryFields, FeatureServerJsonContext.Default.GeoServicesFieldInfoArray);
        writer.WriteString("objectIdFieldName", header.ObjectIdFieldName);
    }

    private static void WriteRawPointFeatures(
        Utf8JsonWriter writer, ImmutableArray<RawGeoServicesFeature> items, RawAttributeSelection selection, bool returnGeometry)
    {
        writer.WriteStartArray("features");
        using var attributes = new RawPointAttributeWriter(writer, selection);
        foreach (var feature in items)
        {
            writer.WriteStartObject();
            attributes.Write(feature);

            if (returnGeometry)
            {
                if (feature.X.HasValue && feature.Y.HasValue &&
                    double.IsFinite(feature.X.Value) && double.IsFinite(feature.Y.Value))
                {
                    writer.WriteStartObject("geometry"u8);
                    writer.WriteNumber("x"u8, feature.X.Value);
                    writer.WriteNumber("y"u8, feature.Y.Value);
                    writer.WriteEndObject();
                }
                else
                {
                    writer.WriteNull("geometry"u8);
                }
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static int EstimateRawGeoServicesPointPayloadCapacity(
        PagedQueryResult<RawGeoServicesFeature> result,
        GeoServicesFieldInfo[] queryFields)
    {
        const int MinimumCapacity = PooledByteBuffer.DefaultInitialCapacity;
        const int FixedPayloadOverhead = 512;
        const int FieldOverhead = 128;
        const int FeatureOverhead = 96;

        long estimated = FixedPayloadOverhead + (queryFields.Length * FieldOverhead);
        foreach (var feature in result.Items)
        {
            var length = feature.Utf8Attributes.IsEmpty ? feature.AttributesJson?.Length ?? 32 : feature.Utf8Attributes.Length;
            estimated += length + FeatureOverhead;
        }

        return estimated >= int.MaxValue
            ? int.MaxValue
            : Math.Max(MinimumCapacity, (int)estimated);
    }

    public async Task<byte[]?> QueryFlatGeobufWithValidationAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken)
        => await QueryFlatGeobufWithValidationAsync(
            _featureReader,
            layerId,
            query,
            cancellationToken).ConfigureAwait(false);

    private static async Task<byte[]?> QueryFlatGeobufWithValidationAsync(
        IFeatureReader reader,
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken)
    {
        try
        {
            return await reader.QueryFlatGeobufAsync(layerId, query, cancellationToken);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException("Invalid query.", ex);
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException("Invalid query format.", ex);
        }
    }

    public async Task<byte[]?> QueryGeobufWithValidationAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken)
        => await QueryGeobufWithValidationAsync(
            _featureReader,
            layerId,
            query,
            cancellationToken).ConfigureAwait(false);

    private static async Task<byte[]?> QueryGeobufWithValidationAsync(
        IFeatureReader reader,
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken)
    {
        try
        {
            if (reader is not IGeobufFeatureStore geobufFeatureStore)
            {
                throw new InvalidOperationException("Geobuf output is not supported by the configured feature store.");
            }

            return await geobufFeatureStore.QueryGeobufAsync(layerId, query, cancellationToken);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException("Invalid query.", ex);
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException("Invalid query format.", ex);
        }
    }

    private static PreparedFeatureStream PrepareFeatureStream(
        IStreamingFeatureStore streamingFeatureStore,
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken)
    {
        if (!query.Limit.HasValue || query.Limit.Value == int.MaxValue)
        {
            return new PreparedFeatureStream(
                streamingFeatureStore.StreamFeaturesAsync(layerId, query, cancellationToken),
                HasMoreResults: static () => false);
        }

        // Stream pass-through with a limit+1 probe: yield up to `limit` features and
        // record whether an extra row was observed. The streaming formatters write
        // exceededTransferLimit AFTER the features array, so the flag is read only once
        // enumeration has completed — no need to buffer the page in memory (which would
        // defeat the streaming path's memory-pressure purpose, since a limit is
        // effectively always set by the default record count).
        var requestedLimit = Math.Max(0, query.Limit.Value);
        var probeLimit = checked(requestedLimit + 1);
        var probeQuery = query with { Limit = probeLimit };
        var probe = new LimitProbeState();

        return new PreparedFeatureStream(
            StreamWithLimitProbeAsync(
                streamingFeatureStore.StreamFeaturesAsync(layerId, probeQuery, cancellationToken),
                requestedLimit,
                probe,
                cancellationToken),
            () => probe.HasMoreResults);
    }

    private static async IAsyncEnumerable<Feature> StreamWithLimitProbeAsync(
        IAsyncEnumerable<Feature> source,
        int limit,
        LimitProbeState probe,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var yielded = 0;
        await foreach (var feature in source.WithCancellation(cancellationToken))
        {
            if (yielded >= limit)
            {
                probe.HasMoreResults = true;
                yield break;
            }

            yielded++;
            yield return feature;
        }
    }

    private sealed class LimitProbeState
    {
        public bool HasMoreResults;
    }

    private readonly record struct PreparedFeatureStream(
        IAsyncEnumerable<Feature> Features,
        Func<bool> HasMoreResults);

    public async Task StreamIdsAsync(
        int layerId,
        FeatureQuery query,
        string objectIdFieldName,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (_featureReader is IObjectIdStreamingReader streamingReader)
        {
            await StreamObjectIdsWithValidationAsync(
                streamingReader,
                new ObjectIdStreamRequest(
                    layerId,
                    query,
                    new ObjectIdResponse
                    {
                        ObjectIdFieldName = objectIdFieldName,
                        Context = context,
                        CancellationToken = cancellationToken
                    })).ConfigureAwait(false);
            return;
        }

        var bounded = await QueryObjectIdsWithLimitProbeAsync(
            _featureReader,
            new ObjectIdProbeQuery(layerId, query),
            cancellationToken).ConfigureAwait(false);
        await WriteObjectIdsAsync(bounded, objectIdFieldName, context, cancellationToken).ConfigureAwait(false);
    }

    private static Task WriteObjectIdsAsync(
        BoundedObjectIds objectIds,
        string objectIdFieldName,
        HttpContext context,
        CancellationToken cancellationToken)
        => WriteObjectIdsAsync(
            objectIds.ObjectIds.IsDefault ? [] : objectIds.ObjectIds,
            remainingIds: null,
            new ObjectIdResponse
            {
                ObjectIdFieldName = objectIdFieldName,
                Context = context,
                CancellationToken = cancellationToken,
                ExceededTransferLimit = objectIds.ExceededTransferLimit
            });

    private static bool ShouldUsePagedQuery(FeatureQuery query)
        => query.Limit is >= 0 and < int.MaxValue;

    private static long GetLowerBoundTotalCount(int itemCount, bool hasMoreResults)
        => hasMoreResults ? itemCount + 1L : itemCount;
}

internal readonly record struct BoundedObjectIds(ImmutableArray<long> ObjectIds, bool ExceededTransferLimit);

internal readonly record struct V2LayerQueryTarget
{
    public required MetadataV2Service Service { get; init; }
    public required MetadataV2Object Resource { get; init; }
    public required MetadataV2Layer Publication { get; init; }
    public required int StorageLayerId { get; init; }
}

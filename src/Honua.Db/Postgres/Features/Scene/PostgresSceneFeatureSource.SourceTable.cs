// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FeatureStore.Services;

namespace Honua.Db.Postgres.Features.Scene;

// A layer published from a customer's table is read from that table as it is now. The server's features
// table holds only the copy taken at publish.
internal sealed partial class PostgresSceneFeatureSource
{
    private const int SceneSrid = 4326;

    public FeatureProviderQueryRouter? Router { get; init; }

    private static bool IsSourceBacked(SceneSourceLayer layer)
        => layer.Snapshot is { } snapshot
            && (layer.StorageBinding is { } binding
                ? !FeatureStorageMapping.IsServerManagedTable(layer.Resource, binding)
                : StorageLayerFeatureReaders.IsPublicationSourceBacked(snapshot, layer.StorageLayerId, layer.PublishedLayer));

    private async IAsyncEnumerable<SceneFeature> StreamSourceTableAsync(
        SceneSourceLayer layer,
        List<MetadataV2Field> attributeFields,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Resolve resource and published-layer filters first so parser failures omit filter text
        // and source-backed reads apply publication filters without a validated request snapshot.
        var combinedFilter = ResolveCombinedPermanentFilter(layer);

        var sourceStream = await ResolveSourceStreamAsync(layer, cancellationToken).ConfigureAwait(false);
        var query = BuildSourceQuery(layer.Resource, attributeFields, combinedFilter);
        await foreach (var feature in LayerDefinitionFilterScope
            .PushForStream(
                layer.PublishedLayer,
                () => sourceStream.StreamFeaturesAsync(layer.StorageLayerId, query, cancellationToken))
            .ConfigureAwait(false))
        {
            if (feature.Geometry is { } wkb && WkbGeometryReader.Parse(wkb) is { } geometry)
            {
                yield return new SceneFeature
                {
                    Id = feature.Id,
                    Geometry = geometry,
                    Attributes = attributeFields.ToDictionary(
                        field => field.Name,
                        field => ResolveAttributeValue(
                            field.Name, feature.Attributes.GetValueOrDefault(field.Name), feature.Id, _documentStoreKeyField),
                        StringComparer.Ordinal)
                };
            }
        }
    }

    private async Task<IStreamingFeatureStore> ResolveSourceStreamAsync(
        SceneSourceLayer layer,
        CancellationToken cancellationToken)
    {
        var sourceReader = Router is null
            ? null
            : await Router.ResolveSourceReaderAsync(layer.Snapshot!, layer.StorageLayerId, cancellationToken).ConfigureAwait(false);
        return sourceReader as IStreamingFeatureStore
            ?? throw new ValidationException(
                $"{SceneGenerationErrorCodes.SourceTableUnreadable}: Layer {layer.StorageLayerId} is published from a source table " +
                "that scene generation cannot read: the layer is not published in a service, or its data provider does not stream features.");
    }

    internal static FeatureQuery BuildSourceQuery(
        MetadataV2Object resource,
        List<MetadataV2Field> attributeFields,
        SqlFragment? sqlFilter = null)
        => new()
        {
            SqlFilter = sqlFilter,
            OutFields = attributeFields.Select(static field => field.Name).ToImmutableArray(),
            ExcludeAttributes = attributeFields.Count == 0,
            IncludeZ = true,
            OutputSrid = SceneSrid,
            OutputDatumTransformation = resource.ReadSrid() is { } layerSrid
                ? DatumOutputSelection.Resolve(DatumCatalog.Shared, layerSrid, SceneSrid)
                : null
        };
}

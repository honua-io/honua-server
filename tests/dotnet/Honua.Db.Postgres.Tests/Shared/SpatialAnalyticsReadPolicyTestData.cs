// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.SpatialAnalytics.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FeatureStore;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.SpatialAnalytics;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.ObjectPool;
using NSubstitute;
using FeatureStoreStringBuilderPooledObjectPolicy = Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy;

namespace Honua.Db.Postgres.Tests.Features.SpatialAnalytics;

internal static class SpatialAnalyticsReadPolicyTestData
{
    internal const int TargetLayerId = 7;
    internal const int JoinLayerId = 9;

    internal static ClusterQuery KMeans()
        => new() { Algorithm = ClusterAlgorithm.KMeans, K = 2, MaxInputFeatures = 100 };

    internal static BufferAggregateQuery Buffer()
        => new() { Distance = 10d, Unit = DistanceUnit.Meters, Dissolve = true, MaxInputFeatures = 100 };

    internal static DensityQuery Density()
        => new() { Mode = DensityBinningMode.HexGrid, CellSizeMeters = 100d, MaxInputFeatures = 100 };

    internal static SpatialJoinQuery Join()
        => new() { JoinLayerId = JoinLayerId, Predicate = SpatialJoinPredicate.Intersects, MaxInputFeatures = 100 };

    internal static StatisticDefinition Sum(string field)
        => new()
        {
            StatisticType = StatisticType.Sum,
            OnStatisticField = field,
            OutStatisticFieldName = "total"
        };

    internal static FeatureQueryBuilder CreateQueryBuilder(string? schemaName = null)
    {
        var pool = new DefaultObjectPoolProvider().Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        return schemaName is null
            ? new FeatureQueryBuilder(pool, new GeometryProcessor())
            : new FeatureQueryBuilder(pool, new GeometryProcessor(), schemaName);
    }

    internal sealed class Harness
    {
        private readonly RecordingFeatureDataAccess _dataAccess = new();
        private readonly IRowLevelSecurityFilterSource _rowPolicies = Substitute.For<IRowLevelSecurityFilterSource>();
        private readonly IFieldMaskSource _fieldMasks = Substitute.For<IFieldMaskSource>();
        private readonly Dictionary<int, MetadataV2Object> _resources;

        public Harness(string? schemaName = null, int? sourceBackedLayerId = null)
        {
            _resources = new Dictionary<int, MetadataV2Object>
            {
                [TargetLayerId] = CreateResource(TargetLayerId),
                [JoinLayerId] = CreateResource(JoinLayerId),
            };

            var bindings = _resources.Select(pair => pair.Key == sourceBackedLayerId
                ? CreateSourceBackedBinding($"binding-{pair.Key}", pair.Value, pair.Key)
                : CreateManagedBinding($"binding-{pair.Key}", pair.Value, pair.Key));
            var snapshot = new MetadataV2GraphSnapshot(
                new MetadataV2Graph { Revision = 1, Resources = [.. _resources.Values], StorageBindings = [.. bindings] },
                "\"analytics-read-policy\"",
                DateTimeOffset.UnixEpoch);

            InitializeDefaults();
            (FeatureStore, Reader) = BuildStores(schemaName, snapshot);
        }

        private Harness(
            MetadataV2GraphSnapshot snapshot,
            Dictionary<int, MetadataV2Object> resources,
            string? schemaName)
        {
            _resources = resources;
            InitializeDefaults();
            (FeatureStore, Reader) = BuildStores(schemaName, snapshot);
        }

        public static Harness ForSharedStorageLayerIdCollision(string? schemaName = null)
        {
            var managedTarget = CreateResource(TargetLayerId);
            var sourceTarget = CreateNamedResource("res-target-source", "layer-target-source");
            var managedJoin = CreateResource(JoinLayerId);
            var sourceJoin = CreateNamedResource("res-join-source", "layer-join-source");
            var managedTargetBinding = CreateManagedBinding("binding-7-managed", managedTarget, TargetLayerId);
            var sourceTargetBinding = CreateSourceBackedBinding("binding-7-source", sourceTarget, TargetLayerId);
            var managedJoinBinding = CreateManagedBinding("binding-9-managed", managedJoin, JoinLayerId);
            var sourceJoinBinding = CreateSourceBackedBinding("binding-9-source", sourceJoin, JoinLayerId);
            var managedTargetPub = CreatePublication("pub-7-managed", managedTargetBinding, 0);
            var sourceTargetPub = CreatePublication("pub-7-source", sourceTargetBinding, 1);
            var managedJoinPub = CreatePublication("pub-9-managed", managedJoinBinding, 2);
            var sourceJoinPub = CreatePublication("pub-9-source", sourceJoinBinding, 3);

            var snapshot = new MetadataV2GraphSnapshot(
                new MetadataV2Graph
                {
                    Revision = 1,
                    Services = [new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc", Name = "svc" } }],
                    Resources = [managedTarget, sourceTarget, managedJoin, sourceJoin],
                    StorageBindings = [managedTargetBinding, sourceTargetBinding, managedJoinBinding, sourceJoinBinding],
                    Publications = [managedTargetPub, sourceTargetPub, managedJoinPub, sourceJoinPub],
                },
                "\"analytics-collision\"",
                DateTimeOffset.UnixEpoch);

            return new Harness(snapshot, new Dictionary<int, MetadataV2Object> { [TargetLayerId] = managedTarget, [JoinLayerId] = managedJoin }, schemaName)
            {
                ManagedTargetPublication = managedTargetPub,
                SourceBackedTargetPublication = sourceTargetPub,
                ManagedJoinPublication = managedJoinPub,
                SourceBackedJoinPublication = sourceJoinPub,
            };
        }

        public MetadataV2Layer? ManagedTargetPublication { get; init; }

        public MetadataV2Layer? SourceBackedTargetPublication { get; init; }

        public MetadataV2Layer? ManagedJoinPublication { get; init; }

        public MetadataV2Layer? SourceBackedJoinPublication { get; init; }

        private void InitializeDefaults()
        {
            _rowPolicies.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
                .Returns((SqlFragment?)null);
            _fieldMasks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
                .Returns(ImmutableArray<string>.Empty);
        }

        private (PostgresFeatureStoreRefactored, PostgresSpatialAnalyticsReader) BuildStores(
            string? schemaName, MetadataV2GraphSnapshot snapshot)
        {
            var cacheManager = Substitute.For<IFeatureCacheManager>();
            cacheManager.GetGeometryStorageTypeAsync(Arg.Any<CancellationToken>())
                .Returns(GeometryStorageType.Geometry);
            var provider = new FixedMetadataV2GraphProvider(snapshot);

            var featureStore = new PostgresFeatureStoreRefactored(
                CreateQueryBuilder(schemaName), _dataAccess, cacheManager,
                connectionProvider: null, dictionaryPool: null, connectionEncryptionService: null,
                v2Provider: provider, rlsFilterSource: _rowPolicies, fieldMaskSource: _fieldMasks);
            var reader = new PostgresSpatialAnalyticsReader(
                CreateQueryBuilder(schemaName), _dataAccess, cacheManager,
                provider, filterExpressionService: null, rlsFilterSource: _rowPolicies, fieldMaskSource: _fieldMasks);
            return (featureStore, reader);
        }

        private static MetadataV2StorageBinding CreateManagedBinding(
            string id, MetadataV2Object resource, int storageLayerId)
            => new()
            {
                Metadata = new MetadataV2ObjectMetadata { Id = id, Name = id },
                ResourceId = resource.Metadata.Id,
                StorageType = MetadataV2StorageType.RelationalTable,
                Locator = $"public.layer_{storageLayerId}",
                StorageLayerId = storageLayerId,
                Options = new Dictionary<string, JsonElement>(),
            };

        private static MetadataV2StorageBinding CreateSourceBackedBinding(
            string id, MetadataV2Object resource, int storageLayerId)
            => CreateManagedBinding(id, resource, storageLayerId) with
            {
                Options = new Dictionary<string, JsonElement>
                {
                    [FeatureStorageMapping.SourceBackedOption] = JsonSerializer.SerializeToElement(true),
                },
            };

        private static MetadataV2Layer CreatePublication(
            string id, MetadataV2StorageBinding binding, int layerIndex)
            => new()
            {
                Metadata = new MetadataV2ObjectMetadata { Id = id, Name = id },
                ServiceId = "svc",
                ResourceId = binding.ResourceId,
                StorageBindingId = binding.Metadata.Id,
                LayerIndex = layerIndex,
                IsPrimary = true,
            };

        private static MetadataV2Object CreateNamedResource(string id, string name)
            => new()
            {
                Metadata = new MetadataV2ObjectMetadata { Id = id, Name = name },
                Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                Spatial = new MetadataV2ObjectSpatial { StorageCrs = new MetadataV2SpatialReference { Srid = 4326 } },
            };

        public PostgresSpatialAnalyticsReader Reader { get; }

        public PostgresFeatureStoreRefactored FeatureStore { get; }

        public int TemporalReadCount => _dataAccess.TemporalReadCount;

        public string Sql => _dataAccess.Executed?.Sql ?? throw new InvalidOperationException("No query was executed.");

        public List<object> Parameters => _dataAccess.Executed?.WhereParameters ?? throw new InvalidOperationException("No query was executed.");

        public FeatureQuery ExecutedQuery => _dataAccess.ExecutedQuery ?? throw new InvalidOperationException("No query was executed.");

        public Harness WithRowPolicy(int layerId, string sql, params object?[] parameters)
        {
            _rowPolicies.ResolveAsync(_resources[layerId], Arg.Any<CancellationToken>())
                .Returns(new SqlFragment(sql, parameters));
            return this;
        }

        public Harness WithMaskedFields(int layerId, params string[] fields)
        {
            _fieldMasks.ResolveAsync(_resources[layerId], Arg.Any<CancellationToken>())
                .Returns([.. fields]);
            return this;
        }

        public void AssertNoDatabaseAccess()
            => _dataAccess.StatisticsCallCount.Should().Be(0);

        internal static MetadataV2Object CreateResource(int layerId)
            => new()
            {
                Metadata = new MetadataV2ObjectMetadata { Id = $"res-{layerId}", Name = $"layer-{layerId}" },
                Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                Spatial = new MetadataV2ObjectSpatial { StorageCrs = new MetadataV2SpatialReference { Srid = 4326 } },
            };
    }

    private sealed class RecordingFeatureDataAccess : IFeatureDataAccess
    {
        public ParameterizedQuery? Executed { get; private set; }

        public FeatureQuery? ExecutedQuery { get; private set; }

        public int StatisticsCallCount { get; private set; }

        public int TemporalReadCount { get; private set; }

        public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> ExecuteStatisticsQueryAsync(
            ParameterizedQuery query, FeatureQuery featureQuery, int layerId, CancellationToken cancellationToken)
        {
            StatisticsCallCount++;
            Executed = query;
            ExecutedQuery = featureQuery;
            return Task.FromResult(ImmutableArray<IReadOnlyDictionary<string, object?>>.Empty);
        }

        public Task<ImmutableArray<Feature>> ExecuteSelectQueryAsync(
            ParameterizedQuery query, FeatureQuery featureQuery, int layerId, CancellationToken cancellationToken)
            => Task.FromResult(ImmutableArray<Feature>.Empty);

        public Task<long> ExecuteCountQueryAsync(ParameterizedQuery query, FeatureQuery featureQuery, int layerId, CancellationToken cancellationToken)
            => Task.FromResult(0L);

        public Task<ImmutableArray<ProjectedPoint>> ExecuteSelectProjectedPointsAsync(
            ParameterizedQuery query, FeatureQuery featureQuery, int layerId, CancellationToken cancellationToken)
            => Task.FromResult(ImmutableArray<ProjectedPoint>.Empty);

        public Task<ImmutableArray<GmlFeature>> ExecuteSelectGmlQueryAsync(ParameterizedQuery query, FeatureQuery featureQuery, int layerId, CancellationToken cancellationToken)
            => Task.FromResult(ImmutableArray<GmlFeature>.Empty);

        public Task<ImmutableArray<EncodedGeoJsonFeature>> ExecuteSelectGeoJsonQueryAsync(
            ParameterizedQuery query, FeatureQuery featureQuery, int layerId, CancellationToken cancellationToken)
            => Task.FromResult(ImmutableArray<EncodedGeoJsonFeature>.Empty);

        public Task<ImmutableArray<RawGeoJsonFeature>> ExecuteSelectRawGeoJsonQueryAsync(
            ParameterizedQuery query, FeatureQuery featureQuery, int layerId, CancellationToken cancellationToken)
            => Task.FromResult(ImmutableArray<RawGeoJsonFeature>.Empty);

        public Task<ImmutableArray<KmlFeature>> ExecuteSelectKmlQueryAsync(
            ParameterizedQuery query, FeatureQuery featureQuery, int layerId, CancellationToken cancellationToken)
            => Task.FromResult(ImmutableArray<KmlFeature>.Empty);

        public Task<byte[]?> ExecuteSelectFlatGeobufQueryAsync(
            ParameterizedQuery query, FeatureQuery featureQuery, int layerId, CancellationToken cancellationToken)
            => Task.FromResult<byte[]?>(null);

        public Task<byte[]?> ExecuteSelectGeobufQueryAsync(
            ParameterizedQuery query, FeatureQuery featureQuery, int layerId, CancellationToken cancellationToken)
            => Task.FromResult<byte[]?>(null);

        public Task<ImmutableArray<long>> ExecuteSelectObjectIdsQueryAsync(
            ParameterizedQuery query, FeatureQuery featureQuery, int layerId, CancellationToken cancellationToken)
            => Task.FromResult(ImmutableArray<long>.Empty);

        public Task<QueryResult<Feature>> QueryRelatedAsync(int layerId, RelatedQuery query, CancellationToken cancellationToken)
            => Task.FromResult(QueryResult<Feature>.Empty());

        public Task<Feature> CreateFeatureAsync(int layerId, Feature feature, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<Feature> UpdateFeatureAsync(int layerId, Feature feature, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<bool> DeleteFeatureAsync(int layerId, long featureId, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<Feature?> GetFeatureAsync(int layerId, long featureId, CancellationToken cancellationToken)
            => Task.FromResult<Feature?>(null);

        public Task<FeatureExtent?> GetExtentAsync(int layerId, ParameterizedQuery? query, FeatureQuery featureQuery, CancellationToken cancellationToken)
            => Task.FromResult<FeatureExtent?>(null);

        public Task<TemporalExtentResult?> GetTemporalExtentAsync(int layerId, ParameterizedQuery? query, CancellationToken cancellationToken)
        {
            TemporalReadCount++;
            return Task.FromResult<TemporalExtentResult?>(TemporalExtentResult.Create(DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow));
        }

        public Task<byte[]?> GetMvtTileAsync(int layerId, ParameterizedQuery query, long maxTileSize, CancellationToken cancellationToken)
            => Task.FromResult<byte[]?>(null);

        public async IAsyncEnumerable<Feature> StreamFeaturesAsync(int layerId, ParameterizedQuery query, FeatureQuery featureQuery, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }

        public async IAsyncEnumerable<GmlFeature> StreamGmlFeaturesAsync(int layerId, ParameterizedQuery query, FeatureQuery featureQuery, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class FixedMetadataV2GraphProvider(MetadataV2GraphSnapshot snapshot) : IMetadataV2GraphProvider
    {
        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(snapshot);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(revision == snapshot.Revision ? snapshot : null);
    }
}

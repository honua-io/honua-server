// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Redshift.Features.FeatureStore;
using Honua.Db.Redshift.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Honua.Tests.ProviderUnitSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Redshift.Tests;

[Trait("Tier", "Fast")]
public sealed class RedshiftWave4Tests
{
    private const int TestLayerId = 10;
    private static readonly IReadOnlyList<string> _attributeColumns = ["name", "area", "type"];
    private static readonly byte[] _pointWkb = [0x01, 0x01, 0x00, 0x00, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    [UnitTest]
    public async Task ResolveConnectionStringAsync_MissingBoundConnectionWithRequiredId_FailsClosed()
    {
        var factory = new RedshiftConnectionFactory(
            Options.Create(new RedshiftOptions { ConnectionString = "Host=ambient;Database=ambient;" }));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            factory.ResolveConnectionStringAsync(
                new RedshiftConnectionTarget(Connection: null, RequiredConnectionId: "conn-deleted"),
                CancellationToken.None));

        Assert.Contains("conn-deleted", ex.Message, StringComparison.Ordinal);
    }

    [UnitTest]
    public async Task ResolveConnectionStringAsync_InactiveBoundConnection_FailsClosed()
    {
        var factory = new RedshiftConnectionFactory(
            Options.Create(new RedshiftOptions { ConnectionString = "Host=ambient;Database=ambient;" }));
        var connection = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.Redshift,
            IsActive = false,
            IsEncrypted = false,
            ConnectionString = "Host=bound;Database=bound;"
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            factory.ResolveConnectionStringAsync(new RedshiftConnectionTarget(connection), CancellationToken.None));

        Assert.Contains("inactive", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public async Task ResolveConnectionStringAsync_EncryptedOrSecretRefWithoutResolver_FailsClosed()
    {
        var factory = new RedshiftConnectionFactory(
            Options.Create(new RedshiftOptions { ConnectionString = "Host=ambient;Database=ambient;" }),
            connectionResolver: null);

        var encrypted = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.Redshift,
            IsActive = true,
            IsEncrypted = true,
            EncryptedConnectionString = [1, 2, 3]
        };
        var secretRef = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.Redshift,
            IsActive = true,
            SecretRef = "secrets/redshift-prod"
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            factory.ResolveConnectionStringAsync(new RedshiftConnectionTarget(encrypted), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            factory.ResolveConnectionStringAsync(new RedshiftConnectionTarget(secretRef), CancellationToken.None));
    }

    [UnitTest]
    public async Task ResolveConnectionStringAsync_ResolverReturnsEmpty_FailsClosed()
    {
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(string.Empty));
        var factory = new RedshiftConnectionFactory(
            Options.Create(new RedshiftOptions { ConnectionString = "Host=ambient;Database=ambient;" }),
            resolver);
        var connection = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.Redshift,
            IsActive = true,
            IsEncrypted = true
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            factory.ResolveConnectionStringAsync(new RedshiftConnectionTarget(connection), CancellationToken.None));
    }

    [UnitTest]
    public async Task BoundReader_OrphanedConnectionId_FailsClosedThroughFeatureStore()
    {
        var options = Options.Create(new RedshiftOptions { ConnectionString = "Host=ambient;Database=ambient;" });
        var factory = new RedshiftConnectionFactory(options);
        var dataAccess = new RedshiftFeatureDataAccess(factory, options, NullLogger<RedshiftFeatureDataAccess>.Instance);
        var store = new RedshiftFeatureStore(dataAccess, new LayerReadSecurityResolver(null, null, null, null));
        var fixture = new ParcelsLayerFixture(DataProviderNames.Redshift, "public.parcels") { LayerId = TestLayerId };
        var binding = fixture.CreateBinding(store, connection: null);
        var reader = store.CreateReaderForBinding(binding);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => reader.CountAsync(TestLayerId, new FeatureQuery()));
        Assert.Contains(binding.StorageBinding.ConnectionId!, ex.Message, StringComparison.Ordinal);
    }

    [UnitTest]
    public void FromStorage_WithLayerDiscriminatorColumn_ThrowsArgumentException()
    {
        var storage = new FeatureStorageMapping(
            TableName: "shared_parcels",
            SchemaName: "public",
            PrimaryKeyColumn: "id",
            GeometryColumn: "geom",
            StorageSrid: SpatialConstants.DefaultSrid,
            LayerDiscriminatorColumn: "layer_id",
            LayerDiscriminatorValue: TestLayerId);

        var ex = Assert.Throws<ArgumentException>(() => RedshiftLayerMapping.FromStorage(TestLayerId, storage));

        Assert.Contains("layer_id", ex.Message, StringComparison.Ordinal);
        Assert.Contains("shared-table discriminator", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public void BuildQueries_NonDefaultVersionContext_ThrowsNotSupported()
    {
        var mapping = CreateMapping();
        var branchVersion = new VersionContext { VersionId = Guid.NewGuid(), VersionName = "sde.edit_branch" };
        var query = new FeatureQuery
        {
            VersionContext = branchVersion,
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Count,
                OnStatisticField = "id",
                OutStatisticFieldName = "n"
            })
        };

        var ex = Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));
        Assert.Contains("sde.edit_branch", ex.Message, StringComparison.Ordinal);
        Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildCountQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildExtentQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildStatistics(mapping, query, _attributeColumns));

        var defaultResult = RedshiftFeatureQueryBuilder.BuildSelectQuery(mapping, query with { VersionContext = VersionContext.Default }, _attributeColumns);
        Assert.Contains("SELECT", defaultResult.Sql, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildQueries_DistinctTrue_ThrowsNotSupported()
    {
        var mapping = CreateMapping();
        var query = new FeatureQuery
        {
            Distinct = true,
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Count,
                OnStatisticField = "id",
                OutStatisticFieldName = "n"
            })
        };

        var ex = Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));
        Assert.Contains("Distinct", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildCountQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildExtentQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildStatistics(mapping, query, _attributeColumns));
    }

    [UnitTest]
    public async Task GetEstimatesAsync_NonSpatialTable_DoesNotBuildExtentOrLaunchSecondConnection()
    {
        var factory = new CountingSentinelConnectionFactory();
        var dataAccess = new RedshiftFeatureDataAccess(
            factory,
            Options.Create(new RedshiftOptions()),
            NullLogger<RedshiftFeatureDataAccess>.Instance);
        var store = new RedshiftFeatureStore(dataAccess, new LayerReadSecurityResolver(null, null, null, null));
        var binding = CreateNonSpatialBinding(store);
        var reader = store.CreateReaderForBinding(binding);

        // Non-spatial estimates must short-circuit before BuildExtentQuery (which would throw
        // InvalidOperationException) and invoke the connection factory only once for COUNT(*).
        await Assert.ThrowsAsync<CountingSentinelConnectionFactory.SentinelException>(
            () => reader.GetEstimatesAsync(TestLayerId, CancellationToken.None));

        Assert.Equal(1, factory.OpenCalls);
    }

    [UnitTest]
    public void FromStorage_GeographySrid_DefaultsTo4326AndRejectsNon4326()
    {
        var geographyOptions = new Dictionary<string, string> { [RedshiftProviderOptions.GeometryType] = "geography" };

        var defaulted = RedshiftLayerMapping.FromStorage(TestLayerId, new FeatureStorageMapping(
            TableName: "parcels",
            PrimaryKeyColumn: "id",
            GeometryColumn: "geog",
            StorageSrid: null,
            ProviderOptions: geographyOptions));
        Assert.Equal(SpatialConstants.DefaultSrid, defaulted.Srid);
        Assert.Equal(RedshiftGeometryColumnType.Geography, defaulted.GeometryColumnType);

        var ex = Assert.Throws<ArgumentException>(() => RedshiftLayerMapping.FromStorage(TestLayerId, new FeatureStorageMapping(
            TableName: "parcels",
            PrimaryKeyColumn: "id",
            GeometryColumn: "geog",
            StorageSrid: 3857,
            ProviderOptions: geographyOptions)));
        Assert.Contains("4326", ex.Message, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildSelectQuery_GeographySpatialFilterAndNullLayerSrid_EnforcesMatchingSrid()
    {
        var geogMapping = CreateMapping(geometryType: RedshiftGeometryColumnType.Geography, srid: 4326);
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(_pointWkb, SpatialRelationship.Intersects, srid: 4326)
        };

        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(geogMapping, query, _attributeColumns);
        Assert.Contains("ST_Intersects(ST_GeomFromWKB(ST_AsBinary(\"geom\"), 4326), ST_GeomFromWKB(@p0, 4326))", result.Sql, StringComparison.Ordinal);

        var unconfiguredSridMapping = CreateMapping(geometryType: RedshiftGeometryColumnType.Geometry, srid: null);
        var ex = Assert.Throws<NotSupportedException>(
            () => RedshiftFeatureQueryBuilder.BuildSelectQuery(unconfiguredSridMapping, query, _attributeColumns));
        Assert.Contains("no configured storage SRID", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static RedshiftLayerMapping CreateMapping(
        RedshiftGeometryColumnType geometryType = RedshiftGeometryColumnType.Geometry,
        int? srid = 4326)
        => new()
        {
            LayerId = TestLayerId,
            TableName = "parcels",
            SchemaName = "public",
            PrimaryKeyColumn = "id",
            GeometryColumn = "geom",
            Srid = srid,
            GeometryColumnType = geometryType
        };

    private static FeatureProviderBinding CreateNonSpatialBinding(RedshiftFeatureStore store)
    {
        var fixture = new ParcelsLayerFixture(DataProviderNames.Redshift, "public.attributes_only") { LayerId = TestLayerId };
        var binding = fixture.CreateBinding(store, connection: null);
        var nonSpatialStorage = binding.StorageMapping with { GeometryColumn = null, StorageSrid = null };
        return binding with { StorageMapping = nonSpatialStorage };
    }

    private sealed class CountingSentinelConnectionFactory : IRedshiftConnectionFactory
    {
        public int OpenCalls { get; private set; }

        public Task<NpgsqlConnection> OpenAsync(DataConnection? dataConnection, CancellationToken cancellationToken)
        {
            OpenCalls++;
            throw new SentinelException();
        }

        public sealed class SentinelException : Exception
        {
        }
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

internal static class NearestNeighborTestHarness
{
    public sealed class MappedReaderTarget
    {
        public required MetadataV2Object Resource { get; init; }
        public required string Table { get; init; }
        public required int Srid { get; init; }
    }

    public static PostgresStorageMappedFeatureReader CreateMappedReader(
        NpgsqlDataSource dataSource,
        MappedReaderTarget target)
        => new(CreateConnections(dataSource),
            new DefaultObjectPoolProvider().Create(new DefaultPooledObjectPolicy<Dictionary<string, object?>>()),
            target.Resource,
            new FeatureStorageMapping(target.Table, SchemaName: "public", PrimaryKeyColumn: "id", GeometryColumn: "geom", StorageSrid: target.Srid),
            connection: null, connectionEncryptionService: null, readSecurity: new(null, null, null, null));

    public static (FeatureQueryBuilder Builder, FeatureDataAccess Store) CreateManagedStore(NpgsqlDataSource dataSource)
    {
        var pools = new DefaultObjectPoolProvider();
        var geometry = new GeometryProcessor();
        var builder = new FeatureQueryBuilder(
            pools.Create(new Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy()), geometry, "public");
        var store = new FeatureDataAccess(new FeatureDataAccessDependencies(
            CreateConnections(dataSource),
            geometry,
            Substitute.For<IFeatureCacheManager>(),
            pools.Create(new DefaultPooledObjectPolicy<Dictionary<string, object?>>()),
            null,
            NullLogger<FeatureDataAccess>.Instance,
            null,
            null,
            null,
            "public"));
        return (builder, store);
    }

    private static IAdoNetDatabaseConnectionProvider CreateConnections(NpgsqlDataSource dataSource)
    {
        var connections = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        connections.OpenConnectionAsync(Arg.Any<CancellationToken>()).Returns(async call =>
            (DbConnection)await dataSource.OpenConnectionAsync(call.Arg<CancellationToken>()));
        return connections;
    }
}

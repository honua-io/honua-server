// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using NSubstitute;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.SqlServer.Queries.Filters;
using Honua.Db.SqlServer;
using Honua.Db.SqlServer.Features.FeatureStore;
using Honua.Db.SqlServer.Features.FeatureStore.Services;
using NetTopologySuite;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Honua.TestKit.Attributes;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Db.SqlServer.Tests;

[Trait("Category", "SqlServerIntegration")]
public sealed partial class SqlServerFeatureStoreIntegrationTests : IAsyncLifetime
{
    internal const string ConnectionEnvVar = "HONUA_SQLSERVER_TEST_CONNECTION";
    private const int LayerId = 1;

    private string? _connectionString;
    private string _tableName = null!;
    private SqlServerFeatureStore _provider = null!;
    private IFeatureReader _store = null!;

    public async Task InitializeAsync()
    {
        _connectionString = Environment.GetEnvironmentVariable(ConnectionEnvVar);
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            throw new InvalidOperationException($"Set {ConnectionEnvVar} to run SQL Server integration tests.");
        }

        _tableName = $"honua_sqlserver_test_{Guid.NewGuid():N}";

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await Execute(connection, $"""
            CREATE TABLE [dbo].[{_tableName}] (
                [objectid] bigint NOT NULL PRIMARY KEY,
                [name] nvarchar(100) NULL,
                [shape] geometry NULL
            )
            """);

        await Execute(connection, $"""
            INSERT INTO [dbo].[{_tableName}] ([objectid], [name], [shape])
            VALUES
                (1, 'Alpha', geometry::STGeomFromText('POINT(0 0)', 4326)),
                (2, 'Bravo', geometry::STGeomFromText('POINT(10 20)', 4326)),
                (3, 'Charlie', geometry::STGeomFromText('POINT(-5 5)', 4326))
            """);

        var options = Options.Create(new SqlServerOptions { ConnectionString = _connectionString });
        _reads = new CountingConnectionFactory(new SqlServerConnectionFactory(options));
        var dataAccess = new SqlServerFeatureDataAccess(
            _reads,
            options,
            NullLogger<SqlServerFeatureDataAccess>.Instance);

        _provider = new SqlServerFeatureStore(dataAccess, v2Provider: null, new LayerReadSecurityResolver(null, null, null, null),
            new FilterExpressionService(new FilterExpressionTranslator(new SqlServerFilterTranslator())));
        _store = _provider.CreateReaderForBinding(CreateBinding(_provider));
    }

    public async Task DisposeAsync()
    {
        if (!string.IsNullOrWhiteSpace(_connectionString) && !string.IsNullOrWhiteSpace(_tableName))
        {
            try
            {
                await using var connection = new SqlConnection(_connectionString);
                await connection.OpenAsync();
                await Execute(connection, $"DROP TABLE IF EXISTS [dbo].[{_tableName}]");
            }
            catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
            {
                // Best-effort cleanup; the test database may already have been dropped.
            }
        }
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task QueryAsync_NoFilter_ReturnsAllFeatures()
    {
        var result = await _store.QueryAsync(LayerId, new FeatureQuery());

        Assert.Equal(3, result.Items.Length);
        Assert.All(result.Items, f => Assert.NotNull(f.Geometry));
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task CountAsync_NoFilter_ReturnsTotalRowCount()
    {
        var count = await _store.CountAsync(LayerId, new FeatureQuery());

        Assert.Equal(3, count);
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task GetExtentAsync_ReturnsLayerEnvelope()
    {
        var extent = await _store.GetExtentAsync(LayerId);

        Assert.NotNull(extent);
        var extentValue = extent!.Value;
        Assert.Equal(-5, extentValue.MinX);
        Assert.Equal(0, extentValue.MinY);
        Assert.Equal(10, extentValue.MaxX);
        Assert.Equal(20, extentValue.MaxY);
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task QueryAsync_AttributeFilter_ReturnsMatching()
    {
        var result = await _store.QueryAsync(LayerId, new FeatureQuery { Where = "name = 'Alpha'" });

        Assert.Single(result.Items);
        Assert.Equal(1, result.Items[0].Id);
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task QueryAsync_GeoServicesEwkbBbox_ReturnsSubset()
    {
        var factory = NtsGeometryServices.Instance.CreateGeometryFactory(srid: 4326);
        var polygon = factory.CreatePolygon(
        [
            new Coordinate(-1, -1),
            new Coordinate(1, -1),
            new Coordinate(1, 1),
            new Coordinate(-1, 1),
            new Coordinate(-1, -1)
        ]);
        var bboxWkb = new WKBWriter(ByteOrder.LittleEndian, handleSRID: true).Write(polygon);
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(bboxWkb, SpatialRelationship.Intersects, srid: 4326)
        };

        var result = await _store.QueryAsync(LayerId, query);

        var feature = Assert.Single(result.Items);
        Assert.Equal(1, feature.Id);
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task QueryAsync_LimitMatchingTotalRows_ReportsNoMoreResults()
    {
        // Three rows are seeded; a limit equal to the row count must not falsely advertise more.
        var result = await _store.QueryAsync(LayerId, new FeatureQuery { Limit = 3 });

        Assert.Equal(3, result.Items.Length);
        Assert.False(result.HasMoreResults);
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task QueryAsync_LimitBelowTotalRows_ReportsMoreResults()
    {
        var result = await _store.QueryAsync(LayerId, new FeatureQuery { Limit = 2 });

        Assert.Equal(2, result.Items.Length);
        Assert.True(result.HasMoreResults);
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task ReadOperations_BoundPermanentFilter_OnlyObserveVisibleRows()
    {
        var binding = CreateBinding(_provider);
        var resource = binding.Resource with
        {
            PermanentFilter = new MetadataV2PermanentFilter { Expression = "name IN ('Alpha', 'Charlie') AND objectid < 3" }
        };
        var reader = _provider.CreateReaderForBinding(binding with { Resource = resource });
        var query = new FeatureQuery { ObjectIds = [1, 2, 3] };

        Assert.Null(await reader.GetAsync(LayerId, 2));
        Assert.Equal(1, (await reader.GetAsync(LayerId, 1))?.Id);
        Assert.Equal(1, Assert.Single((await reader.QueryAsync(LayerId, query)).Items).Id);
        Assert.Equal(1, Assert.Single(await reader.QueryObjectIdsAsync(LayerId, query)));
        Assert.Equal(1, await reader.CountAsync(LayerId, query));
        var estimates = await reader.GetEstimatesAsync(LayerId);
        Assert.Equal(1, estimates.EstimatedCount);
        var extent = await reader.GetExtentAsync(LayerId);
        Assert.Equal(0, extent!.Value.MaxX, precision: 6);
        Assert.Equal(extent, estimates.Extent);
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task ApplyEditsAsync_PartialBatch_EnforcesVisibilityBeforeAndAfterEveryMutation()
    {
        var writer = FilteredWriter();
        var batch = FeatureEditBatch.Create(operations:
        [
            FeatureEditOperation.Update(Row(2, "Alpha")),
            FeatureEditOperation.Delete(2),
            FeatureEditOperation.Update(Row(1, "Bravo")),
            FeatureEditOperation.Create(Row(4, "Bravo")),
            FeatureEditOperation.Create(Row(5, "Alpha")),
            FeatureEditOperation.Update(Row(5, "Charlie")),
            FeatureEditOperation.Delete(3)
        ]);
        var result = await writer.ApplyEditsAsync(LayerId, batch);

        Assert.Equal([false, true], result.CreateResults.Select(r => r.IsSuccess).ToArray());
        Assert.Equal([false, false, true], result.UpdateResults.Select(r => r.IsSuccess).ToArray());
        Assert.Equal([false, true], result.DeleteResults.Select(r => r.IsSuccess).ToArray());
        Assert.Equal("Alpha", (await _store.GetAsync(LayerId, 1))!.Value.Attributes["name"]);
        Assert.Equal("Bravo", (await _store.GetAsync(LayerId, 2))!.Value.Attributes["name"]);
        Assert.Null(await _store.GetAsync(LayerId, 3));
        Assert.Null(await _store.GetAsync(LayerId, 4));
        Assert.Equal("Charlie", (await _store.GetAsync(LayerId, 5))!.Value.Attributes["name"]);
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task BeginTransactionAsync_LaterBatchViolatesFilter_RollsBackEarlierBatch()
    {
        var writer = FilteredWriter();
        await using var transaction = await writer.BeginTransactionAsync();
        var initial = await transaction.ApplyEditsAsync(LayerId, FeatureEditBatch.Create(creates: [Row(4, "Alpha")]));
        Assert.True(initial.IsSuccess);
        var denied = await transaction.ApplyEditsAsync(LayerId, FeatureEditBatch.Create(
            deletes: [1, 2], rollbackOnFailure: true));
        Assert.True(denied.WasRolledBack);
        Assert.Null(await _store.GetAsync(LayerId, 4));
        Assert.Equal(3, await _store.CountAsync(LayerId, new FeatureQuery()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.CommitAsync());
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task BeginTransactionAsync_ExplicitCommitAndRollback_PersistOnlyCommittedRows()
    {
        var writer = FilteredWriter();
        await using (var transaction = await writer.BeginTransactionAsync())
        {
            Assert.True((await transaction.ApplyEditsAsync(LayerId, FeatureEditBatch.Create(creates: [Row(4, "Alpha")]))).IsSuccess);
            Assert.Equal(FeatureWriterTransactionCommitOutcome.Committed, await transaction.CommitAsync());
        }
        await using (var transaction = await writer.BeginTransactionAsync())
        {
            Assert.True((await transaction.ApplyEditsAsync(LayerId, FeatureEditBatch.Create(deletes: [4]))).IsSuccess);
            await transaction.RollbackAsync();
        }
        Assert.Equal("Alpha", (await _store.GetAsync(LayerId, 4))!.Value.Attributes["name"]);
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task BracketPattern_CannotReadOrEditSqlServerCharacterClassMatch()
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await Execute(connection, $"INSERT INTO [dbo].[{_tableName}] ([objectid], [name]) VALUES (4, '[A]lpha')");
        const string expression = "name LIKE '[A]lpha'";
        var reader = FilteredReader(expression);
        Assert.Equal(4, Assert.Single(await reader.QueryObjectIdsAsync(LayerId, new FeatureQuery())));
        var result = await FilteredWriter(expression).ApplyEditsAsync(LayerId, FeatureEditBatch.Create(
            updates: [Row(1, "[A]lpha")], deletes: [1, 4]));
        Assert.False(Assert.Single(result.UpdateResults).IsSuccess);
        Assert.Equal([false, true], result.DeleteResults.Select(r => r.IsSuccess).ToArray());
        Assert.Equal("Alpha", (await _store.GetAsync(LayerId, 1))!.Value.Attributes["name"]);
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task PermanentFilter_TextComparison_EnforcesOrdinalCaseAccentsAndTrailingSpaces()
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await Execute(connection, $"""
            INSERT INTO [dbo].[{_tableName}] ([objectid], [name])
            VALUES (4, N'alpha'), (5, N'Alpha '), (6, N'Álpha'), (7, N'Alpha' + NCHAR(9))
            """);
        foreach (var expression in new[] { "name = 'Alpha'", "name IN ('Alpha','absent')", "name LIKE 'Alpha'", "name <= 'Alpha'" })
        {
            var reader = FilteredReader(expression);
            Assert.Equal(1, Assert.Single(await reader.QueryObjectIdsAsync(LayerId, new FeatureQuery())));
            var result = await FilteredWriter(expression).ApplyEditsAsync(LayerId, FeatureEditBatch.Create(
                updates: [Row(4, "Alpha"), Row(1, "Alpha ")], deletes: [5, 6, 7]));
            Assert.All(result.UpdateResults, edit => Assert.False(edit.IsSuccess));
            Assert.All(result.DeleteResults, edit => Assert.False(edit.IsSuccess));
        }
        Assert.Equal(7, await _store.CountAsync(LayerId, new FeatureQuery()));
        Assert.Equal("Alpha", (await _store.GetAsync(LayerId, 1))!.Value.Attributes["name"]);
    }

    private IFeatureReader FilteredReader(string expression)
    {
        var binding = CreateBinding(_provider);
        return _provider.CreateReaderForBinding(binding with
        {
            Resource = binding.Resource with { PermanentFilter = new MetadataV2PermanentFilter { Expression = expression } }
        });
    }

    private static Feature Row(long id, string name)
        => Feature.Create(id, null, ImmutableDictionary<string, object?>.Empty.Add("name", name));

    private sealed record LayerSrids(int Storage, int? Advertised = null);

    private sealed record EditOptions(string? NameColumn = null, LayerSrids? Srids = null, string? SessionSql = null);

    private IFeatureWriter FilteredWriter(string expression = "name IN ('Alpha','Charlie')", EditOptions? edit = null)
    {
        var options = Options.Create(new SqlServerOptions { EnableTransactionalEditing = true });
        var connection = new DataConnection { Provider = DataProviderNames.SqlServer, SecretType = "aws", SecretRef = "aws:secretsmanager:test" };
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolvePrivateSqlServerSecretAsync(connection, Arg.Any<CancellationToken>()).Returns(_connectionString!);
        ISqlServerConnectionFactory factory = new SqlServerConnectionFactory(options, resolver);
        if (edit?.SessionSql is { } sql)
        {
            factory = new EditSessionFactory(factory, sql);
        }
        var access = new SqlServerFeatureDataAccess(factory, options,
            NullLogger<SqlServerFeatureDataAccess>.Instance)
        {
            HasPrivateSecretsEndpoint = () => true
        };
        var provider = new SqlServerFeatureStore(access, null, new LayerReadSecurityResolver(null, null, null, null),
            new FilterExpressionService(new FilterExpressionTranslator(new SqlServerFilterTranslator())));
        var binding = CreateBinding(provider, edit?.NameColumn, edit?.Srids);
        var resource = binding.Resource with { PermanentFilter = new MetadataV2PermanentFilter { Expression = expression } };
        return Assert.IsAssignableFrom<IFeatureWriter>(provider.CreateWriterForBinding(binding with { Connection = connection, Resource = resource }));
    }

    private static async Task Execute(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private FeatureProviderBinding CreateBinding(
        SqlServerFeatureStore provider, string? nameColumn = null, LayerSrids? srids = null)
    {
        var advertised = srids?.Advertised is int srid
            ? new MetadataV2SpatialReference { Srid = srid }
            : MetadataV2SpatialReference.Wgs84;
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-test", Name = "Test" },
            SpatialReference = advertised
        };
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-test", Name = "Test" },
            Type = MetadataV2ObjectType.FeatureDataset,
            StorageBindingIds = ["binding-test"],
            SchemaFields =
            [
                new MetadataV2Field
                {
                    Name = "objectid",
                    Type = MetadataV2FieldType.BigInteger,
                    Nullable = false,
                    SemanticRoles = ["id.primary"]
                },
                new MetadataV2Field { Name = "name", SourceColumn = nameColumn, Type = MetadataV2FieldType.String },
                new MetadataV2Field
                {
                    Name = "shape",
                    Type = MetadataV2FieldType.Geometry,
                    Nullable = false,
                    SemanticRoles = ["geometry.primary"]
                }
            ],
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = advertised,
                StorageCrs = srids is null ? null : new MetadataV2SpatialReference { Srid = srids.Storage },
                GeometryType = MetadataV2GeometryType.Point,
                PrimaryGeometryField = "shape"
            }
        };
        var storageBinding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "binding-test", Name = "binding-test" },
            ResourceId = resource.Metadata.Id,
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = $"dbo.{_tableName}",
            StorageLayerId = LayerId
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-test", Name = "Test" },
            ServiceId = service.Metadata.Id,
            ResourceId = resource.Metadata.Id,
            StorageBindingId = storageBinding.Metadata.Id,
            Identifier = new MetadataV2LayerIdentifier { Value = LayerId.ToString(System.Globalization.CultureInfo.InvariantCulture), IsNumeric = true }
        };

        return new FeatureProviderBinding(
            service,
            resource,
            publication,
            storageBinding,
            FeatureStorageMapping.FromMetadata(resource, storageBinding),
            LayerId,
            provider,
            Connection: null);
    }
}

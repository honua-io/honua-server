// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Reflection;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[Collection("Database")]
public sealed partial class PostgresStorageMappedFeatureReaderVersionIntegrationTests(PostgresFixture fixture) : IAsyncLifetime
{
    private readonly Guid _version = Guid.NewGuid();
    private readonly Guid _otherVersion = Guid.NewGuid();
    private string _schema = null!;
    private FeatureQuery Branch => new() { VersionContext = new VersionContext { VersionId = _version } };

    public async Task InitializeAsync()
    {
        _schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresStorageMappedFeatureReaderVersionIntegrationTests));
        // Use the owning production table/index DDL. Change tracking triggers are
        // unrelated to this read regression and require the replication fixture.
        foreach (var filename in new[] { "047_CreateGdbVersions.sql", "049_CreateVersionEdits.sql" })
        {
            var assembly = typeof(Program).Assembly;
            var name = assembly.GetManifestResourceNames().Single(item => item.EndsWith(filename, StringComparison.Ordinal));
            await using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            var ddl = await reader.ReadToEndAsync();
            var triggerStart = ddl.IndexOf("CREATE OR REPLACE FUNCTION", StringComparison.Ordinal);
            await fixture.ExecuteAsync(triggerStart < 0 ? ddl : ddl[..triggerStart]);
        }

        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.features (
                layer_id integer NOT NULL, objectid bigint NOT NULL,
                geometry geometry(Point,4326), attributes jsonb,
                PRIMARY KEY (layer_id,objectid));
            INSERT INTO {{_schema}}.features VALUES
                (1,1,ST_SetSRID(ST_MakePoint(1,1),4326),'{"count":1,"tenant":"a","secret":"base-one"}'),
                (1,2,ST_SetSRID(ST_MakePoint(2,2),4326),'{"count":2,"tenant":"a","secret":"base-two"}'),
                (1,3,ST_SetSRID(ST_MakePoint(3,3),4326),'{"count":3,"tenant":"b","secret":"base-three"}'),
                (2,1,ST_SetSRID(ST_MakePoint(90,90),4326),'{"count":900,"tenant":"a"}');
            INSERT INTO honua.gdb_versions (version_id,version_name,owner) VALUES
                ('{{_version}}','{{_version}}','mapped-reader-test'),
                ('{{_otherVersion}}','{{_otherVersion}}','mapped-reader-test');
            INSERT INTO honua.version_edits (version_id,layer_id,objectid,operation,geometry,attributes) VALUES
                ('{{_version}}',1,1,2,ST_SetSRID(ST_MakePoint(10,10),4326),'{"count":100,"tenant":"a","secret":"branch-one"}'),
                ('{{_version}}',1,2,3,NULL,NULL),
                ('{{_version}}',1,4,1,ST_SetSRID(ST_MakePoint(4,4),4326),'{"count":4,"tenant":"a","secret":"branch-four"}'),
                ('{{_version}}',2,3,3,NULL,NULL),
                ('{{_otherVersion}}',1,3,3,NULL,NULL);
            """);
    }

    public async Task DisposeAsync()
    {
        await fixture.ExecuteAsync($"DELETE FROM honua.gdb_versions WHERE version_id IN ('{_version}','{_otherVersion}');");
        await fixture.DropSchemaAsync(_schema);
    }

    [Fact]
    public async Task GetAsync_ExistingFeature_UsesSingleReadLease()
    {
        var provider = new FixtureConnectionProvider(fixture.ConnectionString);
        var reader = CreateReader(connectionProvider: provider);

        var feature = await reader.GetAsync(1, 1);

        feature.Should().NotBeNull();
        var actual = feature!.Value;
        actual.Id.Should().Be(1);
        Convert.ToInt64(actual.Attributes["count"], CultureInfo.InvariantCulture).Should().Be(1);
        provider.OpenCount.Should().Be(1, "an item lookup does not need a total-count query");
    }

    [Fact]
    public async Task GetAsync_MissingFeature_ReturnsNullWithSingleReadLease()
    {
        var provider = new FixtureConnectionProvider(fixture.ConnectionString);
        var reader = CreateReader(connectionProvider: provider);

        (await reader.GetAsync(1, 999)).Should().BeNull();

        provider.OpenCount.Should().Be(1);
    }

    [Fact]
    public async Task GetAsync_PreservesPermanentFilterRowSecurityAndFieldMasks()
    {
        var reader = CreateReader(secured: true);
        await fixture.ExecuteAsync($"UPDATE {_schema}.features SET attributes = attributes || '{{\"count\":100}}'::jsonb WHERE layer_id = 1 AND objectid = 2;");

        var visible = await reader.GetAsync(1, 1);

        visible.Should().NotBeNull();
        visible!.Value.Attributes.Should().NotContainKey("secret");
        (await reader.GetAsync(1, 2)).Should().BeNull("the permanent filter excludes this row");
        (await reader.GetAsync(1, 3)).Should().BeNull("row-level security excludes the other tenant");
    }

    [Fact]
    public async Task Query_OverlaysUpdateInsertDeleteWithoutChangingDefaultOrOtherLayers()
    {
        var reader = CreateReader();
        var branch = await reader.QueryAsync(1, Branch with { OrderBy = [new OrderByClause("objectid")] });
        branch.Items.Select(item => item.Id).Should().Equal(1L, 3L, 4L);
        branch.Items.Select(item => Convert.ToInt64(item.Attributes["count"], CultureInfo.InvariantCulture))
            .Should().Equal(100L, 3L, 4L);
        var baseline = await reader.QueryAsync(1, new FeatureQuery { OrderBy = [new OrderByClause("objectid")] });
        baseline.Items.Select(item => item.Id).Should().Equal(1L, 2L, 3L);
        baseline.Items.Select(item => Convert.ToInt64(item.Attributes["count"], CultureInfo.InvariantCulture))
            .Should().Equal(1L, 2L, 3L);
    }

    [Fact]
    public async Task SameShapedExternalFeaturesTable_DoesNotAdvertiseOrApplyManagedBranchDeltas()
    {
        // The fixture's isolated schema has a managed-shaped features table with
        // layer 1, object 1; honua.version_edits has a conflicting update for it.
        // A writer configured for honua.features must not treat this other schema
        // as its own table simply because sourceBacked is absent.
        var reader = CreateReader(managedFeatureSchema: "honua", sourceBacked: false);
        (await reader.SupportsBranchVersioningAsync()).Should().BeFalse();
        (await reader.SupportsManagedWritesAsync(1)).Should().BeFalse();

        var branchRead = () => reader.QueryAsync(1, Branch);
        await branchRead.Should().ThrowAsync<NotSupportedException>();

        var baseline = await reader.QueryAsync(1, new FeatureQuery
        {
            ObjectIds = [1],
            Limit = 1
        });
        baseline.Items.Should().ContainSingle();
        Convert.ToInt64(baseline.Items[0].Attributes["count"], CultureInfo.InvariantCulture).Should().Be(1L);
    }

    [Fact]
    public async Task UnqualifiedWriter_ResolvesManagedTableBeforeAdvertisingExternalBinding()
    {
        // No Database:Schema means the writer resolves unqualified features on its
        // connection. The isolated binding names a different same-shaped relation.
        var reader = CreateReader(managedFeatureSchema: "", sourceBacked: false);
        (await reader.SupportsBranchVersioningAsync()).Should().BeFalse();
        (await reader.SupportsManagedWritesAsync(1)).Should().BeFalse();
        var branchRead = () => reader.QueryAsync(1, Branch);
        await branchRead.Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task UnqualifiedBinding_UsesResolvedRelationIdentityForManagedBranchOverlay()
    {
        var externalSchema = await fixture.CreateIsolatedSchemaAsync("external_branch_binding");
        try
        {
            await fixture.ExecuteAsync($$"""
                CREATE TABLE {{externalSchema}}.features (
                    layer_id integer NOT NULL, objectid bigint NOT NULL,
                    geometry geometry(Point,4326), attributes jsonb,
                    PRIMARY KEY (layer_id,objectid));
                INSERT INTO {{externalSchema}}.features VALUES
                    (1,1,ST_SetSRID(ST_MakePoint(9,9),4326),'{"count":999,"tenant":"a"}');
                """);

            var managedPath = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
            {
                SearchPath = $"{_schema},{externalSchema},public"
            };
            var managedReader = CreateReader(unqualifiedMapping: true, connectionString: managedPath.ConnectionString);
            (await managedReader.SupportsBranchVersioningAsync()).Should().BeTrue();
            (await managedReader.SupportsManagedWritesAsync(1)).Should().BeTrue();
            (await managedReader.SupportsManagedWritesAsync(2)).Should().BeFalse();
            var managedBranch = await managedReader.QueryAsync(1, Branch with { ObjectIds = [1] });
            managedBranch.Items.Should().ContainSingle();
            Convert.ToInt64(managedBranch.Items[0].Attributes["count"], CultureInfo.InvariantCulture)
                .Should().Be(100L);

            var externalPath = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
            {
                SearchPath = $"{externalSchema},{_schema},public"
            };
            var externalReader = CreateReader(unqualifiedMapping: true, connectionString: externalPath.ConnectionString);
            (await externalReader.SupportsBranchVersioningAsync()).Should().BeFalse();
            (await externalReader.SupportsManagedWritesAsync(1)).Should().BeFalse();
            var branchRead = () => externalReader.QueryAsync(1, Branch);
            await branchRead.Should().ThrowAsync<NotSupportedException>();
            var baseline = await externalReader.QueryAsync(1, new FeatureQuery { ObjectIds = [1] });
            baseline.Items.Should().ContainSingle();
            Convert.ToInt64(baseline.Items[0].Attributes["count"], CultureInfo.InvariantCulture)
                .Should().Be(999L);
        }
        finally
        {
            await fixture.DropSchemaAsync(externalSchema);
        }
    }

    [Fact]
    public async Task CountIdsAndPages_ApplyFiltersToEffectiveBranchRows()
    {
        var reader = CreateReader();
        (await reader.CountAsync(1, Branch with { Where = "count >= 4" })).Should().Be(2);
        (await reader.QueryObjectIdsAsync(1, Branch with
        {
            Where = "count >= 4",
            OrderBy = [new OrderByClause("objectid")]
        })).Should().Equal(1L, 4L);
        var page = await reader.QueryPageAsync(1, Branch with
        {
            OrderBy = [new OrderByClause("objectid")],
            Offset = 1,
            Limit = 1
        });
        page.Items.Select(item => item.Id).Should().Equal(3L);
        page.HasMoreResults.Should().BeTrue();
        (await reader.QueryObjectIdsAsync(1, Branch with { ObjectIds = [2, 4] })).Should().Equal(4L);
    }

    [Fact]
    public async Task GetEstimates_AppliesReadFiltersOnceAndCountsRowsWithNullGeometry()
    {
        await fixture.ExecuteAsync($$"""
            INSERT INTO {{_schema}}.features VALUES
                (1,5,NULL,'{"count":5,"tenant":"a"}'),
                (1,6,ST_SetSRID(ST_MakePoint(60,60),4326),'{"count":60,"tenant":"a"}');
            """);
        var provider = new FixtureConnectionProvider(fixture.ConnectionString);
        var reader = CreateReader(secured: true, connectionProvider: provider);
        // Resolve any initial binding metadata before counting data connections.
        await reader.CountAsync(1, new FeatureQuery());
        var before = provider.OpenCount;

        var estimates = await reader.GetEstimatesAsync(1);
        provider.OpenCount.Should().Be(before + 1);
        estimates.EstimatedCount.Should().Be(3);
        estimates.Extent.Should().Be(FeatureExtent.Create(1, 1, 2, 2, 4326));

        await fixture.ExecuteAsync($"UPDATE {_schema}.features SET geometry = NULL WHERE layer_id = 1");
        var allNull = await reader.GetEstimatesAsync(1);
        allNull.EstimatedCount.Should().Be(3);
        allNull.Extent.Should().BeNull();

        await fixture.ExecuteAsync($"DELETE FROM {_schema}.features WHERE layer_id = 1");
        var empty = await reader.GetEstimatesAsync(1);
        empty.EstimatedCount.Should().Be(0);
        empty.Extent.Should().BeNull();
    }

    [Fact]
    public async Task ExtentAndStatistics_UseBranchGeometryAndAttributeImages()
    {
        var reader = CreateReader();
        var extent = await reader.GetExtentAsync(1, Branch);
        extent.Should().NotBeNull();
        var actualExtent = extent ?? throw new InvalidOperationException("The branch query must return an extent.");
        actualExtent.MinX.Should().Be(3);
        actualExtent.MaxX.Should().Be(10);
        var statistics = await reader.QueryStatisticsAsync(1, Branch with
        {
            GroupByFields = ["tenant"],
            OrderBy = [new OrderByClause("tenant")],
            OutStatistics = [new StatisticDefinition
            {
                StatisticType = StatisticType.Sum, OnStatisticField = "count", OutStatisticFieldName = "total"
            }]
        });
        statistics.Select(row => row["tenant"]).Should().Equal("a", "b");
        statistics.Select(row => Convert.ToInt64(row["total"], CultureInfo.InvariantCulture)).Should().Equal(104L, 3L);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NumericWhere_UsesDeclaredJsonTypeOnDefaultAndBranch(bool branch)
    {
        await fixture.ExecuteAsync($$"""
            INSERT INTO {{_schema}}.features (layer_id,objectid,attributes) VALUES
                (1,5,'{"count":"","tenant":"a"}'),(1,6,'{"count":null,"tenant":"a"}');
            """);
        var reader = CreateReader();
        var query = branch ? Branch : new FeatureQuery();
        (await reader.QueryObjectIdsAsync(1, query with { Where = "count >= 2" }))
            .Should().Equal(branch ? new long[] { 1, 3, 4 } : [2, 3]);
        (await reader.QueryObjectIdsAsync(1, query with { Where = "count IN (1,4,100)" }))
            .Should().Equal(branch ? new long[] { 1, 4 } : [1]);
        (await reader.QueryObjectIdsAsync(1, query with { Where = "count = '100'" }))
            .Should().Equal(branch ? new long[] { 1 } : []);
        (await reader.QueryObjectIdsAsync(1, query with { Where = "count IS NULL" })).Should().Equal(5L, 6L);
        (await reader.QueryObjectIdsAsync(1, query with { Where = "tenant = 'a' AND count LIKE '1%'" }))
            .Should().Equal(1L);
    }

    [Fact]
    public async Task EncodedAndTileQueries_DoNotResurrectDeletedBranchRows()
    {
        var reader = CreateReader();
        var deleted = Branch with { ObjectIds = [2] };
        var emptyFlatGeobuf = await reader.QueryFlatGeobufAsync(1, deleted);
        emptyFlatGeobuf.Should().NotBeNullOrEmpty();
        FlatGeobuf.NTS.FeatureCollectionConversions.Deserialize(emptyFlatGeobuf!).Should().BeEmpty();
        (await reader.QueryGeobufAsync(1, deleted)).Should().BeNull();
        (await reader.QueryFlatGeobufAsync(1, Branch with { ObjectIds = [4] })).Should().NotBeNullOrEmpty();
        (await reader.QueryGeobufAsync(1, Branch with { ObjectIds = [4] })).Should().NotBeNullOrEmpty();
        var tile = await reader.GetMvtTileAsync(1, 0, 0, 0, deleted,
            new TileOptions(), new TileLimits());
        tile.Should().BeNullOrEmpty();
        var inserted = await reader.GetMvtTileAsync(1, 0, 0, 0, Branch with { ObjectIds = [4] },
            new TileOptions(), new TileLimits());
        inserted.Should().NotBeNullOrEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Security_AppliesPermanentFilterRlsAndMasksToBothSources(bool branch)
    {
        var reader = CreateReader(secured: true);
        var query = branch ? Branch : new FeatureQuery();
        var result = await reader.QueryAsync(1, query);
        result.Items.Select(item => item.Id).Should().Equal(branch ? new long[] { 4 } : [1, 2]);
        result.Items.Should().OnlyContain(item => !item.Attributes.ContainsKey("secret"));
        var encoded = await reader.QueryFlatGeobufAsync(1, query);
        encoded.Should().NotBeNullOrEmpty();
        var encodedRows = FlatGeobuf.NTS.FeatureCollectionConversions.Deserialize(encoded!).ToArray();
        encodedRows.Select(item => Convert.ToInt64(item.Attributes["objectid"], CultureInfo.InvariantCulture))
            .Order().Should().Equal(branch ? new long[] { 4 } : [1, 2]);
        encodedRows.Should().OnlyContain(item => !item.Attributes.Exists("secret"));
        using var encodedStream = new MemoryStream(encoded!);
        var encodedHeader = FlatGeobuf.Helpers.ReadHeader(encodedStream);
        Enumerable.Range(0, encodedHeader.ColumnsLength).Select(index => encodedHeader.Columns(index)?.Name)
            .Should().NotContain("secret");
        (await reader.CountAsync(1, query)).Should().Be(branch ? 1 : 2);
        (await reader.QueryObjectIdsAsync(1, query)).Should().Equal(branch ? new long[] { 4 } : [1, 2]);
        var act = () => reader.QueryAsync(1, query with { Where = "secret = 'branch-four'" });
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task ExternalTableMapping_RejectsBranchInsteadOfReturningDefault()
    {
        var reader = CreateReader(externalTable: true);
        await Assert.ThrowsAsync<NotSupportedException>(() => reader.QueryAsync(1, Branch));
        await Assert.ThrowsAsync<NotSupportedException>(() => reader.CountAsync(1, Branch));
        await Assert.ThrowsAsync<NotSupportedException>(() => reader.QueryObjectIdsAsync(1, Branch));
        await Assert.ThrowsAsync<NotSupportedException>(() => reader.QueryFlatGeobufAsync(1, Branch));
        await Assert.ThrowsAsync<NotSupportedException>(() => reader.QueryGeobufAsync(1, Branch));
    }

    [Fact]
    public async Task ExternalConnection_RejectsBranchBeforeOpeningTheOtherDatabase()
    {
        var external = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = "not_the_managed_database" };
        var reader = CreateReader(connection: new DataConnection
        {
            Id = "external-version-test",
            ConnectionString = external.ConnectionString,
            IsEncrypted = false
        });
        var act = () => reader.QueryAsync(1, Branch);
        (await act.Should().ThrowAsync<NotSupportedException>()).Which.Message.Should().Contain("external database connection");
    }

    [Fact]
    public void ExplicitDefault_LeavesSqlAndParameterOrderingUnchanged()
    {
        var reader = CreateReader();
        var method = typeof(PostgresStorageMappedFeatureReader).GetMethod("BuildFeatureSelect", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var query = new FeatureQuery { Where = "count >= 2", OrderBy = [new OrderByClause("objectid")], Limit = 2 };
        var implicitSql = method.Invoke(reader, [query, false])!;
        var explicitSql = method.Invoke(reader, [query with { VersionContext = VersionContext.Default }, false])!;
        explicitSql.ToString().Should().Be(implicitSql.ToString()).And.NotContain("version_edits");
        var parameters = implicitSql.GetType().GetProperty("Parameters")!;
        ((IEnumerable<object?>)parameters.GetValue(explicitSql)!).Should()
            .Equal((IEnumerable<object?>)parameters.GetValue(implicitSql)!);
    }

    private Task AddForeignPartitionRowAsync()
        => fixture.ExecuteAsync($$"""
            INSERT INTO {{_schema}}.features VALUES (2,91,NULL,'{"count":91,"tenant":"a"}');
            """);

    private PostgresStorageMappedFeatureReader CreatePartitionReader(FeatureStorageMapping mapping, string managedSchema)
    {
        var pool = new DefaultObjectPoolProvider().Create(
            new Honua.Core.Features.Infrastructure.ServiceRegistration.DictionaryPooledObjectPolicy());
        return new PostgresStorageMappedFeatureReader(
            new FixtureConnectionProvider(fixture.ConnectionString),
            pool,
            new MetadataV2Object(),
            mapping,
            connection: null,
            connectionEncryptionService: null,
            readSecurity: new(null, null, null, null),
            managedFeatureSchema: managedSchema);
    }

    private PostgresStorageMappedFeatureReader CreateReader(bool secured = false, bool externalTable = false,
        DataConnection? connection = null, string? managedFeatureSchema = null, bool sourceBacked = true,
        bool unqualifiedMapping = false, string? connectionString = null,
        IAdoNetDatabaseConnectionProvider? connectionProvider = null)
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "branch-test", Name = "Branch test" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new() { Name = "objectid", Type = MetadataV2FieldType.BigInteger, SemanticRoles = ["id.primary"] },
                new() { Name = "geometry", Type = MetadataV2FieldType.Geometry, SemanticRoles = ["geometry.primary"] },
                new() { Name = "count", Type = MetadataV2FieldType.Integer },
                new() { Name = "tenant", Type = MetadataV2FieldType.String },
                new() { Name = "secret", Type = MetadataV2FieldType.String }
            ],
            PermanentFilter = secured ? new MetadataV2PermanentFilter { Expression = "count < 50" } : null
        };
        var filters = Substitute.For<IFilterExpressionService>();
        var expression = new Literal(true, LiteralType.Boolean);
        filters.ParseAndNormalize(FilterLanguage.GeoServicesSql, "count < 50", resource)
            .Returns(FilterParseResult.Success(expression));
        filters.Translate(expression, resource).Returns(FilterTranslationResult.Success(expression,
            new SqlFragment("(\"attributes\"->>'count')::integer < @p0", [50])));
        var rls = Substitute.For<IRowLevelSecurityFilterSource>();
        rls.ResolveAsync(resource, Arg.Any<CancellationToken>()).Returns(
            new SqlFragment("\"attributes\"->>'tenant' = @p0", ["a"]));
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(resource, Arg.Any<CancellationToken>()).Returns(["secret"]);
        var pool = new DefaultObjectPoolProvider().Create(
            new Honua.Core.Features.Infrastructure.ServiceRegistration.DictionaryPooledObjectPolicy());
        return new PostgresStorageMappedFeatureReader(connectionProvider ?? new FixtureConnectionProvider(connectionString ?? fixture.ConnectionString),
            pool, resource,
            new FeatureStorageMapping(externalTable ? "external_features" : "features",
                SchemaName: unqualifiedMapping ? null : _schema,
                GeometryColumn: "geometry", StorageSrid: 4326, AttributesColumn: "attributes",
                LayerDiscriminatorColumn: "layer_id", LayerDiscriminatorValue: 1,
                ProviderOptions: sourceBacked
                    ? new Dictionary<string, string> { [FeatureStorageMapping.SourceBackedOption] = "true" }
                    : new Dictionary<string, string>()),
            connection: connection, connectionEncryptionService: null, readSecurity: new(null, secured ? filters : null, secured ? rls : null, secured ? masks : null),
            filterExpressionService: secured ? filters : null,
            managedFeatureSchema: managedFeatureSchema ?? _schema);
    }

    private sealed class FixtureConnectionProvider(string connectionString) : IAdoNetDatabaseConnectionProvider
    {
        public int OpenCount { get; private set; }

        public string GetConnectionString() => connectionString;
        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        {
            var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            OpenCount++;
            return connection;
        }
        public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead, CancellationToken cancellationToken = default)
        {
            var connection = await OpenConnectionAsync(cancellationToken);
            return (connection, await connection.BeginTransactionAsync(isolationLevel, cancellationToken));
        }
        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default) => operation();
        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default) => operation();
    }
}

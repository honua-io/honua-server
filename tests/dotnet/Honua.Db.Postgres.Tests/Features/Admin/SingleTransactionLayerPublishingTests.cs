// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Postgres.Features.Admin;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Metadata;
using Honua.Db.Postgres.Tests.Features.Raster;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Admin;

[Collection("Database")]
public sealed partial class SingleTransactionLayerPublishingTests(PostgresFixture fixture) : IAsyncLifetime
{
    private readonly string _environment = $"single_tx_{Guid.NewGuid():N}";
    private readonly string _serviceName = $"single_tx_svc_{Guid.NewGuid():N}";
    private readonly string _otherServiceName = $"single_tx_other_{Guid.NewGuid():N}";
    private readonly List<int> _seededLayerIds = [];
    private string _schema = null!;

    public async Task InitializeAsync()
    {
        _schema = await fixture.CreateIsolatedSchemaAsync("SingleTxPublish");
        var seed = await File.ReadAllTextAsync(RepositoryPaths.Resolve("tests", "seed", "base-schema.sql"));
        await fixture.ApplyGlobalSeedSqlAsync($"SET search_path TO honua, public;\n{seed}");
        await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, "honua");
        await fixture.ExecuteAsync($"""
            CREATE TABLE "{_schema}".parcels (
                id integer PRIMARY KEY,
                name text NOT NULL,
                geom geometry(Point, 4326)
            );
            INSERT INTO "{_schema}".parcels VALUES
                (1, 'Parcel A', ST_SetSRID(ST_MakePoint(-157.858, 21.306), 4326)),
                (2, 'Parcel B', ST_SetSRID(ST_MakePoint(-157.850, 21.310), 4326));
            """);
    }

    public async Task DisposeAsync()
    {
        await fixture.ApplyGlobalSeedSqlAsync("""
            DELETE FROM honua.layer_fields
            WHERE layer_id IN (SELECT layer_id FROM honua.service_layers WHERE service_name IN (@serviceName, @otherServiceName));
            DELETE FROM honua.service_layers WHERE service_name IN (@serviceName, @otherServiceName);
            DELETE FROM honua.layers
            WHERE table_schema = @schema;
            DELETE FROM honua.services WHERE service_name IN (@serviceName, @otherServiceName);
            DELETE FROM honua.metadata_v2_current WHERE environment = @environment;
            DELETE FROM honua.metadata_v2_snapshots WHERE environment = @environment;
            DELETE FROM honua.features WHERE layer_id = ANY(@seededLayerIds);
            DELETE FROM honua.unpublished_layer_copies WHERE layer_id = ANY(@seededLayerIds);
            """, command =>
        {
            command.Parameters.AddWithValue("serviceName", _serviceName);
            command.Parameters.AddWithValue("otherServiceName", _otherServiceName);
            command.Parameters.AddWithValue("schema", _schema);
            command.Parameters.AddWithValue("environment", _environment);
            command.Parameters.AddWithValue("seededLayerIds", _seededLayerIds.ToArray());
        });
        await fixture.DropSchemaAsync(_schema);
    }

    [IntegrationTest]
    public async Task PublishLayerAsync_WritesLayerRowsAndMetadataGraphInOneTransaction()
    {
        var (publisher, _) = CreatePublisher();
        var generationBefore = await ReadConfigurationGenerationAsync();

        var published = await publisher.PublishLayerAsync(ConnectionString(), new LayerPublishRequest
        {
            Schema = _schema,
            Table = "parcels",
            LayerName = "Parcels",
            ServiceName = _serviceName,
            PrimaryKey = "id",
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            Enabled = true
        });

        var layerXmin = await ReadScalarStringAsync(
            "SELECT xmin::text FROM honua.layers WHERE layer_id = @layerId",
            command => command.Parameters.AddWithValue("layerId", published.StorageLayerId));
        var serviceLayerXmin = await ReadScalarStringAsync(
            "SELECT xmin::text FROM honua.service_layers WHERE service_name = @serviceName AND layer_id = @layerId",
            command =>
            {
                command.Parameters.AddWithValue("serviceName", _serviceName);
                command.Parameters.AddWithValue("layerId", published.StorageLayerId);
            });
        var metadataXmin = await ReadScalarStringAsync(
            "SELECT xmin::text FROM honua.metadata_v2_current WHERE environment = @environment",
            command => command.Parameters.AddWithValue("environment", _environment));

        layerXmin.Should().NotBeNullOrWhiteSpace();
        serviceLayerXmin.Should().Be(layerXmin, "service_layers and layers must commit in the same transaction");
        metadataXmin.Should().Be(layerXmin, "metadata_v2_current and layers must commit in one atomic transaction");

        var generationAfter = await ReadConfigurationGenerationAsync();
        generationAfter.Should().BeGreaterThan(generationBefore);
    }

    [IntegrationTest]
    public async Task PublishLayerAsync_FirstSaveWithAPublicName_PublishesTheServiceUnderIt()
    {
        var (publisher, graphStore) = CreatePublisher();

        await publisher.PublishLayerAsync(ConnectionString(), ParcelsRequest(publicName: _serviceName));

        var service = (await graphStore.GetCurrentAsync()).Graph.Services.Single(service => service.Metadata.Name == _serviceName);
        service.EffectivePublicName.Should().Be(_serviceName);
    }

    [IntegrationTest]
    public async Task PublishLayerAsync_WhenPublicationScopeIsStale_RollsBackLayerAndServiceRowsAtomically()
    {
        var (publisher, _) = CreatePublisher();
        var generationBefore = await ReadConfigurationGenerationAsync();

        var act = () => publisher.PublishLayerAsync(ConnectionString(), new LayerPublishRequest
        {
            Schema = _schema,
            Table = "parcels",
            LayerName = "Parcels",
            ServiceName = _serviceName,
            PrimaryKey = "id",
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            Enabled = true,
            ExpectedPublicationScope = "stale"
        });

        await act.Should().ThrowAsync<LayerPublishingException>()
            .Where(ex => ex.ErrorKind == LayerPublishingErrorKind.Conflict);
        await AssertNothingPublishedAsync(generationBefore);
    }

    [IntegrationTest]
    public async Task PublishLayerAsync_WhenCommitFailsAfterTheGraphIsWritten_LeavesNeitherLayerRowsNorGraph()
    {
        var (publisher, _) = CreatePublisher();
        var generationBefore = await ReadConfigurationGenerationAsync();
        var lastLayerId = await ReadScalarLongAsync("SELECT last_value FROM honua.layers_layer_id_seq", _ => { });
        var trigger = $"reject_commit_{Guid.NewGuid():N}";
        await fixture.ApplyGlobalSeedSqlAsync($"""
            CREATE FUNCTION honua.{trigger}() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'commit rejected after the metadata graph was written';
            END;
            $$;
            CREATE CONSTRAINT TRIGGER {trigger} AFTER INSERT ON honua.service_layers
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
                WHEN (NEW.service_name = '{_serviceName}')
                EXECUTE FUNCTION honua.{trigger}();
            """, _ => { });
        try
        {
            var act = () => publisher.PublishLayerAsync(ConnectionString(), ParcelsRequest());

            await act.Should().ThrowAsync<PostgresException>()
                .Where(ex => ex.MessageText.Contains("commit rejected", StringComparison.Ordinal));
        }
        finally
        {
            await fixture.ApplyGlobalSeedSqlAsync($"""
                DROP TRIGGER {trigger} ON honua.service_layers;
                DROP FUNCTION honua.{trigger}();
                """, _ => { });
        }

        await AssertNothingPublishedAsync(generationBefore);
        (await ReadScalarLongAsync(
            "SELECT COUNT(*) FROM honua.features WHERE layer_id > @lastLayerId",
            command => command.Parameters.AddWithValue("lastLayerId", lastLayerId))).Should().Be(0, "the copied rows are removed");
    }

    [IntegrationTest]
    public async Task PublishLayerAsync_CatalogChangesWhileRowsCopy_CopiesOnceAndPublishes()
    {
        var (publisher, _) = CreatePublisher();
        await fixture.ExecuteAsync($"""
            CREATE TABLE "{_schema}".landmarks (id integer PRIMARY KEY, name text NOT NULL, geom geometry(Point, 4326));
            INSERT INTO "{_schema}".landmarks VALUES (1, 'Landmark', ST_SetSRID(ST_MakePoint(-157.86, 21.30), 4326));
            """);
        var other = await publisher.PublishLayerAsync(ConnectionString(), new LayerPublishRequest
        {
            Schema = _schema,
            Table = "landmarks",
            LayerName = "Landmarks",
            ServiceName = _otherServiceName,
            PrimaryKey = "id",
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            Enabled = true
        });
        var progress = new CatalogChangingProgress(enabled => publisher.SetLayerEnabledAsync(
            ConnectionString(), other.StorageLayerId, _otherServiceName, enabled));

        PublishedLayerSummary published;
        using (LayerSnapshotProgressScope.Begin(progress))
        {
            published = await publisher.PublishLayerAsync(ConnectionString(), ParcelsRequest());
        }

        progress.CatalogChanges.Should().BeGreaterThan(0, "another layer was toggled while the rows were copied");
        progress.RowsMaterialized.Should().BeInAscendingOrder().And.HaveElementAt(progress.RowsMaterialized.Count - 1, 2);
        published.StorageLayerId.Should().Be(other.StorageLayerId + 1, "the rows were copied under one reserved layer id");
        (await CountFeatureRowsAsync(published.StorageLayerId)).Should().Be(2);
    }

    [IntegrationTest]
    public async Task PublishLayerAsync_WhenTheGraphStoreCannotShareTheTransaction_RefusesBeforeWritingTheGraph()
    {
        var (_, realStore) = CreatePublisher();
        var separateStore = new SeparateDatabaseGraphStore(realStore);
        var publisher = CreatePublisher(separateStore);
        var generationBefore = await ReadConfigurationGenerationAsync();

        var act = () => publisher.PublishLayerAsync(ConnectionString(), ParcelsRequest());

        await act.Should().ThrowAsync<LayerPublishingException>()
            .Where(ex => ex.ErrorKind == LayerPublishingErrorKind.Validation);
        separateStore.Saves.Should().Be(0);
        await AssertNothingPublishedAsync(generationBefore);
    }

    [IntegrationTest]
    public async Task LifecycleFieldRewriteAndExtentRefresh_CommitLayerRowsAndMetadataGraphInOneTransaction()
    {
        var (publisher, _) = CreatePublisher();
        var layerId = (await publisher.PublishLayerAsync(ConnectionString(), ParcelsRequest())).StorageLayerId;
        const string layerRow = "SELECT xmin::text FROM honua.layers WHERE layer_id = @layerId";

        await publisher.SetLayerEnabledAsync(ConnectionString(), layerId, _serviceName, false);
        (await CatalogTransactionAsync()).Should().Be(await LayerTransactionAsync(layerRow, layerId));

        await publisher.RewritePublishedLayerFieldsAsync(ConnectionString(), layerId, ParcelsRequest(["id", "name"]));
        (await CatalogTransactionAsync()).Should().Be(await LayerTransactionAsync(
            "SELECT xmin::text FROM honua.layer_fields WHERE layer_id = @layerId AND field_name = 'name'", layerId));

        await AddParcelOutsideTheExtentAsync();
        await publisher.RefreshLayerExtentsAsync(ConnectionString(), _serviceName);
        (await CatalogTransactionAsync()).Should().Be(await LayerTransactionAsync(layerRow, layerId));
    }

    [IntegrationTest]
    public async Task SetLayerEnabledAsync_WithoutServiceName_ChangesTheLayerInTheOneServicePublishingIt()
    {
        var (publisher, _) = CreatePublisher();
        var layerId = (await publisher.PublishLayerAsync(ConnectionString(), ParcelsRequest())).StorageLayerId;

        var disabled = await publisher.SetLayerEnabledAsync(ConnectionString(), layerId, serviceName: null, enabled: false);

        disabled.Should().NotBeNull();
        disabled!.Enabled.Should().BeFalse();
        disabled.ServiceName.Should().Be(_serviceName);
    }

    [IntegrationTest]
    public async Task SetLayerEnabledAsync_WithoutServiceNameForALayerInTwoServices_AsksForTheServiceName()
    {
        var (publisher, _) = CreatePublisher();
        var layerId = (await publisher.PublishLayerAsync(ConnectionString(), ParcelsRequest())).StorageLayerId;
        await publisher.LinkExistingLayerToServiceAsync(ConnectionString(), layerId, _otherServiceName, enabled: true);

        var act = () => publisher.SetLayerEnabledAsync(ConnectionString(), layerId, serviceName: null, enabled: false);

        (await act.Should().ThrowAsync<LayerPublishingException>())
            .Which.Message.Should().Contain("serviceName");
    }

    [IntegrationTest]
    public async Task RefreshLayerExtentsAsync_ExtentUnchanged_WritesNothing()
    {
        var (publisher, _) = CreatePublisher();
        var layerId = (await publisher.PublishLayerAsync(ConnectionString(), ParcelsRequest())).StorageLayerId;
        const string layerRow = "SELECT xmin::text FROM honua.layers WHERE layer_id = @layerId";
        var layerTransactionBefore = await LayerTransactionAsync(layerRow, layerId);
        var catalogTransactionBefore = await CatalogTransactionAsync();
        var generationBefore = await ReadConfigurationGenerationAsync();

        var result = await publisher.RefreshLayerExtentsAsync(ConnectionString(), _serviceName);

        result!.LayersWithExtent.Should().Be(1);
        (await LayerTransactionAsync(layerRow, layerId)).Should().Be(layerTransactionBefore);
        (await CatalogTransactionAsync()).Should().Be(catalogTransactionBefore);
        (await ReadConfigurationGenerationAsync()).Should().Be(generationBefore);
    }

    [IntegrationTest]
    public async Task PublicationDatabases_BeginAsync_DisposesCatalogTransactionWhenSourceBeginFails()
    {
        await using var catalogConnection = await fixture.DataSource.OpenConnectionAsync();
        await using var closedSource = new NpgsqlConnection(fixture.ConnectionString);

        var foreignCatalogType = typeof(PostgreSqlLayerPublishingService).GetNestedType(
            "ForeignCatalog", System.Reflection.BindingFlags.NonPublic)!;
        var pubDbType = typeof(PostgreSqlLayerPublishingService).GetNestedType(
            "PublicationDatabases", System.Reflection.BindingFlags.NonPublic)!;
        var sourceOwnershipType = typeof(PostgreSqlLayerPublishingService).GetNestedType(
            "SourceOwnership", System.Reflection.BindingFlags.NonPublic)!;

        var foreignCatalog = Activator.CreateInstance(foreignCatalogType, Guid.NewGuid(), catalogConnection)!;
        var borrowed = Enum.Parse(sourceOwnershipType, "Borrowed");
        var databases = Activator.CreateInstance(pubDbType, closedSource, foreignCatalog, borrowed)!;

        var beginAsync = pubDbType.GetMethod("BeginAsync")!;
        var act = async () => await (Task)beginAsync.Invoke(
            databases, [System.Data.IsolationLevel.ReadCommitted, CancellationToken.None])!;
        await act.Should().ThrowAsync<InvalidOperationException>();

        // If the catalog transaction leaked, starting a new transaction on the same connection throws.
        await using var followUp = await catalogConnection.BeginTransactionAsync();
        await followUp.RollbackAsync();
    }

    private Task<long> CountFeatureRowsAsync(int layerId)
        => ReadScalarLongAsync(
            "SELECT COUNT(*) FROM honua.features WHERE layer_id = @layerId",
            command => command.Parameters.AddWithValue("layerId", layerId));

    // Commits a catalog change on another connection each time the publish reports copied rows.
    private sealed class CatalogChangingProgress(Func<bool, Task<PublishedLayerSummary?>> setOtherLayerEnabled)
        : ILayerSnapshotProgress
    {
        public List<long> RowsMaterialized { get; } = [];

        public int CatalogChanges { get; private set; }

        public async Task ReportAsync(long rowsMaterialized, long rowsTotal, CancellationToken cancellationToken)
        {
            RowsMaterialized.Add(rowsMaterialized);
            CatalogChanges++;
            await setOtherLayerEnabled(CatalogChanges % 2 == 0);
        }
    }

    private Task AddParcelOutsideTheExtentAsync()
        => fixture.ExecuteAsync($"""
            INSERT INTO "{_schema}".parcels VALUES (3, 'Parcel C', ST_SetSRID(ST_MakePoint(-157.800, 21.400), 4326));
            """);

    private Task<string?> LayerTransactionAsync(string sql, int layerId)
        => ReadScalarStringAsync(sql, command => command.Parameters.AddWithValue("layerId", layerId));

    private Task<string?> CatalogTransactionAsync()
        => ReadScalarStringAsync(
            "SELECT xmin::text FROM honua.metadata_v2_current WHERE environment = @environment",
            command => command.Parameters.AddWithValue("environment", _environment));

    private (PostgreSqlLayerPublishingService Publisher, PostgresMetadataV2GraphStore GraphStore) CreatePublisher()
    {
        var graphStore = new PostgresMetadataV2GraphStore(
            new PostgresRasterMapRendererTests.FixtureConnectionProvider(fixture.DataSource),
            _environment,
            FixtureBypassDatabaseSchemaGuard.Instance,
            schemaName: "honua");
        return (CreatePublisher(graphStore), graphStore);
    }

    private PostgreSqlLayerPublishingService CreatePublisher(
        IMetadataV2GraphStore graphStore, LayerPublishingOptions? publishingOptions = null, ISchemaContext? schemaContext = null)
    {
        var schemaConfiguration = new PostgresSchemaConfiguration("honua", _schema, [_schema, "public"]);
        var discovery = new PostgreSqlTableDiscoveryService(
            NullLogger<PostgreSqlTableDiscoveryService>.Instance,
            schemaContext: null,
            schemaConfiguration: schemaConfiguration);
        return new PostgreSqlLayerPublishingService(
            discovery,
            graphStore,
            NullLogger<PostgreSqlLayerPublishingService>.Instance,
            metadataSchema: "honua",
            featureStoreConnections: new PostgresRasterMapRendererTests.FixtureConnectionProvider(fixture.DataSource),
            schemaContext: schemaContext,
            publishingOptions: publishingOptions,
            schemaConfiguration: schemaConfiguration);
    }

    private LayerPublishRequest ParcelsRequest(IReadOnlyList<string>? fields = null, string? publicName = null, AccessPolicy? policy = null) => new()
    {
        AccessPolicy = policy,
        Fields = fields ?? [],
        Schema = _schema,
        Table = "parcels",
        LayerName = "Parcels",
        ServiceName = _serviceName,
        PublicName = publicName,
        PrimaryKey = "id",
        GeometryColumn = "geom",
        GeometryType = "Point",
        Srid = 4326,
        Enabled = true
    };

    private async Task AssertNothingPublishedAsync(long generationBefore)
    {
        (await ReadScalarLongAsync(
            "SELECT COUNT(*) FROM honua.layers WHERE table_schema = @schema AND table_name = 'parcels'",
            command => command.Parameters.AddWithValue("schema", _schema))).Should().Be(0);
        (await ReadScalarLongAsync(
            "SELECT COUNT(*) FROM honua.services WHERE service_name = @serviceName",
            command => command.Parameters.AddWithValue("serviceName", _serviceName))).Should().Be(0);
        (await ReadScalarLongAsync(
            "SELECT COUNT(*) FROM honua.metadata_v2_current WHERE environment = @environment",
            command => command.Parameters.AddWithValue("environment", _environment))).Should().Be(0);
        (await ReadScalarLongAsync(
            "SELECT COUNT(*) FROM honua.metadata_v2_snapshots WHERE environment = @environment",
            command => command.Parameters.AddWithValue("environment", _environment))).Should().Be(0);
        (await ReadConfigurationGenerationAsync()).Should().Be(generationBefore);
    }

    private async Task<long> ReadConfigurationGenerationAsync()
        => await ReadScalarLongAsync("SELECT generation FROM honua.configuration_generation WHERE singleton", _ => { });

    private async Task<string?> ReadScalarStringAsync(string sql, Action<NpgsqlCommand> configure)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        configure(command);
        return (await command.ExecuteScalarAsync())?.ToString();
    }

    private async Task<long> ReadScalarLongAsync(string sql, Action<NpgsqlCommand> configure)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        configure(command);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private string ConnectionString()
        => new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            SearchPath = "honua,public"
        }.ConnectionString;

    private sealed class SeparateDatabaseGraphStore(PostgresMetadataV2GraphStore inner)
        : IMetadataV2GraphStore, ITransactionalMetadataV2GraphStore
    {
        public int Saves { get; private set; }

        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => inner.GetCurrentAsync(cancellationToken);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => inner.GetByRevisionAsync(revision, cancellationToken);

        public Task<MetadataV2GraphSnapshot> SaveAsync(
            MetadataV2Graph graph, string? expectedEtag, CancellationToken cancellationToken = default)
        {
            Saves++;
            return inner.SaveAsync(graph, expectedEtag, cancellationToken);
        }

        public Task<MetadataV2GraphSnapshot> ActivateRevisionAsync(
            long revision, string? expectedCurrentEtag, CancellationToken cancellationToken = default)
            => inner.ActivateRevisionAsync(revision, expectedCurrentEtag, cancellationToken);

        public Task<bool> CanParticipateInTransactionAsync(
            NpgsqlTransaction transaction, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<MetadataV2GraphSnapshot?> TryGetPersistedCurrentAsync(
            NpgsqlTransaction transaction, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("A store in another database cannot read inside this transaction.");

        public Task<MetadataV2GraphSnapshot> SaveInTransactionAsync(
            NpgsqlTransaction transaction, MetadataV2GraphWrite write, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("A store in another database cannot write inside this transaction.");

        public Task NotifyTransactionCommittedAsync(MetadataV2GraphSnapshot snapshot, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}

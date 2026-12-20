// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data.Common;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Admin;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[Collection("Database")]
public sealed class PostgresStorageMappedFeatureReaderSchemaDriftIntegrationTests(PostgresFixture fixture) : IAsyncLifetime, IDisposable
{
    private readonly SemaphoreSlim _onlySlot = new(1, 1);
    private readonly IAdoNetDatabaseConnectionProvider _provider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
    private readonly IRowLevelSecurityFilterSource _rows = Substitute.For<IRowLevelSecurityFilterSource>();
    private readonly IFieldMaskSource _masks = Substitute.For<IFieldMaskSource>();
    private string _schema = null!;

    public async Task InitializeAsync()
    {
        _schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresStorageMappedFeatureReaderSchemaDriftIntegrationTests));
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.points (id bigint PRIMARY KEY, geom geometry(Point,4326), tenant text, secret text);
            INSERT INTO {{_schema}}.points VALUES (1, ST_SetSRID(ST_MakePoint(0,0),4326), 'a', 'one');
            ALTER TABLE {{_schema}}.points DROP COLUMN tenant, DROP COLUMN secret;
            """);
        _provider.OpenConnectionAsync(Arg.Any<CancellationToken>()).Returns(call => OpenOnlySlotAsync(call.Arg<CancellationToken>()));
        _rows.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>()).Returns((SqlFragment?)null);
        _masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>()).Returns(ImmutableArray.Create("secret"));
    }

    public Task DisposeAsync() => fixture.DropSchemaAsync(_schema);

    public void Dispose() => _onlySlot.Dispose();

    [IntegrationTest]
    public async Task QueryObjectIds_WithOneConnectionSlot_NamesTheVisibleDroppedColumnOnly()
    {
        var read = () => CreateReader().QueryObjectIdsAsync(1, new FeatureQuery { Limit = 10, Where = "tenant = 'a'" });

        var drift = (await read.Should().ThrowAsync<SourceSchemaDriftException>()).Which;
        drift.Message.Should().Contain("Drift points").And.Contain("tenant").And.NotContain("secret");
    }

    [IntegrationTest]
    public async Task Query_WithOneConnectionSlot_NamesTheVisibleDroppedColumnOnly()
    {
        var read = () => CreateReader().QueryAsync(1, new FeatureQuery { Limit = 10 });

        var drift = (await read.Should().ThrowAsync<SourceSchemaDriftException>()).Which;
        drift.Message.Should().Contain("tenant").And.NotContain("secret");
    }

    [IntegrationTest]
    public async Task Query_ChangedSource_RecordsMaskedColumnsForAdministratorsOnly()
    {
        var changes = Substitute.For<ILayerSourceChangeLog>();
        var read = () => CreateReader(changes).QueryAsync(1, new FeatureQuery { Limit = 10 });

        var drift = (await read.Should().ThrowAsync<SourceSchemaDriftException>()).Which;
        drift.Message.Should().NotContain("secret");
        await changes.Received(1).RecordAsync(
            Arg.Is<LayerSourceChange>(change => change.StorageLayerId == 7
                && change.Columns.Contains("tenant") && change.Columns.Contains("secret")),
            Arg.Any<CancellationToken>());
    }

    [IntegrationTest]
    public async Task Query_ChangedSourceWithOneConnectionSlot_RecordsTheChangeWithoutWaitingForASecondSlot()
    {
        _provider.GetConnectionString().Returns(fixture.ConnectionString);
        var changes = new PostgresLayerSourceChangeLog(_provider, "honua");
        var layerId = Random.Shared.Next(1_000_000, int.MaxValue);
        var read = () => CreateReader(changes, layerId).QueryAsync(1, new FeatureQuery { Limit = 10 });

        await read.Should().ThrowAsync<SourceSchemaDriftException>();
        (await changes.FindAsync(layerId, CancellationToken.None))!.Columns.Should().Contain("tenant");
        await changes.ClearAsync(layerId, CancellationToken.None);
    }

    [IntegrationTest]
    public async Task Query_MasksReadThroughTheSameConnectionSlots_NamesTheDriftWithoutWaitingForASecondSlot()
    {
        _masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(call => ReadMasksThroughProviderAsync(call.Arg<CancellationToken>()));
        var read = () => CreateReader().QueryAsync(1, new FeatureQuery { Limit = 10 });

        var drift = (await read.Should().ThrowAsync<SourceSchemaDriftException>()).Which;
        drift.Message.Should().Contain("tenant").And.NotContain("secret");
    }

    [IntegrationTest]
    public async Task Query_RenamedSourceColumnWithOtherColumnDropped_ReportsOnlyActuallyDriftedColumn()
    {
        var table = $"renamed_{Guid.NewGuid():N}";
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.{{table}} (id bigint PRIMARY KEY, geom geometry(Point,4326), pop_2020 integer, tenant text);
            INSERT INTO {{_schema}}.{{table}} VALUES (1, ST_SetSRID(ST_MakePoint(0,0),4326), 42, 'a');
            ALTER TABLE {{_schema}}.{{table}} DROP COLUMN tenant;
            """);
        var reader = CreateCustomReader(new CustomReaderOptions
        {
            Resource = new MetadataV2Object
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "drift-renamed", Name = table, Title = "Renamed source" },
                Spatial = new MetadataV2ObjectSpatial { GeometryType = MetadataV2GeometryType.Point },
                SchemaFields =
                [
                    new() { Name = "id", Type = MetadataV2FieldType.BigInteger },
                    new() { Name = "population", SourceColumn = "pop_2020", Type = MetadataV2FieldType.Integer },
                    new() { Name = "display", Type = MetadataV2FieldType.String, Expression = "$feature.tenant" },
                    new() { Name = "tenant", Type = MetadataV2FieldType.String }
                ]
            },
            Mapping = new FeatureStorageMapping(table, SchemaName: _schema, PrimaryKeyColumn: "id", GeometryColumn: "geom", StorageSrid: 4326)
        });

        var read = () => reader.QueryAsync(1, new FeatureQuery { Limit = 10 });

        var drift = (await read.Should().ThrowAsync<SourceSchemaDriftException>()).Which;
        drift.Message.Should().Contain("tenant").And.NotContain("population").And.NotContain("display");
    }

    [IntegrationTest]
    public async Task Query_RenamedSourceColumnDroppedWhileUnrelatedColumnSharesPublishedName_ReportsRenamedFieldAsDrifted()
    {
        var table = $"renamed_shadow_{Guid.NewGuid():N}";
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.{{table}} (id bigint PRIMARY KEY, geom geometry(Point,4326), pop_2020 integer, population integer);
            INSERT INTO {{_schema}}.{{table}} VALUES (1, ST_SetSRID(ST_MakePoint(0,0),4326), 42, 99);
            ALTER TABLE {{_schema}}.{{table}} DROP COLUMN pop_2020;
            """);
        var reader = CreateCustomReader(new CustomReaderOptions
        {
            Resource = new MetadataV2Object
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "drift-renamed-shadow", Name = table, Title = "Renamed shadow" },
                Spatial = new MetadataV2ObjectSpatial { GeometryType = MetadataV2GeometryType.Point },
                SchemaFields =
                [
                    new() { Name = "id", Type = MetadataV2FieldType.BigInteger },
                    new() { Name = "population", SourceColumn = "pop_2020", Type = MetadataV2FieldType.Integer }
                ]
            },
            Mapping = new FeatureStorageMapping(table, SchemaName: _schema, PrimaryKeyColumn: "id", GeometryColumn: "geom", StorageSrid: 4326)
        });

        var read = () => reader.QueryAsync(1, new FeatureQuery { Limit = 10 });

        var drift = (await read.Should().ThrowAsync<SourceSchemaDriftException>()).Which;
        drift.Message.Should().Contain("population");
    }

    [IntegrationTest]
    public async Task Query_EditableCopyWithMissingGeometryColumn_ReportsOnlyGeometryNotDocumentAttributes()
    {
        var reader = await CreateEditableCopyReaderWithDroppedColumnAsync("geometry");

        var read = () => reader.QueryAsync(1, new FeatureQuery { Limit = 10 });

        var drift = (await read.Should().ThrowAsync<SourceSchemaDriftException>()).Which;
        drift.Message.Should().Contain("geometry")
            .And.NotContain("name")
            .And.NotContain("population");
    }

    [IntegrationTest]
    public async Task Query_EditableCopyWithMissingAttributesColumn_ReportsAttributesColumnNotDocumentAttributes()
    {
        var reader = await CreateEditableCopyReaderWithDroppedColumnAsync("attributes");

        var read = () => reader.QueryAsync(1, new FeatureQuery { Limit = 10 });

        var drift = (await read.Should().ThrowAsync<SourceSchemaDriftException>()).Which;
        drift.Message.Should().Contain("attributes")
            .And.NotContain("name")
            .And.NotContain("population");
    }

    [IntegrationTest]
    public async Task Query_EditableCopyWithRetypedAttributesColumn_ReportsAttributesColumnNotDocumentAttributes()
    {
        var reader = await CreateEditableCopyReaderWithSchemaChangeAsync(
            "retyped_attributes",
            table => $"ALTER TABLE {_schema}.{table} ALTER COLUMN attributes TYPE text USING attributes::text;");

        var read = () => reader.QueryAsync(1, new FeatureQuery { Limit = 10 });

        var drift = (await read.Should().ThrowAsync<SourceSchemaDriftException>()).Which;
        drift.Message.Should().Contain("attributes")
            .And.NotContain("name")
            .And.NotContain("population");
    }

    private Task<PostgresStorageMappedFeatureReader> CreateEditableCopyReaderWithDroppedColumnAsync(
        string droppedColumn)
        => CreateEditableCopyReaderWithSchemaChangeAsync(
            droppedColumn,
            table => $"ALTER TABLE {_schema}.{table} DROP COLUMN {droppedColumn};");

    private async Task<PostgresStorageMappedFeatureReader> CreateEditableCopyReaderWithSchemaChangeAsync(
        string label,
        Func<string, string> alterSql)
    {
        var table = $"doc_{label}_{Guid.NewGuid():N}";
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.{{table}} (objectid bigint PRIMARY KEY, layer_id integer NOT NULL, geometry geometry(Point,4326), attributes jsonb);
            {{alterSql(table)}}
            """);
        return CreateCustomReader(new CustomReaderOptions
        {
            Resource = new MetadataV2Object
            {
                Metadata = new MetadataV2ObjectMetadata { Id = $"drift-doc-{label}", Name = table, Title = "Editable copy" },
                Spatial = new MetadataV2ObjectSpatial { GeometryType = MetadataV2GeometryType.Point },
                SchemaFields =
                [
                    new() { Name = "id", Type = MetadataV2FieldType.BigInteger },
                    new() { Name = "name", Type = MetadataV2FieldType.String },
                    new() { Name = "population", Type = MetadataV2FieldType.Integer }
                ]
            },
            Mapping = new FeatureStorageMapping(
                table,
                SchemaName: _schema,
                PrimaryKeyColumn: "objectid",
                GeometryColumn: "geometry",
                StorageSrid: 4326,
                AttributesColumn: "attributes",
                LayerDiscriminatorColumn: "layer_id",
                LayerDiscriminatorValue: 1)
        });
    }

    // A stored field-mask policy is read on a connection from the same gated provider the read leases from.
    private async Task<ImmutableArray<string>> ReadMasksThroughProviderAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _provider.OpenConnectionAsync(cancellationToken);
        return ["secret"];
    }

    private async Task<DbConnection> OpenOnlySlotAsync(CancellationToken cancellationToken)
    {
        if (!await _onlySlot.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false))
        {
            throw new ServiceUnavailableException("The only connection slot is held.");
        }

        var connection = await fixture.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return new SemaphoreReleasingConnection(connection, () => _onlySlot.Release());
    }

    private PostgresStorageMappedFeatureReader CreateReader(ILayerSourceChangeLog? changes = null, int storageLayerId = 7)
        => CreateCustomReader(new CustomReaderOptions
        {
            Resource = new MetadataV2Object
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "drift-points", Name = "points", Title = "Drift points" },
                Spatial = new MetadataV2ObjectSpatial { GeometryType = MetadataV2GeometryType.Point },
                SchemaFields =
                [
                    new() { Name = "id", Type = MetadataV2FieldType.BigInteger },
                    new() { Name = "tenant", Type = MetadataV2FieldType.String },
                    new() { Name = "secret", Type = MetadataV2FieldType.String }
                ]
            },
            Mapping = new FeatureStorageMapping("points", SchemaName: _schema, PrimaryKeyColumn: "id", GeometryColumn: "geom", StorageSrid: 4326),
            Changes = changes,
            StorageLayerId = storageLayerId
        });

    private PostgresStorageMappedFeatureReader CreateCustomReader(CustomReaderOptions options)
    {
        return new PostgresStorageMappedFeatureReader(
            _provider,
            new DefaultObjectPoolProvider().Create(new DefaultPooledObjectPolicy<Dictionary<string, object?>>()),
            options.Resource,
            options.Mapping,
            connection: null,
            connectionEncryptionService: null,
            rlsFilterSource: _rows,
            fieldMaskSource: _masks)
        {
            SourceChanges = options.Changes is null ? null : new(options.Changes, options.StorageLayerId),
        };
    }

    private sealed record CustomReaderOptions
    {
        public required MetadataV2Object Resource { get; init; }
        public required FeatureStorageMapping Mapping { get; init; }
        public ILayerSourceChangeLog? Changes { get; init; }
        public int StorageLayerId { get; init; } = 7;
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Admin;

[Collection("Database")]
public sealed class PostgresLayerTableIntrospectionServiceTests(PostgresFixture fixture) : IAsyncLifetime
{
    private string _schema = null!;

    public async Task InitializeAsync()
    {
        _schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresLayerTableIntrospectionServiceTests));
        await fixture.ExecuteAsync($"""
            CREATE TABLE "{_schema}".districts (id integer PRIMARY KEY, code text NOT NULL, UNIQUE (id, code));
            CREATE TABLE "{_schema}".parcels (
                objectid integer PRIMARY KEY,
                district_id integer REFERENCES "{_schema}".districts (id),
                district_code text,
                CONSTRAINT fk_parcels_district_pair FOREIGN KEY (district_id, district_code)
                    REFERENCES "{_schema}".districts (id, code));
            CREATE TABLE "{_schema}".inspections (
                id integer PRIMARY KEY,
                parcel_id integer CONSTRAINT fk_inspections_parcel REFERENCES "{_schema}".parcels (objectid));
            """);
    }

    public Task DisposeAsync() => fixture.DropSchemaAsync(_schema);

    [IntegrationTest]
    public async Task GetForeignKeys_ServerDatabase_ListsSingleColumnKeysInBothDirections()
    {
        var service = new PostgresLayerTableIntrospectionService(ServerDatabase(), Substitute.For<ISecureConnectionResolver>());

        var foreignKeys = await service.GetForeignKeysAsync(Parcels());

        foreignKeys.Should().HaveCount(2);
        var incoming = foreignKeys[0];
        incoming.Direction.Should().Be(ForeignKeyDirection.Incoming);
        incoming.ConstraintName.Should().Be("fk_inspections_parcel");
        incoming.OriginField.Should().Be("objectid");
        incoming.DestinationField.Should().Be("parcel_id");
        incoming.RelatedTableName.Should().Be("inspections");
        var outgoing = foreignKeys[1];
        outgoing.Direction.Should().Be(ForeignKeyDirection.Outgoing);
        outgoing.OriginField.Should().Be("district_id");
        outgoing.DestinationField.Should().Be("id");
        outgoing.RelatedSchemaName.Should().Be(_schema);
        outgoing.RelatedTableName.Should().Be("districts");
    }

    [IntegrationTest]
    public async Task GetForeignKeys_RegisteredConnection_ReadsThroughTheResolvedConnection()
    {
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync("county-gis", Arg.Any<CancellationToken>()).Returns(fixture.ConnectionString);
        var serverDatabase = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        var service = new PostgresLayerTableIntrospectionService(serverDatabase, resolver);

        var foreignKeys = await service.GetForeignKeysAsync(Parcels() with { ConnectionId = "county-gis" });

        foreignKeys.Select(key => key.ConstraintName).Should().HaveCount(2).And.Contain("fk_inspections_parcel");
        await serverDatabase.DidNotReceive().OpenConnectionAsync(Arg.Any<CancellationToken>());
    }

    [IntegrationTest]
    public async Task GetForeignKeys_MissingTable_ListsNone()
    {
        var service = new PostgresLayerTableIntrospectionService(ServerDatabase(), Substitute.For<ISecureConnectionResolver>());

        var foreignKeys = await service.GetForeignKeysAsync(new LayerTableIntrospectionTarget { SchemaName = _schema, TableName = "missing" });

        foreignKeys.Should().BeEmpty();
    }

    private LayerTableIntrospectionTarget Parcels() => new() { SchemaName = _schema, TableName = "parcels" };

    private IAdoNetDatabaseConnectionProvider ServerDatabase()
    {
        var provider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        provider.OpenConnectionAsync(Arg.Any<CancellationToken>())
            .Returns(async _ => (DbConnection)await fixture.DataSource.OpenConnectionAsync());
        return provider;
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Reflection;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Admin;

[Collection("Database")]
public sealed class ManagedStoreConnectionSchemaTests(PostgresFixture fixture)
{
    [Fact]
    public async Task VerifyManagedStoreConnection_WhenPublishingRoleHasAnotherSearchPath_AcceptsTheServerFeaturesTable()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("managed_store_role");
        try
        {
            await using (var setup = await fixture.DataSource.OpenConnectionAsync())
            await using (var command = setup.CreateCommand())
            {
                command.CommandText = $"CREATE TABLE \"{schema}\".features (objectid bigint);";
                await command.ExecuteNonQueryAsync();
            }

            // The server's own connection resolves features in the isolated schema; a second
            // role on the same database does not have that schema on its search path.
            var serverConnectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
            {
                SearchPath = $"{schema},public"
            }.ConnectionString;
            var publishingConnectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
            {
                SearchPath = "pg_catalog"
            }.ConnectionString;
            var service = CreateService(serverConnectionString, metadataSchema: schema);

            await using var publishing = new NpgsqlConnection(publishingConnectionString);
            await publishing.OpenAsync();
            await FluentActions.Awaiting(() => VerifyAsync(service, publishing)).Should().NotThrowAsync(
                "the publishing connection reaches the same database and the same features table");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [Fact]
    public async Task ResolveCanonicalFeaturesSchema_UnderConfiguredSchema_FindsTheAdoptedTableOffTheSearchPath()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("canonical_features");
        try
        {
            await using (var setup = await fixture.DataSource.OpenConnectionAsync())
            await using (var command = setup.CreateCommand())
            {
                command.CommandText = $"CREATE TABLE \"{schema}\".features (objectid bigint);";
                await command.ExecuteNonQueryAsync();
            }

            // Publish and refresh connections use the role's search path, which does not
            // include the configured schema after migration 231 moved the table there.
            var service = new PostgreSqlLayerPublishingService(
                Mock.Of<ITableDiscoveryService>(),
                Mock.Of<IMetadataV2GraphStore>(),
                NullLogger<PostgreSqlLayerPublishingService>.Instance,
                metadataSchema: schema);
            await using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
            {
                SearchPath = "pg_catalog"
            }.ConnectionString);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var resolve = typeof(PostgreSqlLayerPublishingService).GetMethod(
                "ResolveCanonicalFeaturesSchemaAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

            var resolved = await (Task<string>)resolve.Invoke(service, [connection, transaction, CancellationToken.None])!;

            resolved.Should().Be(schema);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [Fact]
    public async Task ExplicitDefaultHonuaSchema_ResolvesHonuaFeaturesTableAcrossPublishAndManagedCopy()
    {
        var dbConnectionString = await fixture.CreateIsolatedDatabaseAsync("explicit_default_honua");
        var databaseName = new NpgsqlConnectionStringBuilder(dbConnectionString).Database!;
        try
        {
            await using (var setup = new NpgsqlConnection(dbConnectionString))
            {
                await setup.OpenAsync();
                await using var command = setup.CreateCommand();
                command.CommandText = "CREATE SCHEMA honua; CREATE TABLE honua.features (objectid bigint);";
                await command.ExecuteNonQueryAsync();
            }

            var serverConnectionString = new NpgsqlConnectionStringBuilder(dbConnectionString)
            {
                SearchPath = "public"
            }.ConnectionString;
            var publishingConnectionString = new NpgsqlConnectionStringBuilder(dbConnectionString)
            {
                SearchPath = "pg_catalog"
            }.ConnectionString;
            var explicitHonua = CreateService(serverConnectionString, metadataSchema: "honua");
            var unsetSchema = CreateService(serverConnectionString, metadataSchema: null);

            await using var publishing = new NpgsqlConnection(publishingConnectionString);
            await publishing.OpenAsync();
            await FluentActions.Awaiting(() => VerifyAsync(explicitHonua, publishing)).Should().NotThrowAsync(
                "explicit Database:Schema=honua addresses honua.features regardless of search_path");
            await FluentActions.Awaiting(() => VerifyAsync(unsetSchema, publishing)).Should().NotThrowAsync(
                "unset Database:Schema also addresses honua.features regardless of search_path");
            (await ValidateManagedCopyAsync(explicitHonua, publishing)).Should().Be("honua");
            (await ValidateManagedCopyAsync(unsetSchema, publishing)).Should().Be("honua");
        }
        finally
        {
            await fixture.DropDatabaseAsync(databaseName);
        }
    }

    private static async Task<string> ValidateManagedCopyAsync(
        PostgreSqlLayerPublishingService service, NpgsqlConnection publishing)
    {
        var readTarget = typeof(PostgreSqlLayerPublishingService).GetMethod(
            "ReadManagedCopyTargetAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pending = (Task)readTarget.Invoke(service, [CancellationToken.None])!;
        await pending;
        var target = pending.GetType().GetProperty("Result")!.GetValue(pending)!;

        var validateTarget = typeof(PostgreSqlLayerPublishingService).GetMethod(
            "ValidateManagedCopyTargetAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        return await (Task<string>)validateTarget.Invoke(null, [publishing, target, CancellationToken.None])!;
    }

    private static PostgreSqlLayerPublishingService CreateService(
        string serverConnectionString, string? metadataSchema = null)
    {
        var provider = new Mock<IAdoNetDatabaseConnectionProvider>();
        provider.Setup(value => value.OpenConnectionAsync(It.IsAny<CancellationToken>()))
            .Returns(async (CancellationToken cancellationToken) =>
            {
                var connection = new NpgsqlConnection(serverConnectionString);
                await connection.OpenAsync(cancellationToken);
                return (DbConnection)connection;
            });
        return new PostgreSqlLayerPublishingService(
            Mock.Of<ITableDiscoveryService>(),
            Mock.Of<IMetadataV2GraphStore>(),
            NullLogger<PostgreSqlLayerPublishingService>.Instance,
            metadataSchema: metadataSchema,
            featureStoreConnections: provider.Object);
    }

    private static Task VerifyAsync(PostgreSqlLayerPublishingService service, NpgsqlConnection publishing)
    {
        var verify = typeof(PostgreSqlLayerPublishingService).GetMethod(
            "VerifyManagedStoreConnectionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Task)verify.Invoke(service, [publishing, null, CancellationToken.None, null])!;
    }
}

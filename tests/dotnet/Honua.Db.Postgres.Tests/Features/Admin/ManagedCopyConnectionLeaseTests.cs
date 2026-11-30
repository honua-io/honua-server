// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Reflection;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Db.Postgres.Features.Admin;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Admin;

[Collection("Database")]
public sealed class ManagedCopyConnectionLeaseTests(PostgresFixture fixture)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ValidateManagedCopyTarget_WithWrappedConnection_ChecksWriterExactTableAndReleasesLease(bool sameStore)
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("managed_copy_lease");
        try
        {
            await CreateFeaturesTableAsync(schema);

            var serverConnectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
            {
                SearchPath = $"{schema},public"
            }.ConnectionString;
            var sourceConnectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
            {
                SearchPath = "pg_catalog"
            }.ConnectionString;

            var releaseCount = 0;
            var provider = CreateCountingProvider(serverConnectionString, () => releaseCount++);
            var service = new PostgreSqlLayerPublishingService(
                Mock.Of<ITableDiscoveryService>(),
                Mock.Of<IMetadataV2GraphStore>(),
                NullLogger<PostgreSqlLayerPublishingService>.Instance,
                metadataSchema: schema,
                featureStoreConnections: provider.Object);

            async Task<string> ValidateAsync()
            {
                var target = await ReadManagedCopyTargetAsync(service);
                if (!sameStore)
                {
                    target = WithForeignDatabase(target);
                }

                await using var source = new NpgsqlConnection(sourceConnectionString);
                await source.OpenAsync().ConfigureAwait(false);
                return await ValidateManagedCopyTargetAsync(source, target).ConfigureAwait(false);
            }

            if (sameStore)
            {
                (await ValidateAsync()).Should().Be(schema,
                    "a source connection on the same database reaches the writer's qualified features table regardless of its search path");
            }
            else
            {
                await FluentActions.Awaiting(ValidateAsync).Should().ThrowAsync<LayerPublishingException>();
            }

            releaseCount.Should().Be(1, "the provider concurrency slot must be released on success and rejection");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private async Task CreateFeaturesTableAsync(string schema)
    {
        await using var setup = await fixture.DataSource.OpenConnectionAsync();
        await using var command = setup.CreateCommand();
        command.CommandText = $"CREATE TABLE IF NOT EXISTS \"{schema}\".features (id integer);";
        await command.ExecuteNonQueryAsync();
    }

    private static Mock<IAdoNetDatabaseConnectionProvider> CreateCountingProvider(
        string connectionString, Action onRelease)
    {
        var provider = new Mock<IAdoNetDatabaseConnectionProvider>();
        provider.Setup(value => value.OpenConnectionAsync(It.IsAny<CancellationToken>()))
            .Returns(async (CancellationToken cancellationToken) =>
            {
                var inner = new NpgsqlConnection(connectionString);
                await inner.OpenAsync(cancellationToken);
                return (DbConnection)new SemaphoreReleasingConnection(inner, onRelease);
            });
        return provider;
    }

    private static async Task<object> ReadManagedCopyTargetAsync(PostgreSqlLayerPublishingService service)
    {
        var readTarget = typeof(PostgreSqlLayerPublishingService).GetMethod(
            "ReadManagedCopyTargetAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pending = (Task)readTarget.Invoke(service, [CancellationToken.None])!;
        await pending.ConfigureAwait(false);
        return pending.GetType().GetProperty("Result")!.GetValue(pending)!;
    }

    private static object WithForeignDatabase(object target)
    {
        var type = target.GetType();
        var host = type.GetProperty("Host")!.GetValue(target);
        var port = type.GetProperty("Port")!.GetValue(target);
        var schema = type.GetProperty("Schema")!.GetValue(target);
        var objectId = type.GetProperty("ObjectId")!.GetValue(target);
        return Activator.CreateInstance(type, host, port, "foreign_database", schema, objectId)!;
    }

    private static Task<string> ValidateManagedCopyTargetAsync(NpgsqlConnection source, object target)
    {
        var validateTarget = typeof(PostgreSqlLayerPublishingService).GetMethod(
            "ValidateManagedCopyTargetAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var fieldType = typeof(PostgreSqlLayerPublishingService).GetNestedType(
            "LayerFieldInsert", BindingFlags.NonPublic)!;
        var fields = Array.CreateInstance(fieldType, 0);
        return (Task<string>)validateTarget.Invoke(null, [source, fields, target, CancellationToken.None])!;
    }
}

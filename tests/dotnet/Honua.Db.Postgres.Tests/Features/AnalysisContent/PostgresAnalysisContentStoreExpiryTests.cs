// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using FluentAssertions;
using Honua.Core.Features.AnalysisContent.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.AnalysisContent;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.AnalysisContent;

[Collection("Database")]
public sealed class PostgresAnalysisContentStoreExpiryTests(PostgresFixture fixture)
{
    [IntegrationTest]
    public async Task GetArtifactAsync_ExpiredArtifact_ReturnsNull()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAnalysisContentStoreExpiryTests) + "Get");
        try
        {
            await EnsureArtifactsTableAsync(schema);
            var store = new PostgresAnalysisContentStore(new SchemaConnectionProvider(fixture.DataSource, schema), schema);
            var now = DateTimeOffset.UtcNow;
            await store.UpsertArtifactAsync(CreateArtifact("expired-get", now.AddMinutes(-1)));
            await store.UpsertArtifactAsync(CreateArtifact("active-get", now.AddMinutes(10)));

            (await store.GetArtifactAsync("expired-get")).Should().BeNull();
            (await store.GetArtifactAsync("active-get")).Should().NotBeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task ListArtifactsForJobAsync_ExpiredArtifact_IsExcluded()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAnalysisContentStoreExpiryTests) + "List");
        try
        {
            await EnsureArtifactsTableAsync(schema);
            var store = new PostgresAnalysisContentStore(new SchemaConnectionProvider(fixture.DataSource, schema), schema);
            var now = DateTimeOffset.UtcNow;
            await store.UpsertArtifactAsync(CreateArtifact("expired-list", now.AddMinutes(-1)));
            await store.UpsertArtifactAsync(CreateArtifact("active-list", now.AddMinutes(10)));
            await store.UpsertArtifactAsync(CreateArtifact("permanent-list", expiresAt: null));

            var listed = await store.ListArtifactsForJobAsync("job-expiry");

            listed.Select(a => a.ArtifactId).Should().BeEquivalentTo(["active-list", "permanent-list"]);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private async Task EnsureArtifactsTableAsync(string schema)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TABLE IF NOT EXISTS "{schema}".analysis_result_artifacts (
                artifact_id       TEXT        PRIMARY KEY,
                result_package_id TEXT        NOT NULL,
                job_id            TEXT        NOT NULL,
                source_item_id    TEXT        NOT NULL,
                source_version    INT         NOT NULL,
                source_version_id TEXT        NOT NULL,
                kind              TEXT        NOT NULL,
                retention_state   TEXT        NOT NULL,
                promotion_state   TEXT        NOT NULL,
                created_at        TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                expires_at        TIMESTAMPTZ NULL,
                artifact_body     JSONB       NOT NULL
            );
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static ResultArtifactRecord CreateArtifact(string artifactId, DateTimeOffset? expiresAt) => new()
    {
        ArtifactId = artifactId,
        ResultPackageId = "pkg-expiry",
        JobId = "job-expiry",
        SourceItemId = "item-expiry",
        SourceVersion = 1,
        SourceVersionId = "item-expiry:v1",
        Kind = ArtifactKind.FeatureLayer,
        Label = artifactId,
        CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
        ExpiresAt = expiresAt
    };

    private sealed class SchemaConnectionProvider(NpgsqlDataSource dataSource, string schemaName) : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => dataSource.ConnectionString;

        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        {
            var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SET search_path TO \"{schemaName}\", public;";
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return conn;
        }

        public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
        {
            var conn = await OpenConnectionAsync(cancellationToken);
            var tx = await conn.BeginTransactionAsync(isolationLevel, cancellationToken);
            return (conn, tx);
        }

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default) => operation();

        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default) => operation();
    }
}

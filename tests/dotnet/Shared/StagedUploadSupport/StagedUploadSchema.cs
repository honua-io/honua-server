// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Db.Postgres.Features.StagedUploads;
using Honua.TestKit;
using Npgsql;

namespace Honua.Tests.Shared;

// The staged upload tables in a schema of their own. Every store instance over it stands for another server process.
internal sealed class StagedUploadSchema : IAsyncDisposable
{
    public const string Owner = "owner";
    public static readonly TimeSpan Tombstone = TimeSpan.FromDays(7);
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    public static readonly StagedUploadLimits AmpleLimits = new(MaxOpenSessions: 1000, MaxStagedBytes: 1_000_000);

    private readonly IIsolatedSchemaFixture _fixture;
    private readonly string _schema;

    private StagedUploadSchema(IIsolatedSchemaFixture fixture, string schema)
    {
        _fixture = fixture;
        _schema = schema;
    }

    public static async Task<StagedUploadSchema> CreateAsync(IIsolatedSchemaFixture fixture)
    {
        var schema = new StagedUploadSchema(fixture, await fixture.CreateIsolatedSchemaAsync(nameof(StagedUploadSchema)));
        await schema.ApplyMigrationAsync();
        return schema;
    }

    public async Task ApplyMigrationAsync()
    {
        var sql = await File.ReadAllTextAsync(
            RepositoryPaths.Resolve("src", "Honua.Server", "Migrations", "280_CreateStagedUploads.sql"));
        await ExecuteAsync(sql.Replace("$HonuaSchema$", $"\"{_schema}\"", StringComparison.Ordinal));
    }

    public StagedUploadDatabase NewDatabase() => new(new ConnectionProvider(_fixture.DataSource), _schema);

    public PostgresStagedUploadSessionStore NewSessionStore() => new(NewDatabase());

    public PostgresStagedUploadCleanupStore NewCleanupStore() => new(NewDatabase());

    public PostgresStagedArtifactLeaseStore NewLeaseStore() => new(NewDatabase());

    public static StagedUploadRequest Request(byte[] content) => new()
    {
        OwnerId = Owner,
        IdempotencyKey = "upload-1",
        FileName = "terrain.las",
        MediaType = "application/octet-stream",
        SizeBytes = content.Length,
        Sha256 = SHA256.HashData(content),
    };

    public static StagedUploadPart Part(int number, byte[] content, string storageKey)
        => new() { Number = number, SizeBytes = content.Length, Sha256 = SHA256.HashData(content), StorageKey = storageKey };

    public Task ExpireSessionAsync(Guid sessionId) => ExecuteAsync($"""
        UPDATE "{_schema}".staged_upload_sessions
        SET created_at = now() - interval '2 hours', expires_at = now() - interval '1 hour' WHERE session_id = '{sessionId}'
        """);

    public Task EndTombstoneAsync(Guid sessionId) => ExecuteAsync(
        $"UPDATE \"{_schema}\".staged_upload_sessions SET purge_after = now() - interval '1 second' WHERE session_id = '{sessionId}'");

    public Task ExpireLeasesAsync() => ExecuteAsync(
        $"UPDATE \"{_schema}\".staged_artifact_leases SET expires_at = now() - interval '1 second'");

    public Task ExecuteTemplateAsync(string sqlWithSchemaToken)
        => ExecuteAsync(sqlWithSchemaToken.Replace("{schema}", $"\"{_schema}\"", StringComparison.Ordinal));

    public async Task<T> ScalarAsync<T>(string sqlWithSchemaToken)
    {
        await using var command = _fixture.DataSource.CreateCommand(
            sqlWithSchemaToken.Replace("{schema}", $"\"{_schema}\"", StringComparison.Ordinal));
        return (T)(await command.ExecuteScalarAsync())!;
    }

    // Every stored value as text, for asserting what never enters durable state.
    public static async Task<string> DumpRowsAsync(NpgsqlDataSource dataSource, StagedUploadDatabase tables)
    {
        await using var command = dataSource.CreateCommand($"""
            SELECT concat_ws(' ',
                (SELECT string_agg(to_jsonb(s)::text, ' ') FROM {tables.Sessions} s),
                (SELECT string_agg(to_jsonb(p)::text, ' ') FROM {tables.Parts} p),
                (SELECT string_agg(to_jsonb(l)::text, ' ') FROM {tables.Leases} l))
            """);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    public async ValueTask DisposeAsync() => await _fixture.DropSchemaAsync(_schema);

    private async Task ExecuteAsync(string sql)
    {
        await using var command = _fixture.DataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class ConnectionProvider(NpgsqlDataSource dataSource) : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => dataSource.ConnectionString;

        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
            => await dataSource.OpenConnectionAsync(cancellationToken);

        public Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
            => operation();

        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default)
            => operation();
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Honua.ControlPlane;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Server.Features.Infrastructure.SecurityState;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Features.Infrastructure.Configuration;

// Documents of the dependent kinds stored under a document's key are deleted with it.
internal sealed record ConfigurationCollection<T>(string Kind, JsonTypeInfo<T> Type)
{
    public IReadOnlyList<string> DependentKinds { get; init; } = [];
}

internal sealed record ConfigurationDocument<T>(string Key, long Revision, T Value);
internal sealed record ConfigurationSnapshot<T>(long Generation, IReadOnlyList<ConfigurationDocument<T>> Documents);
internal sealed record ConfigurationWrite<T>(string Key, long ExpectedRevision, T? Value);
internal sealed record ConfigurationChange(string Kind, string Key, long ExpectedRevision, byte[]? Payload);

internal sealed partial class PostgresConfigurationDocuments(
    JobStoreDatabase database, ManagedDataProtection protection, ILogger<PostgresConfigurationDocuments>? logger = null)
    : IConfigurationGenerationSource
{
    private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;
    private readonly string _documents = database.Table("configuration_documents");
    private readonly string _generation = database.Table("configuration_generation");
    private long _committedWrites;

    public Task<long> GetGenerationAsync(CancellationToken cancellationToken)
        => database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand($"SELECT generation FROM {_generation} WHERE singleton", connection);
            return (long)(await command.ExecuteScalarAsync(token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Configuration generation is unavailable."));
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    public Task<ConfigurationSnapshot<T>> ReadAsync<T>(ConfigurationCollection<T> collection, CancellationToken cancellationToken)
        => database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand($"""
                SELECT generation.generation, document.key, document.revision, document.payload
                FROM {_generation} generation LEFT JOIN {_documents} document ON document.kind = @kind
                WHERE generation.singleton ORDER BY document.key
                """, connection);
            command.Parameters.AddWithValue("kind", collection.Kind);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            var documents = new List<ConfigurationDocument<T>>();
            long? generation = null;
            var protector = Protector(collection.Kind);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                generation = reader.GetInt64(0);
                if (!reader.IsDBNull(1))
                {
                    var document = new ConfigurationDocument<byte[]>(reader.GetString(1), reader.GetInt64(2), reader.GetFieldValue<byte[]>(3));
                    documents.Add(ReadDocument(collection, protector, document));
                }
            }
            return new ConfigurationSnapshot<T>(generation ?? throw new InvalidOperationException("Configuration generation is unavailable."), documents);
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    // One document by key, for writers that must not load and decrypt the whole collection to change one entry.
    public Task<ConfigurationDocument<T>?> FindAsync<T>(ConfigurationCollection<T> collection, string key, CancellationToken cancellationToken)
        => database.ExecuteAsync<ConfigurationDocument<T>?>(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand(
                $"SELECT revision, payload FROM {_documents} WHERE kind = @kind AND key = @key", connection);
            command.Parameters.AddWithValue("kind", collection.Kind);
            command.Parameters.AddWithValue("key", key);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await reader.ReadAsync(token).ConfigureAwait(false))
            {
                return null;
            }
            var document = new ConfigurationDocument<byte[]>(key, reader.GetInt64(0), reader.GetFieldValue<byte[]>(1));
            return ReadDocument(collection, Protector(collection.Kind), document);
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    // Entitlement admission counts the stored entries even if a replica cannot open their payloads.
    public Task<int> CountAsync(string kind, CancellationToken cancellationToken)
        => database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand($"SELECT count(*) FROM {_documents} WHERE kind = @kind", connection);
            command.Parameters.AddWithValue("kind", kind);
            return checked((int)(long)(await command.ExecuteScalarAsync(token).ConfigureAwait(false))!);
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    private ConfigurationDocument<T> ReadDocument<T>(ConfigurationCollection<T> collection, IDataProtector protector, ConfigurationDocument<byte[]> document)
    {
        try
        {
            var value = JsonSerializer.Deserialize(protector.Unprotect(document.Value), collection.Type)
                ?? throw new JsonException("Configuration document is empty.");
            return new(document.Key, document.Revision, value);
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            DocumentUnreadable(_logger, collection.Kind, document.Key, exception);
            throw;
        }
    }

    // Deletes the key's document in each kind in one transaction, for documents that must not outlive another.
    // Returns the kinds that had a document under the key.
    public Task<IReadOnlyList<string>> DeleteKeyAsync(IReadOnlyList<string> kinds, string key, CancellationToken cancellationToken)
        => CountCommittedAsync(database.ExecuteAsync<IReadOnlyList<string>>(async (connection, _, token) =>
        {
            await using var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
            await LockGenerationAsync(connection, token).ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                $"DELETE FROM {_documents} WHERE key = @key AND kind = ANY(@kinds) RETURNING kind", connection);
            command.Parameters.AddWithValue("key", key);
            command.Parameters.AddWithValue("kinds", kinds.ToArray());
            var deleted = new List<string>();
            await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    deleted.Add(reader.GetString(0));
                }
            }
            await transaction.CommitSafelyAsync(token).ConfigureAwait(false);
            return deleted;
        }, StatementRepeat.NotAfterSend, cancellationToken), static deleted => deleted.Count > 0);

    // Deletes the document at the revision its caller verified and, in the same transaction, its dependents.
    // Returns false, deleting nothing, when the document has moved past that revision.
    public Task<bool> DeleteWithDependentsAsync<T>(ConfigurationCollection<T> collection, ConfigurationDocument<T> verified, CancellationToken cancellationToken)
        => CountCommittedAsync(database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
            await LockGenerationAsync(connection, token).ConfigureAwait(false);
            await using (var document = CreateWriteCommand(connection, new(collection.Kind, verified.Key, verified.Revision, Payload: null)))
            {
                if (await document.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1) { return false; }
            }
            await using var dependents = new NpgsqlCommand($"DELETE FROM {_documents} WHERE key = @key AND kind = ANY(@kinds)", connection);
            dependents.Parameters.AddWithValue("key", verified.Key);
            dependents.Parameters.AddWithValue("kinds", collection.DependentKinds.ToArray());
            await dependents.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            await transaction.CommitSafelyAsync(token).ConfigureAwait(false);
            return true;
        }, StatementRepeat.NotAfterSend, cancellationToken), static deleted => deleted);

    public Task<bool> WriteAsync<T>(ConfigurationCollection<T> collection, ConfigurationWrite<T> write, CancellationToken cancellationToken)
        => CountCommittedAsync(database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
            await LockGenerationAsync(connection, token).ConfigureAwait(false);
            await using var command = CreateWriteCommand(connection, PrepareWrite(collection, write));
            var written = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1;
            await transaction.CommitSafelyAsync(token).ConfigureAwait(false);
            return written;
        }, StatementRepeat.NotAfterSend, cancellationToken), static written => written);

    public ConfigurationChange PrepareWrite<T>(ConfigurationCollection<T> collection, ConfigurationWrite<T> write)
        => new(collection.Kind, write.Key, write.ExpectedRevision, write.Value is null ? null
            : Protector(collection.Kind).Protect(JsonSerializer.SerializeToUtf8Bytes(write.Value, collection.Type)));

    // Lock the generation before checking the read snapshot: concurrent admin writes either precede
    // this reconciliation or force it to re-read. Profiles and their ownership manifest commit together.
    public Task<bool> WriteBatchAsync(long expectedGeneration, IReadOnlyList<ConfigurationChange> changes, CancellationToken cancellationToken)
        => CountCommittedAsync(database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
            if (await LockGenerationAsync(connection, token).ConfigureAwait(false) != expectedGeneration) { return false; }
            foreach (var change in changes)
            {
                await using var command = CreateWriteCommand(connection, change);
                if (await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1) { return false; }
            }
            await transaction.CommitSafelyAsync(token).ConfigureAwait(false);
            return true;
        }, StatementRepeat.NotAfterSend, cancellationToken), static written => written);

    // Writes this instance has committed. A task's collection caches compare it, so the task that wrote reads its
    // change at once although its request captured the generation before the write.
    public long CommittedWrites => Interlocked.Read(ref _committedWrites);

    private async Task<TResult> CountCommittedAsync<TResult>(Task<TResult> write, Func<TResult, bool> committed)
    {
        var result = await write.ConfigureAwait(false);
        if (committed(result))
        {
            Interlocked.Increment(ref _committedWrites);
        }
        return result;
    }

    private async Task<long> LockGenerationAsync(NpgsqlConnection connection, CancellationToken token)
    {
        await protection.VerifyCustodyAsync(token).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"SELECT generation FROM {_generation} WHERE singleton FOR UPDATE", connection);
        return (long)(await command.ExecuteScalarAsync(token).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Configuration generation is unavailable."));
    }

    private NpgsqlCommand CreateWriteCommand(NpgsqlConnection connection, ConfigurationChange change)
    {
        var statement = change.Payload is null
            ? $"DELETE FROM {_documents} WHERE kind = @kind AND key = @key AND revision = @revision"
            : change.ExpectedRevision == 0
                ? $"INSERT INTO {_documents} (kind, key, payload) VALUES (@kind, @key, @payload) ON CONFLICT DO NOTHING"
                : $"UPDATE {_documents} SET payload = @payload, revision = revision + 1 WHERE kind = @kind AND key = @key AND revision = @revision";
        var command = new NpgsqlCommand(statement, connection);
        command.Parameters.AddWithValue("kind", change.Kind);
        command.Parameters.AddWithValue("key", change.Key);
        command.Parameters.AddWithValue("revision", change.ExpectedRevision);
        if (change.Payload is not null) { command.Parameters.AddWithValue("payload", NpgsqlDbType.Bytea, change.Payload); }
        return command;
    }

    private IDataProtector Protector(string kind) => protection.Provider.CreateProtector("Honua.ConfigurationDocuments", kind);

    [LoggerMessage(Level = LogLevel.Error, Message = "Configuration document {Kind}/{Key} could not be read.")]
    private static partial void DocumentUnreadable(ILogger logger, string kind, string key, Exception exception);
}

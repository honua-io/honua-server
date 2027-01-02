// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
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
internal sealed record ConfigurationSnapshot<T>(long Generation, IReadOnlyList<ConfigurationDocument<T>> Documents)
{
    public IReadOnlyList<string> UnreadableKeys { get; init; } = [];
}

internal sealed record ConfigurationWrite<T>(string Key, long ExpectedRevision, T? Value);
internal sealed record ConfigurationChange(string Kind, string Key, long ExpectedRevision, byte[]? Plaintext);
internal readonly record struct ConfigurationRevisionTarget(string Kind, string Key, long BaseRevision);

internal sealed partial class PostgresConfigurationDocuments(
    JobStoreDatabase database, ManagedDataProtection protection, ILogger<PostgresConfigurationDocuments>? logger = null)
    : IConfigurationGenerationSource
{
    private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;
    private readonly string _documents = database.Table("configuration_documents");
    private readonly string _generation = database.Table("configuration_generation");
    private readonly string _watermarks = database.Table("configuration_document_revision_watermarks");
    private long _committedWrites;

    public Task<long> GetGenerationAsync(CancellationToken cancellationToken)
        => database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand($"SELECT generation FROM {_generation} WHERE singleton", connection);
            return (long)(await command.ExecuteScalarAsync(token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Configuration generation is unavailable."));
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    public Task<ConfigurationSnapshot<T>> ReadAsync<T>(ConfigurationCollection<T> collection, CancellationToken cancellationToken)
        => ReadAsync(collection, document => ReadDocument(collection, document), cancellationToken);

    // Logs each document that cannot be read and gives only its key, for callers that every request depends on.
    public Task<ConfigurationSnapshot<T>> ReadReadableAsync<T>(ConfigurationCollection<T> collection, CancellationToken cancellationToken)
        => ReadAsync(collection, document => TryReadDocument(collection, document), cancellationToken);

    private Task<ConfigurationSnapshot<T>> ReadAsync<T>(
        ConfigurationCollection<T> collection,
        Func<ConfigurationDocument<byte[]>, ConfigurationDocument<T>?> read,
        CancellationToken cancellationToken)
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
            var unreadableKeys = new List<string>();
            long? generation = null;
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                generation = reader.GetInt64(0);
                if (!reader.IsDBNull(1))
                {
                    var document = new ConfigurationDocument<byte[]>(reader.GetString(1), reader.GetInt64(2), reader.GetFieldValue<byte[]>(3));
                    if (read(document) is { } readable)
                    {
                        documents.Add(readable);
                    }
                    else
                    {
                        unreadableKeys.Add(document.Key);
                    }
                }
            }
            return new ConfigurationSnapshot<T>(generation ?? throw new InvalidOperationException("Configuration generation is unavailable."), documents)
            {
                UnreadableKeys = unreadableKeys
            };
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
            return ReadDocument(collection, document);
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    // The revision alone, so a document that cannot be decrypted can still be replaced or deleted.
    public Task<long?> FindRevisionAsync(ConfigurationDocumentKey document, CancellationToken cancellationToken)
        => database.ExecuteAsync<long?>(async (connection, _, token) =>
        {
            var revision = await ReadCurrentRevisionAsync(connection, document, token).ConfigureAwait(false);
            return revision == 0 ? null : revision;
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    // Keys ever saved for the kind, including documents that are gone.
    public Task<IReadOnlySet<string>> FindKeysEverSavedAsync(string kind, CancellationToken cancellationToken)
        => database.ExecuteAsync<IReadOnlySet<string>>(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand($"SELECT key FROM {_watermarks} WHERE kind = @kind", connection);
            command.Parameters.AddWithValue("kind", kind);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                keys.Add(reader.GetString(0));
            }

            return keys;
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    // Entitlement admission counts the stored entries even if a replica cannot open their payloads.
    public Task<int> CountAsync(string kind, CancellationToken cancellationToken)
        => database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand($"SELECT count(*) FROM {_documents} WHERE kind = @kind", connection);
            command.Parameters.AddWithValue("kind", kind);
            return checked((int)(long)(await command.ExecuteScalarAsync(token).ConfigureAwait(false))!);
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    private ConfigurationDocument<T> ReadDocument<T>(ConfigurationCollection<T> collection, ConfigurationDocument<byte[]> document)
    {
        try
        {
            var plaintext = UnprotectPayload(new ProtectedDocumentSlot(collection.Kind, document.Key, document.Revision), document.Value);
            var value = JsonSerializer.Deserialize(plaintext, collection.Type)
                ?? throw new JsonException("Configuration document is empty.");
            return new(document.Key, document.Revision, value);
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            DocumentUnreadable(_logger, collection.Kind, document.Key, exception);
            throw;
        }
    }

    private ConfigurationDocument<T>? TryReadDocument<T>(ConfigurationCollection<T> collection, ConfigurationDocument<byte[]> document)
    {
        try
        {
            return ReadDocument(collection, document);
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            return null;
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
            if (!await ExecuteWriteAsync(connection, new(collection.Kind, verified.Key, verified.Revision, Plaintext: null), token).ConfigureAwait(false))
            {
                return false;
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
            var written = await ExecuteWriteAsync(connection, PrepareWrite(collection, write), token).ConfigureAwait(false);
            await transaction.CommitSafelyAsync(token).ConfigureAwait(false);
            return written;
        }, StatementRepeat.NotAfterSend, cancellationToken), static written => written);

    public ConfigurationChange PrepareWrite<T>(ConfigurationCollection<T> collection, ConfigurationWrite<T> write)
        => new(collection.Kind, write.Key, write.ExpectedRevision, write.Value is null ? null
            : JsonSerializer.SerializeToUtf8Bytes(write.Value, collection.Type));

    // Lock the generation before checking the read snapshot: concurrent admin writes either precede
    // this reconciliation or force it to re-read. Profiles and their ownership manifest commit together.
    public Task<bool> WriteBatchAsync(long expectedGeneration, IReadOnlyList<ConfigurationChange> changes, CancellationToken cancellationToken)
        => CountCommittedAsync(database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
            if (await LockGenerationAsync(connection, token).ConfigureAwait(false) != expectedGeneration) { return false; }
            foreach (var change in changes)
            {
                if (!await ExecuteWriteAsync(connection, change, token).ConfigureAwait(false)) { return false; }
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

    private async Task<bool> ExecuteWriteAsync(NpgsqlConnection connection, ConfigurationChange change, CancellationToken token)
    {
        if (change.Plaintext is null)
        {
            await using var deleteCommand = CreateDeleteCommand(connection, change);
            return await deleteCommand.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1;
        }

        var nextRevision = await ResolveNextRevisionAsync(
            connection, new(change.Kind, change.Key, change.ExpectedRevision), token).ConfigureAwait(false);
        var payload = Protector(change.Kind, change.Key, nextRevision).Protect(change.Plaintext);
        await using var writeCommand = CreateUpsertCommand(connection, change, (nextRevision, payload));
        var committed = await writeCommand.ExecuteScalarAsync(token).ConfigureAwait(false);
        if (committed is not long committedRevision)
        {
            return false;
        }

        if (committedRevision != nextRevision)
        {
            throw new InvalidOperationException("Committed configuration revision diverged from protected revision.");
        }

        return true;
    }

    private async Task<long> ResolveNextRevisionAsync(
        NpgsqlConnection connection,
        ConfigurationRevisionTarget target,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT last_revision FROM {_watermarks} WHERE kind = @kind AND key = @key", connection);
        command.Parameters.AddWithValue("kind", target.Kind);
        command.Parameters.AddWithValue("key", target.Key);
        var watermark = await command.ExecuteScalarAsync(token).ConfigureAwait(false) is long last ? last : 0L;
        return Math.Max(watermark, target.BaseRevision) + 1;
    }

    private NpgsqlCommand CreateDeleteCommand(NpgsqlConnection connection, ConfigurationChange change)
    {
        var command = new NpgsqlCommand(
            $"DELETE FROM {_documents} WHERE kind = @kind AND key = @key AND revision = @revision", connection);
        command.Parameters.AddWithValue("kind", change.Kind);
        command.Parameters.AddWithValue("key", change.Key);
        command.Parameters.AddWithValue("revision", change.ExpectedRevision);
        return command;
    }

    private NpgsqlCommand CreateUpsertCommand(
        NpgsqlConnection connection,
        ConfigurationChange change,
        (long NextRevision, byte[] Payload) write)
    {
        var statement = change.ExpectedRevision == 0
            ? $"INSERT INTO {_documents} (kind, key, payload, revision) VALUES (@kind, @key, @payload, @next_revision) ON CONFLICT DO NOTHING RETURNING revision"
            : $"UPDATE {_documents} SET payload = @payload, revision = @next_revision WHERE kind = @kind AND key = @key AND revision = @revision RETURNING revision";
        var command = new NpgsqlCommand(statement, connection);
        command.Parameters.AddWithValue("kind", change.Kind);
        command.Parameters.AddWithValue("key", change.Key);
        command.Parameters.AddWithValue("revision", change.ExpectedRevision);
        command.Parameters.AddWithValue("next_revision", write.NextRevision);
        command.Parameters.AddWithValue("payload", NpgsqlDbType.Bytea, write.Payload);
        return command;
    }

    private IDataProtector Protector(string kind, string key, long revision)
        => protection.Provider.CreateProtector(
            "Honua.ConfigurationDocuments",
            kind,
            key,
            revision.ToString(CultureInfo.InvariantCulture));

    private readonly record struct ProtectedDocumentSlot(string Kind, string Key, long Revision);

    private byte[] UnprotectPayload(ProtectedDocumentSlot slot, byte[] payload)
    {
        try
        {
            return Protector(slot.Kind, slot.Key, slot.Revision).Unprotect(payload);
        }
        catch (CryptographicException exception)
        {
            throw new CryptographicException(
                $"Configuration document {slot.Kind}/{slot.Key} at revision {slot.Revision} cannot be decrypted. "
                + "Its encryption key is not available, or its data was not written for this document and revision. "
                + "Restore the key or the database backup, or delete the setting and save it again.",
                exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Configuration document {Kind}/{Key} could not be read.")]
    private static partial void DocumentUnreadable(ILogger logger, string kind, string key, Exception exception);
}

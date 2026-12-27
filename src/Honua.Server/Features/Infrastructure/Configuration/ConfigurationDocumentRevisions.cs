// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Features.Infrastructure.Configuration;

internal sealed record ConfigurationRevision
{
    public required long RevisionId { get; init; }

    public required string Change { get; init; }

    public long? DocumentRevision { get; init; }

    public required long Generation { get; init; }

    public long? RestoredFrom { get; init; }

    public required DateTimeOffset ChangedAt { get; init; }
}

internal enum ConfigurationUndoOutcome
{
    Undone,
    NothingToUndo,
    Superseded,
    RecreateRefused,
    Rejected
}

internal sealed record ConfigurationUndoResult(
    ConfigurationUndoOutcome Outcome,
    ConfigurationRevision? Revision = null,
    string? Message = null);

internal sealed record ConfigurationDocumentKey(string Kind, string Key);

// Whether an undo may bring back a document whose newest change deleted it.
internal enum DeletedDocumentUndo
{
    Refuse,
    Recreate
}

internal sealed record ConfigurationUndoScope(
    ConfigurationDocumentKey Document,
    DeletedDocumentUndo Deleted,
    Func<PostgresConfigurationDocuments, ConfigurationUndoRequest, CancellationToken, Task<ConfigurationUndoResult>>? Execute = null);

internal sealed record ConfigurationUndoValidation<T>(
    ConfigurationCollection<T> Collection,
    Func<IReadOnlyList<T>, T, string?> ValidateRestore)
    where T : class;

// The caller names the newest revision it saw; a later change by anyone else makes the undo Superseded.
internal sealed record ConfigurationUndoRequest(ConfigurationUndoScope Scope, long ExpectedRevisionId);

// Settings history: migration 212 records every document write as a revision under the generation it
// produced. Undo restores the state before the newest change as a new revision, so generations only rise.
internal sealed partial class PostgresConfigurationDocuments
{
    internal const int RevisionsKept = 32;
    private const string RevisionColumns = "revision_id, change, document_revision, generation, restored_from, changed_at";

    private string Revisions => database.Table("configuration_document_revisions");

    public Task<IReadOnlyList<ConfigurationRevision>> ListRevisionsAsync(ConfigurationDocumentKey document, CancellationToken cancellationToken)
        => database.ExecuteAsync<IReadOnlyList<ConfigurationRevision>>(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand($"""
                SELECT {RevisionColumns} FROM {Revisions}
                WHERE kind = @kind AND key = @key ORDER BY revision_id DESC LIMIT {RevisionsKept}
                """, connection);
            AddDocumentParameters(command, document);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            var revisions = new List<ConfigurationRevision>();
            while (await reader.ReadAsync(token).ConfigureAwait(false)) { revisions.Add(ReadRevision(reader)); }
            return revisions;
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    // An undo never discards a change its author did not see. Undoing an undo re-applies the change.
    public Task<ConfigurationUndoResult> UndoAsync(ConfigurationUndoRequest request, CancellationToken cancellationToken)
        => UndoCoreAsync(request, validateRestoreAsync: null, cancellationToken);

    public Task<ConfigurationUndoResult> UndoAsync<T>(
        ConfigurationUndoRequest request,
        ConfigurationUndoValidation<T> validation,
        CancellationToken cancellationToken)
        where T : class
        => UndoCoreAsync(
            request,
            (connection, previous, token) => ValidateRestoreAsync(connection, new UndoRestoreCheck<T>(validation, request.Scope.Document, previous), token),
            cancellationToken);

    private Task<ConfigurationUndoResult> UndoCoreAsync(
        ConfigurationUndoRequest request,
        Func<NpgsqlConnection, StoredRevision?, CancellationToken, Task<string?>>? validateRestoreAsync,
        CancellationToken cancellationToken)
        => database.ExecuteAsync<ConfigurationUndoResult>(async (connection, _, token) =>
        {
            await using var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
            await LockGenerationAsync(connection, token).ConfigureAwait(false);
            var pair = await ReadUndoPairAsync(connection, request.Scope.Document, token).ConfigureAwait(false);
            if (Refusal(pair, request) is { } refused)
            {
                return new ConfigurationUndoResult(refused);
            }
            if (validateRestoreAsync is not null
                && await validateRestoreAsync(connection, pair.Previous, token).ConfigureAwait(false) is { } rejection)
            {
                return new ConfigurationUndoResult(ConfigurationUndoOutcome.Rejected, Message: rejection);
            }
            if (!await ExecuteRestoreAsync(connection, new(request.Scope.Document, pair), token).ConfigureAwait(false))
            {
                return new ConfigurationUndoResult(ConfigurationUndoOutcome.Superseded);
            }
            var restored = await MarkRestoredAsync(connection, request, token).ConfigureAwait(false);
            await transaction.CommitSafelyAsync(token).ConfigureAwait(false);
            return new ConfigurationUndoResult(ConfigurationUndoOutcome.Undone, restored);
        }, StatementRepeat.NotAfterSend, cancellationToken);

    private async Task<string?> ValidateRestoreAsync<T>(
        NpgsqlConnection connection,
        UndoRestoreCheck<T> check,
        CancellationToken token)
        where T : class
    {
        if (check.Previous?.Payload is not { } payload)
        {
            return null;
        }

        var collection = check.Validation.Collection;
        var candidate = ReadDocument(collection, new(check.Document.Key, check.Previous.DocumentRevision, payload)).Value;
        var current = await ReadDocumentsInTransactionAsync(connection, collection, token).ConfigureAwait(false);
        return check.Validation.ValidateRestore(current, candidate);
    }

    private async Task<IReadOnlyList<T>> ReadDocumentsInTransactionAsync<T>(
        NpgsqlConnection connection,
        ConfigurationCollection<T> collection,
        CancellationToken token)
        where T : class
    {
        await using var command = new NpgsqlCommand(
            $"SELECT key, revision, payload FROM {_documents} WHERE kind = @kind ORDER BY key", connection);
        command.Parameters.AddWithValue("kind", collection.Kind);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var values = new List<T>();
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            var document = new ConfigurationDocument<byte[]>(reader.GetString(0), reader.GetInt64(1), reader.GetFieldValue<byte[]>(2));
            values.Add(ReadDocument(collection, document).Value);
        }

        return values;
    }

    private static ConfigurationUndoOutcome? Refusal(UndoPair pair, ConfigurationUndoRequest request)
    {
        var latest = pair.Latest;
        if (latest is null || latest.Change == "baseline" || (pair.Previous is null && latest.Change != "created"))
        {
            return ConfigurationUndoOutcome.NothingToUndo;
        }
        if (latest.RevisionId != request.ExpectedRevisionId)
        {
            return ConfigurationUndoOutcome.Superseded;
        }
        return latest.Change == "deleted" && request.Scope.Deleted == DeletedDocumentUndo.Refuse
            ? ConfigurationUndoOutcome.RecreateRefused
            : null;
    }

    private async Task<UndoPair> ReadUndoPairAsync(NpgsqlConnection connection, ConfigurationDocumentKey document, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT revision_id, change, payload, document_revision FROM {Revisions}
            WHERE kind = @kind AND key = @key ORDER BY revision_id DESC LIMIT 2
            """, connection);
        AddDocumentParameters(command, document);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var rows = new List<StoredRevision>(2);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            rows.Add(new StoredRevision
            {
                RevisionId = reader.GetInt64(0),
                Change = reader.GetString(1),
                Payload = reader.IsDBNull(2) ? null : reader.GetFieldValue<byte[]>(2),
                DocumentRevision = reader.IsDBNull(3) ? 0 : reader.GetInt64(3),
            });
        }
        return new UndoPair(rows.ElementAtOrDefault(0), rows.ElementAtOrDefault(1));
    }

    // The state before the newest change is the previous revision's payload; none (or a deletion) means the
    // document did not exist, so the restore deletes it. Re-encrypting the restored plaintext binds it to the
    // new monotonic revision number so old revisions cannot be replayed against a newer row.
    private async Task<bool> ExecuteRestoreAsync(
        NpgsqlConnection connection,
        UndoRestoreTarget target,
        CancellationToken token)
    {
        var (document, pair) = target;
        if (pair.Previous?.Payload is not { } previousPayload)
        {
            await using var deleteCommand = new NpgsqlCommand(
                $"DELETE FROM {_documents} WHERE kind = @kind AND key = @key", connection);
            AddDocumentParameters(deleteCommand, document);
            return await deleteCommand.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1;
        }

        var recreate = pair.Latest!.Change == "deleted";
        var baseRevision = recreate
            ? pair.Previous.DocumentRevision
            : await ReadCurrentRevisionAsync(connection, document, token).ConfigureAwait(false);
        if (!recreate && baseRevision == 0)
        {
            return false;
        }

        var plaintext = UnprotectPayload(
            new ProtectedDocumentSlot(document.Kind, document.Key, pair.Previous.DocumentRevision),
            previousPayload);
        var targetRevision = await ResolveNextRevisionAsync(
            connection, new(document.Kind, document.Key, baseRevision), token).ConfigureAwait(false);
        var restoredPayload = Protector(document.Kind, document.Key, targetRevision).Protect(plaintext);
        var write = new RestoredDocumentWrite(document, targetRevision, restoredPayload);
        return await CommitRestoredDocumentAsync(connection, new(write, recreate), token).ConfigureAwait(false);
    }

    private readonly record struct RestoreCommit(RestoredDocumentWrite Write, bool Recreate);

    private async Task<bool> CommitRestoredDocumentAsync(
        NpgsqlConnection connection,
        RestoreCommit commit,
        CancellationToken token)
    {
        await using var command = commit.Recreate
            ? CreateRecreateRestoreCommand(connection, commit.Write)
            : CreateUpdateRestoreCommand(connection, commit.Write);
        var committed = await command.ExecuteScalarAsync(token).ConfigureAwait(false);
        if (committed is not long committedRevision)
        {
            return false;
        }

        if (committedRevision != commit.Write.Revision)
        {
            throw new InvalidOperationException("Restored configuration revision diverged from protected revision.");
        }

        return true;
    }

    private async Task<long> ReadCurrentRevisionAsync(
        NpgsqlConnection connection,
        ConfigurationDocumentKey document,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT revision FROM {_documents} WHERE kind = @kind AND key = @key", connection);
        AddDocumentParameters(command, document);
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is long current ? current : 0L;
    }

    private NpgsqlCommand CreateRecreateRestoreCommand(NpgsqlConnection connection, RestoredDocumentWrite write)
        => CreateRestoreCommand(
            connection,
            $"INSERT INTO {_documents} (kind, key, payload, revision) VALUES (@kind, @key, @payload, @revision) ON CONFLICT DO NOTHING RETURNING revision",
            write);

    private NpgsqlCommand CreateUpdateRestoreCommand(NpgsqlConnection connection, RestoredDocumentWrite write)
        => CreateRestoreCommand(
            connection,
            $"UPDATE {_documents} SET payload = @payload, revision = @revision WHERE kind = @kind AND key = @key RETURNING revision",
            write);

    private static NpgsqlCommand CreateRestoreCommand(
        NpgsqlConnection connection,
        string statement,
        RestoredDocumentWrite write)
    {
        var command = new NpgsqlCommand(statement, connection);
        AddDocumentParameters(command, write.Document);
        command.Parameters.AddWithValue("revision", write.Revision);
        command.Parameters.AddWithValue("payload", NpgsqlDbType.Bytea, write.Payload);
        return command;
    }

    // At this point the undone revision is the expected one, so the request names it.
    private async Task<ConfigurationRevision> MarkRestoredAsync(
        NpgsqlConnection connection, ConfigurationUndoRequest request, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"""
            UPDATE {Revisions} SET restored_from = @undone
            WHERE revision_id = (SELECT max(revision_id) FROM {Revisions} WHERE kind = @kind AND key = @key)
            RETURNING {RevisionColumns}
            """, connection);
        AddDocumentParameters(command, request.Scope.Document);
        command.Parameters.AddWithValue("undone", request.ExpectedRevisionId);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The restored settings revision was not recorded.");
        }
        return ReadRevision(reader);
    }

    private static void AddDocumentParameters(NpgsqlCommand command, ConfigurationDocumentKey document)
    {
        command.Parameters.AddWithValue("kind", document.Kind);
        command.Parameters.AddWithValue("key", document.Key);
    }

    private static ConfigurationRevision ReadRevision(NpgsqlDataReader reader) => new()
    {
        RevisionId = reader.GetInt64(0),
        Change = reader.GetString(1),
        DocumentRevision = reader.IsDBNull(2) ? null : reader.GetInt64(2),
        Generation = reader.GetInt64(3),
        RestoredFrom = reader.IsDBNull(4) ? null : reader.GetInt64(4),
        ChangedAt = reader.GetFieldValue<DateTimeOffset>(5),
    };

    private sealed record StoredRevision
    {
        public required long RevisionId { get; init; }

        public required string Change { get; init; }

        public byte[]? Payload { get; init; }

        public long DocumentRevision { get; init; }
    }

    private sealed record UndoPair(StoredRevision? Latest, StoredRevision? Previous);

    private readonly record struct UndoRestoreTarget(ConfigurationDocumentKey Document, UndoPair Pair);

    private readonly record struct RestoredDocumentWrite(ConfigurationDocumentKey Document, long Revision, byte[] Payload);

    private readonly record struct UndoRestoreCheck<T>(
        ConfigurationUndoValidation<T> Validation,
        ConfigurationDocumentKey Document,
        StoredRevision? Previous)
        where T : class;
}

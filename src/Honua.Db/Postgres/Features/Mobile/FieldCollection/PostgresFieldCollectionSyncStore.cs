// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Mobile.FieldCollection.Abstractions;
using Honua.Core.Features.Mobile.FieldCollection.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Mobile.FieldCollection;

internal sealed class PostgresFieldCollectionSyncStore : IFieldCollectionSyncStore
{
    // Committed high-watermark for FieldCollection sync. The shared
    // honua.sync_generation sequence reports its last allocated value,
    // which can be ahead of any committed change row whenever a writer
    // has called nextval but not yet committed. Reading from the changes
    // table â€” which is only visible to other sessions after commit â€”
    // gives a watermark that the puller can advance to without skipping
    // an in-flight write. Pulls bound their SELECT by this watermark, so
    // the watermark and the returned changes share a single committed
    // view.
    private const string CurrentGenerationSql =
        "SELECT COALESCE(MAX(generation), 0) FROM honua.fieldcollection_changes";

    private const string GetCursorSql = """
        INSERT INTO honua.fieldcollection_sync_cursors (client_id, last_sync_generation, updated_at)
        VALUES (@client_id, 0, now())
        ON CONFLICT (client_id) DO UPDATE
            SET last_sync_generation = honua.fieldcollection_sync_cursors.last_sync_generation
        RETURNING last_sync_generation
        """;

    private const string SelectChangesSql = """
        SELECT generation, feature_id, layer_id, operation, version, payload, changed_at
        FROM honua.fieldcollection_changes
        WHERE generation > @since_generation AND generation <= @watermark
        ORDER BY generation
        LIMIT @limit
        """;

    private const string AdvanceCursorSql = """
        INSERT INTO honua.fieldcollection_sync_cursors (client_id, last_sync_generation, updated_at)
        VALUES (@client_id, @generation, now())
        ON CONFLICT (client_id) DO UPDATE
            SET last_sync_generation = GREATEST(
                    honua.fieldcollection_sync_cursors.last_sync_generation,
                    EXCLUDED.last_sync_generation),
                updated_at = now()
        """;

    private const string RequestFingerprintPropertyName = "RequestFingerprint";

    private const string LookupIdempotencyResponseSql = """
        SELECT feature_id, layer_id, operation, response_payload
        FROM honua.fieldcollection_pushed_changes
        WHERE client_id = @client_id AND change_id = @change_id
        """;

    private const string SelectFeatureSql = """
        SELECT version, payload, is_deleted
        FROM honua.fieldcollection_features
        WHERE feature_id = @feature_id AND layer_id = @layer_id
        FOR UPDATE
        """;

    private const string UpsertFeatureSql = """
        INSERT INTO honua.fieldcollection_features (feature_id, layer_id, version, payload, is_deleted, updated_at)
        VALUES (@feature_id, @layer_id, @version, @payload, @is_deleted, now())
        ON CONFLICT (feature_id, layer_id) DO UPDATE
            SET version = EXCLUDED.version,
                payload = EXCLUDED.payload,
                is_deleted = EXCLUDED.is_deleted,
                updated_at = now()
        """;

    private const string AppendChangeSql = """
        INSERT INTO honua.fieldcollection_changes (
            generation, feature_id, layer_id, operation, version, payload, changed_at)
        VALUES (
            @generation, @feature_id, @layer_id, @operation, @version, @payload, @changed_at)
        """;

    private const string AdvanceSyncGenerationSql =
        "SELECT nextval('honua.sync_generation')";

    private const string InsertIdempotencyRecordSql = """
        INSERT INTO honua.fieldcollection_pushed_changes (
            client_id, change_id, feature_id, layer_id, operation, outcome, response_payload, pushed_at)
        VALUES (
            @client_id, @change_id, @feature_id, @layer_id, @operation, @outcome, @response_payload, now())
        """;

    // Two-key advisory lock keyed by (namespace, hashtext("<client_id>:<change_id>")).
    // pg_advisory_xact_lock serializes concurrent pushes that share a (client_id, change_id)
    // idempotency key; the lock is released on commit or rollback so we never leak it across
    // requests. The key is scoped by client_id to match the (client_id, change_id) idempotency
    // PK â€” two devices sharing one API key but minting the same change_id are distinct
    // idempotency keys and must not serialize against (or dedup as) each other. The namespace
    // constant keeps this lock space distinct from other features (e.g. raster import) that
    // also use advisory locks.
    private const int FieldCollectionPushLockNamespace = 0x0894_FC5C;

    // Feature-identity advisory lock keyed by (namespace, hashtext("<layer_id>:<feature_id>")).
    // Serializes concurrent pushes targeting the same (feature_id, layer_id) regardless of
    // change_id. Required because SELECT … FOR UPDATE on fieldcollection_features only locks
    // an existing row â€” concurrent inserts for an absent feature would otherwise both read
    // current=null, both resolve as Applied, and the unconditional ON CONFLICT DO UPDATE
    // upsert would let the second silently overwrite the first. The namespace constant is
    // distinct from FieldCollectionPushLockNamespace so changeId and feature locks never
    // alias inside the FieldCollection lock space.
    private const int FieldCollectionFeatureLockNamespace = 0x0894_FC5F;

    private const string AcquireChangeIdLockSql =
        "SELECT pg_advisory_xact_lock(@namespace, hashtext(@change_lock_key))";

    // Generation-allocation advisory lock. nextval('honua.sync_generation') runs inside the
    // push transaction, so without serialization two concurrent pushes to DIFFERENT features
    // can commit in inverted generation order: a pull then observes the higher generation as
    // the committed MAX(generation) watermark, the client acks it, and the lower-generation
    // change that commits afterwards falls permanently below the cursor â€” silent data loss.
    // Taking this transaction-scoped lock immediately before nextval and holding it through
    // commit makes generation order equal commit order for fieldcollection_changes writers,
    // so the committed-MAX watermark can never skip an in-flight lower generation. The lock
    // is acquired AFTER the changeId/feature locks (never the reverse), so no cycle exists.
    private const int FieldCollectionGenerationLockNamespace = 0x0894_FC60;

    private const string AcquireGenerationLockSql =
        "SELECT pg_advisory_xact_lock(@namespace, 0)";

    private const string AcquireFeatureLockSql =
        "SELECT pg_advisory_xact_lock(@namespace, hashtext(@feature_lock_key))";

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;

    public PostgresFieldCollectionSyncStore(IAdoNetDatabaseConnectionProvider connectionProvider)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
    }

    public async Task<long> GetCurrentGenerationAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(CurrentGenerationSql, connection);

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is long gen ? gen : 0;
    }

    public async Task<FieldCollectionSyncCursor> GetSyncCursorAsync(
        string clientId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(GetCursorSql, connection);
        command.Parameters.AddWithValue("client_id", NpgsqlDbType.Text, clientId);

        var lastSyncGeneration = (long?)await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L;
        return new FieldCollectionSyncCursor
        {
            ClientId = clientId,
            LastSyncGeneration = lastSyncGeneration,
        };
    }

    public async Task<FieldCollectionChangesPage> GetChangesAsync(
        string clientId,
        long sinceGeneration,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentOutOfRangeException.ThrowIfNegative(sinceGeneration);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        var fetchLimit = limit + 1;
        var changes = new List<FieldCollectionChange>(Math.Min(limit, 256));
        long currentGeneration;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);

        // Capture the committed watermark first, then bound the changes SELECT
        // by it. Reading the watermark after the SELECT would let a row that
        // commits in between escape the result page while still advancing the
        // returned cursor past it. With this order, every returned change has
        // generation in (sinceGeneration, currentGeneration] and the suggested
        // nextCursor never exceeds currentGeneration.
        await using (var generationCmd = new NpgsqlCommand(CurrentGenerationSql, connection))
        {
            var result = await generationCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            currentGeneration = result is long gen ? gen : 0L;
        }

        await using (var selectCmd = new NpgsqlCommand(SelectChangesSql, connection))
        {
            selectCmd.Parameters.AddWithValue("since_generation", NpgsqlDbType.Bigint, sinceGeneration);
            selectCmd.Parameters.AddWithValue("watermark", NpgsqlDbType.Bigint, currentGeneration);
            selectCmd.Parameters.AddWithValue("limit", NpgsqlDbType.Integer, fetchLimit);

            await using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var generation = reader.GetInt64(0);
                var featureId = reader.GetString(1);
                var layerId = reader.GetInt32(2);
                var operation = (FieldCollectionChangeOperation)reader.GetInt16(3);
                var version = reader.GetInt64(4);
                var payloadJson = reader.IsDBNull(5) ? null : reader.GetFieldValue<string>(5);
                var changedAt = reader.GetFieldValue<DateTimeOffset>(6);

                changes.Add(new FieldCollectionChange
                {
                    Generation = generation,
                    FeatureId = featureId,
                    LayerId = layerId,
                    Operation = operation,
                    Version = version,
                    Timestamp = changedAt,
                    FeaturePayloadJson = payloadJson,
                });
            }
        }

        var hasMore = changes.Count > limit;
        if (hasMore)
        {
            changes.RemoveRange(limit, changes.Count - limit);
        }

        // Pure-read pull: never write to honua.fieldcollection_sync_cursors here.
        // The server cursor is advanced only by the explicit ack endpoint after
        // the client has durably persisted its applied changes. Without this
        // separation, an HTTP response served before the client's local apply
        // would silently advance the server cursor past changes the client
        // never wrote to disk. nextCursor is bounded by currentGeneration so a
        // future or poisoned sinceGeneration cannot leak into the response.
        var nextCursor = changes.Count > 0
            ? changes[^1].Generation
            : currentGeneration;

        return new FieldCollectionChangesPage
        {
            Changes = changes,
            ServerGeneration = currentGeneration,
            NextCursor = nextCursor,
            HasMore = hasMore,
        };
    }

    public async Task RecordSyncCursorAsync(
        string clientId,
        long lastSyncGeneration,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentOutOfRangeException.ThrowIfNegative(lastSyncGeneration);

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);

        // Reject values past the committed watermark so a misbehaving client
        // cannot poison the stored cursor with a future generation. The watermark
        // read and the upsert run on the same connection in autocommit mode.
        // Concurrent writers can only push the watermark higher; a value that
        // satisfied the check here would still be valid afterward, so a single
        // statement-level snapshot suffices and we do not need an explicit
        // transaction. The GREATEST clamp on the upsert ensures monotonicity even
        // under concurrent ack races for the same clientId.
        long currentGeneration;
        await using (var generationCmd = new NpgsqlCommand(CurrentGenerationSql, connection))
        {
            var result = await generationCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            currentGeneration = result is long gen ? gen : 0L;
        }

        if (lastSyncGeneration > currentGeneration)
        {
            throw new ArgumentOutOfRangeException(
                nameof(lastSyncGeneration),
                lastSyncGeneration,
                "lastSyncGeneration must not exceed the current committed server generation.");
        }

        await using var advanceCmd = new NpgsqlCommand(AdvanceCursorSql, connection);
        advanceCmd.Parameters.AddWithValue("client_id", NpgsqlDbType.Text, clientId);
        advanceCmd.Parameters.AddWithValue("generation", NpgsqlDbType.Bigint, lastSyncGeneration);
        _ = await advanceCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<FieldCollectionPushResult> PushChangeAsync(
        string clientId,
        FieldCollectionPushRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentNullException.ThrowIfNull(request);

        var requestFingerprint = ComputeRequestFingerprint(request);
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);

        // Fast path: a previous request with this (client_id, change_id) committed an
        // idempotency record outside any transaction, so we can return it without
        // taking the advisory lock or starting a transaction. Scoping by client_id is
        // required so that two devices sharing one API key but minting the same
        // change_id are not deduped against each other.
        var existing = await TryReadIdempotencyResponseAsync(
                connection, clientId, request, requestFingerprint, cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        // ReadCommitted is required so that the post-advisory-lock idempotency
        // re-read sees the winner's freshly committed row. Under RepeatableRead
        // the loser's snapshot is fixed at the first statement (the lock
        // acquisition), which precedes the winner's commit â€” the loser would
        // see count=0 and fall through to a unique-violation. Per-statement
        // snapshots under ReadCommitted give us a fresh visibility horizon
        // immediately after each advisory lock is released.
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);

        FieldCollectionPushResult result;
        try
        {
            // Serialize concurrent duplicate-changeId requests. The transaction-scoped
            // advisory lock guarantees the loser waits until the winner commits its
            // idempotency row, then the post-lock read returns the stored response â€”
            // never a unique-violation surfaced as a 5xx.
            await AcquireChangeIdLockAsync(connection, transaction, clientId, request.ChangeId, cancellationToken).ConfigureAwait(false);

            existing = await TryReadIdempotencyResponseAsync(
                    connection, clientId, request, requestFingerprint, transaction, cancellationToken)
                .ConfigureAwait(false);
            if (existing is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return existing;
            }

            // Serialize concurrent pushes that target the same (feature_id, layer_id),
            // regardless of change_id. The SELECT … FOR UPDATE below only serializes
            // the existing-row case; for an absent feature, two distinct change_ids
            // could both observe current=null and both resolve their inserts as
            // Applied. The feature advisory lock closes that race so the second
            // entrant re-reads the freshly committed row and resolves as Conflict.
            await AcquireFeatureLockAsync(connection, transaction, request.FeatureId, request.LayerId, cancellationToken).ConfigureAwait(false);

            var current = await ReadCurrentFeatureAsync(connection, transaction, request.FeatureId, request.LayerId, cancellationToken).ConfigureAwait(false);
            result = ResolveOutcome(request, current);

            if (result.Outcome == FieldCollectionPushOutcome.Applied)
            {
                // Hold the generation-allocation lock from nextval through commit so generation
                // order equals commit order; see FieldCollectionGenerationLockNamespace.
                await AcquireGenerationLockAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                var generation = await NextGenerationAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                var payloadJson = request.Operation == FieldCollectionChangeOperation.Delete ? null : request.FeaturePayloadJson;

                // Every Applied outcome produced by ResolveInsert/ResolveUpdate/ResolveDelete
                // (via ResolveOutcome) always assigns Version; it is only null for non-Applied
                // outcomes. Capture once as a non-nullable local so both calls below share the
                // same provably-non-null value instead of repeated nullable dereferences.
                if (result.Version is not { } appliedVersion)
                {
                    throw new InvalidOperationException("Applied field-collection push result must have a Version.");
                }

                await UpsertFeatureAsync(
                    connection,
                    transaction,
                    request.FeatureId,
                    request.LayerId,
                    appliedVersion,
                    payloadJson,
                    isDeleted: request.Operation == FieldCollectionChangeOperation.Delete,
                    cancellationToken).ConfigureAwait(false);

                await AppendChangeAsync(
                    connection,
                    transaction,
                    generation,
                    request.FeatureId,
                    request.LayerId,
                    request.Operation,
                    appliedVersion,
                    payloadJson,
                    request.Timestamp ?? DateTimeOffset.UtcNow,
                    cancellationToken).ConfigureAwait(false);

                result = result with { ServerGeneration = generation };
            }
            else
            {
                var currentGeneration = await ReadCurrentGenerationAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                result = result with { ServerGeneration = currentGeneration };
            }

            await WriteIdempotencyRecordAsync(
                    connection, transaction, clientId, request, requestFingerprint, result, cancellationToken)
                .ConfigureAwait(false);
            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await RollbackWithoutMaskingAsync(transaction.RollbackAsync).ConfigureAwait(false);
            throw;
        }

        return result;
    }

    internal static async Task RollbackWithoutMaskingAsync(Func<CancellationToken, Task> rollback)
    {
        try
        {
            await rollback(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Preserve the original failure when rollback also fails (for example, on a dropped connection).
        }
    }

    private static FieldCollectionPushResult ResolveOutcome(
        FieldCollectionPushRequest request,
        ServerFeatureSnapshot? current)
    {
        switch (request.Operation)
        {
            case FieldCollectionChangeOperation.Insert:
                return ResolveInsert(request, current);
            case FieldCollectionChangeOperation.Update:
                return ResolveUpdate(request, current);
            case FieldCollectionChangeOperation.Delete:
                return ResolveDelete(request, current);
            default:
                return new FieldCollectionPushResult
                {
                    ChangeId = request.ChangeId,
                    Outcome = FieldCollectionPushOutcome.Rejected,
                    ServerGeneration = 0,
                    RejectionReason = "Unsupported operation.",
                };
        }
    }

    private static FieldCollectionPushResult ResolveInsert(
        FieldCollectionPushRequest request,
        ServerFeatureSnapshot? current)
    {
        if (string.IsNullOrWhiteSpace(request.FeaturePayloadJson))
        {
            return new FieldCollectionPushResult
            {
                ChangeId = request.ChangeId,
                Outcome = FieldCollectionPushOutcome.Rejected,
                ServerGeneration = 0,
                RejectionReason = "Insert payload is required.",
            };
        }

        if (current is { IsDeleted: false })
        {
            return new FieldCollectionPushResult
            {
                ChangeId = request.ChangeId,
                Outcome = FieldCollectionPushOutcome.Conflict,
                ServerGeneration = 0,
                ConflictType = FieldCollectionConflictType.UpdateUpdate,
                ServerVersion = current.Version,
                ServerFeaturePayloadJson = current.PayloadJson,
            };
        }

        var version = current is null ? 1L : current.Version + 1;
        return new FieldCollectionPushResult
        {
            ChangeId = request.ChangeId,
            Outcome = FieldCollectionPushOutcome.Applied,
            ServerGeneration = 0,
            Version = version,
        };
    }

    private static FieldCollectionPushResult ResolveUpdate(
        FieldCollectionPushRequest request,
        ServerFeatureSnapshot? current)
    {
        if (string.IsNullOrWhiteSpace(request.FeaturePayloadJson))
        {
            return new FieldCollectionPushResult
            {
                ChangeId = request.ChangeId,
                Outcome = FieldCollectionPushOutcome.Rejected,
                ServerGeneration = 0,
                RejectionReason = "Update payload is required.",
            };
        }

        if (request.BaseVersion is null)
        {
            return new FieldCollectionPushResult
            {
                ChangeId = request.ChangeId,
                Outcome = FieldCollectionPushOutcome.Rejected,
                ServerGeneration = 0,
                RejectionReason = "Update requires baseVersion.",
            };
        }

        if (current is null)
        {
            return new FieldCollectionPushResult
            {
                ChangeId = request.ChangeId,
                Outcome = FieldCollectionPushOutcome.Conflict,
                ServerGeneration = 0,
                ConflictType = FieldCollectionConflictType.UpdateDelete,
            };
        }

        if (current.IsDeleted)
        {
            return new FieldCollectionPushResult
            {
                ChangeId = request.ChangeId,
                Outcome = FieldCollectionPushOutcome.Conflict,
                ServerGeneration = 0,
                ConflictType = FieldCollectionConflictType.UpdateDelete,
                ServerVersion = current.Version,
                ServerFeaturePayloadJson = current.PayloadJson,
            };
        }

        if (current.Version != request.BaseVersion.Value)
        {
            return new FieldCollectionPushResult
            {
                ChangeId = request.ChangeId,
                Outcome = FieldCollectionPushOutcome.Conflict,
                ServerGeneration = 0,
                ConflictType = FieldCollectionConflictType.UpdateUpdate,
                ServerVersion = current.Version,
                ServerFeaturePayloadJson = current.PayloadJson,
            };
        }

        return new FieldCollectionPushResult
        {
            ChangeId = request.ChangeId,
            Outcome = FieldCollectionPushOutcome.Applied,
            ServerGeneration = 0,
            Version = current.Version + 1,
        };
    }

    private static FieldCollectionPushResult ResolveDelete(
        FieldCollectionPushRequest request,
        ServerFeatureSnapshot? current)
    {
        if (request.BaseVersion is null)
        {
            return new FieldCollectionPushResult
            {
                ChangeId = request.ChangeId,
                Outcome = FieldCollectionPushOutcome.Rejected,
                ServerGeneration = 0,
                RejectionReason = "Delete requires baseVersion.",
            };
        }

        if (current is null)
        {
            // The feature never existed on the server, so a delete is vacuously satisfied.
            return new FieldCollectionPushResult
            {
                ChangeId = request.ChangeId,
                Outcome = FieldCollectionPushOutcome.Applied,
                ServerGeneration = 0,
                Version = 1L,
            };
        }

        if (current.IsDeleted)
        {
            // Someone else already deleted the feature. This is the delete-vs-delete conflict the wire
            // contract declares: reporting it as an idempotently-applied delete would hide the
            // divergence from the field client.
            //
            // A genuine retry of the client's OWN delete never reaches here — replays are served from
            // the (client_id, change_id) idempotency record before conflict resolution runs — so there
            // is deliberately no version-adjacency heuristic here. Guessing "the tombstone is one
            // version ahead, so it must be my own delete" would silently swallow the ordinary case of
            // two clients deleting from the same base version, which is exactly the conflict an
            // operator needs to see.
            return new FieldCollectionPushResult
            {
                ChangeId = request.ChangeId,
                Outcome = FieldCollectionPushOutcome.Conflict,
                ServerGeneration = 0,
                ConflictType = FieldCollectionConflictType.DeleteDelete,
                ServerVersion = current.Version,
                ServerFeaturePayloadJson = current.PayloadJson,
            };
        }

        if (current.Version != request.BaseVersion.Value)
        {
            return new FieldCollectionPushResult
            {
                ChangeId = request.ChangeId,
                Outcome = FieldCollectionPushOutcome.Conflict,
                ServerGeneration = 0,
                ConflictType = FieldCollectionConflictType.DeleteUpdate,
                ServerVersion = current.Version,
                ServerFeaturePayloadJson = current.PayloadJson,
            };
        }

        return new FieldCollectionPushResult
        {
            ChangeId = request.ChangeId,
            Outcome = FieldCollectionPushOutcome.Applied,
            ServerGeneration = 0,
            Version = current.Version + 1,
        };
    }

    private static async Task<ServerFeatureSnapshot?> ReadCurrentFeatureAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string featureId,
        int layerId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(SelectFeatureSql, connection, transaction);
        command.Parameters.AddWithValue("feature_id", NpgsqlDbType.Text, featureId);
        command.Parameters.AddWithValue("layer_id", NpgsqlDbType.Integer, layerId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var version = reader.GetInt64(0);
        var payloadJson = reader.IsDBNull(1) ? null : reader.GetFieldValue<string>(1);
        var isDeleted = reader.GetBoolean(2);
        return new ServerFeatureSnapshot(version, payloadJson, isDeleted);
    }

    private static async Task UpsertFeatureAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string featureId,
        int layerId,
        long version,
        string? payloadJson,
        bool isDeleted,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(UpsertFeatureSql, connection, transaction);
        command.Parameters.AddWithValue("feature_id", NpgsqlDbType.Text, featureId);
        command.Parameters.AddWithValue("layer_id", NpgsqlDbType.Integer, layerId);
        command.Parameters.AddWithValue("version", NpgsqlDbType.Bigint, version);
        command.Parameters.AddWithValue("payload", NpgsqlDbType.Jsonb, (object?)payloadJson ?? DBNull.Value);
        command.Parameters.AddWithValue("is_deleted", NpgsqlDbType.Boolean, isDeleted);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task AppendChangeAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long generation,
        string featureId,
        int layerId,
        FieldCollectionChangeOperation operation,
        long version,
        string? payloadJson,
        DateTimeOffset changedAt,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(AppendChangeSql, connection, transaction);
        command.Parameters.AddWithValue("generation", NpgsqlDbType.Bigint, generation);
        command.Parameters.AddWithValue("feature_id", NpgsqlDbType.Text, featureId);
        command.Parameters.AddWithValue("layer_id", NpgsqlDbType.Integer, layerId);
        command.Parameters.AddWithValue("operation", NpgsqlDbType.Smallint, (short)operation);
        command.Parameters.AddWithValue("version", NpgsqlDbType.Bigint, version);
        command.Parameters.AddWithValue("payload", NpgsqlDbType.Jsonb, (object?)payloadJson ?? DBNull.Value);
        command.Parameters.AddWithValue("changed_at", NpgsqlDbType.TimestampTz, changedAt.ToUniversalTime());
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<long> NextGenerationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(AdvanceSyncGenerationSql, connection, transaction);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is long gen ? gen : 0;
    }

    private static async Task<long> ReadCurrentGenerationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(CurrentGenerationSql, connection, transaction);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is long gen ? gen : 0;
    }

    private static async Task WriteIdempotencyRecordAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string clientId,
        FieldCollectionPushRequest request,
        string requestFingerprint,
        FieldCollectionPushResult result,
        CancellationToken cancellationToken)
    {
        var serializedResponse = SerializeIdempotencyResponse(result, requestFingerprint);

        await using var command = new NpgsqlCommand(InsertIdempotencyRecordSql, connection, transaction);
        command.Parameters.AddWithValue("client_id", NpgsqlDbType.Text, clientId);
        command.Parameters.AddWithValue("change_id", NpgsqlDbType.Text, request.ChangeId);
        command.Parameters.AddWithValue("feature_id", NpgsqlDbType.Text, request.FeatureId);
        command.Parameters.AddWithValue("layer_id", NpgsqlDbType.Integer, request.LayerId);
        command.Parameters.AddWithValue("operation", NpgsqlDbType.Smallint, (short)request.Operation);
        command.Parameters.AddWithValue("outcome", NpgsqlDbType.Smallint, (short)result.Outcome);
        command.Parameters.AddWithValue("response_payload", NpgsqlDbType.Jsonb, serializedResponse);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task AcquireChangeIdLockAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string clientId,
        string changeId,
        CancellationToken cancellationToken)
    {
        // Composite key uses a colon separator between client_id and change_id so
        // that "<a>" + "<b...>" cannot alias a different "<ab>" + "<...>" pair, and
        // so the lock partitions on the same (client_id, change_id) key the
        // idempotency table is now keyed by. hashtext collisions remain possible â€”
        // they only cause unnecessary serialization between unrelated keys, never
        // correctness regressions.
        var lockKey = string.Create(
            CultureInfo.InvariantCulture,
            $"{clientId}:{changeId}");

        await using var command = new NpgsqlCommand(AcquireChangeIdLockSql, connection, transaction);
        command.Parameters.AddWithValue("namespace", NpgsqlDbType.Integer, FieldCollectionPushLockNamespace);
        command.Parameters.AddWithValue("change_lock_key", NpgsqlDbType.Text, lockKey);
        _ = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task AcquireFeatureLockAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string featureId,
        int layerId,
        CancellationToken cancellationToken)
    {
        // Composite key uses a colon separator between layer_id and feature_id so
        // that "<n>" + "<m...>" cannot alias a different "<nm>" + "<...>" pair.
        // hashtext collisions remain possible â€” they only cause unnecessary
        // serialization between unrelated features, never correctness regressions.
        var lockKey = string.Create(
            CultureInfo.InvariantCulture,
            $"{layerId}:{featureId}");

        await using var command = new NpgsqlCommand(AcquireFeatureLockSql, connection, transaction);
        command.Parameters.AddWithValue("namespace", NpgsqlDbType.Integer, FieldCollectionFeatureLockNamespace);
        command.Parameters.AddWithValue("feature_lock_key", NpgsqlDbType.Text, lockKey);
        _ = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task AcquireGenerationLockAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(AcquireGenerationLockSql, connection, transaction);
        command.Parameters.AddWithValue("namespace", NpgsqlDbType.Integer, FieldCollectionGenerationLockNamespace);
        _ = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    private static Task<FieldCollectionPushResult?> TryReadIdempotencyResponseAsync(
        NpgsqlConnection connection,
        string clientId,
        FieldCollectionPushRequest request,
        string requestFingerprint,
        CancellationToken cancellationToken)
        => TryReadIdempotencyResponseAsync(connection, clientId, request, requestFingerprint, transaction: null, cancellationToken);

    private static async Task<FieldCollectionPushResult?> TryReadIdempotencyResponseAsync(
        NpgsqlConnection connection,
        string clientId,
        FieldCollectionPushRequest request,
        string requestFingerprint,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(LookupIdempotencyResponseSql, connection, transaction);
        command.Parameters.AddWithValue("client_id", NpgsqlDbType.Text, clientId);
        command.Parameters.AddWithValue("change_id", NpgsqlDbType.Text, request.ChangeId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var storedFeatureId = reader.GetString(0);
        var storedLayerId = reader.GetInt32(1);
        var storedOperation = (FieldCollectionChangeOperation)reader.GetInt16(2);
        var json = reader.GetString(3);

        EnsureMatchingIdempotencyRecord(
            request, requestFingerprint, storedFeatureId, storedLayerId, storedOperation, json);

        return JsonSerializer.Deserialize(json, FieldCollectionSyncStoreJsonContext.Default.FieldCollectionPushResult);
    }

    internal static string ComputeRequestFingerprint(FieldCollectionPushRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("featureId", request.FeatureId);
            writer.WriteNumber("layerId", request.LayerId);
            writer.WriteNumber("operation", (short)request.Operation);
            if (request.BaseVersion.HasValue)
            {
                writer.WriteNumber("baseVersion", request.BaseVersion.Value);
            }
            else
            {
                writer.WriteNull("baseVersion");
            }

            writer.WritePropertyName("payload");
            WriteCanonicalJsonPayload(writer, request.FeaturePayloadJson);
            writer.WriteEndObject();
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    internal static string SerializeIdempotencyResponse(FieldCollectionPushResult result, string requestFingerprint)
    {
        var baseBytes = JsonSerializer.SerializeToUtf8Bytes(
            result, FieldCollectionSyncStoreJsonContext.Default.FieldCollectionPushResult);
        using var document = JsonDocument.Parse(baseBytes);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                property.WriteTo(writer);
            }

            writer.WriteString(RequestFingerprintPropertyName, requestFingerprint);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal static void EnsureMatchingIdempotencyRecord(
        FieldCollectionPushRequest request,
        string requestFingerprint,
        string storedFeatureId,
        int storedLayerId,
        FieldCollectionChangeOperation storedOperation,
        string storedResponseJson)
    {
        if (!string.Equals(storedFeatureId, request.FeatureId, StringComparison.Ordinal) ||
            storedLayerId != request.LayerId ||
            storedOperation != request.Operation)
        {
            throw new ResourceConflictException(
                "ChangeId is already associated with a different field-collection push request.");
        }

        using var document = JsonDocument.Parse(storedResponseJson);
        if (document.RootElement.TryGetProperty(RequestFingerprintPropertyName, out var storedFingerprint) &&
            storedFingerprint.ValueKind == JsonValueKind.String &&
            !string.Equals(storedFingerprint.GetString(), requestFingerprint, StringComparison.Ordinal))
        {
            throw new ResourceConflictException(
                "ChangeId is already associated with a different field-collection push request.");
        }
    }

    private static void WriteCanonicalJsonPayload(Utf8JsonWriter writer, string? payloadJson)
    {
        if (payloadJson is null)
        {
            writer.WriteNullValue();
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            WriteCanonicalJsonElement(writer, document.RootElement);
        }
        catch (JsonException)
        {
            writer.WriteStringValue(payloadJson);
        }
    }

    private static void WriteCanonicalJsonElement(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var properties = element.EnumerateObject().OrderBy(static prop => prop.Name, StringComparer.Ordinal);
                writer.WriteStartObject();
                foreach (var property in properties)
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonicalJsonElement(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonicalJsonElement(writer, item);
                }

                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private sealed record ServerFeatureSnapshot(long Version, string? PayloadJson, bool IsDeleted);
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Attachments;
using NetTopologySuite.IO;
using Npgsql;
using NpgsqlTypes;

using Honua.Db.Postgres.Features.Infrastructure;
namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureDataAccess
{
    private static void ValidateGeometrySrid(byte[]? geometry, int? layerSrid)
    {
        if (geometry == null || geometry.Length == 0 || !layerSrid.HasValue || layerSrid.Value <= 0)
        {
            return;
        }

        var srid = GetGeometrySrid(geometry);
        if (!srid.HasValue || srid.Value == 0)
        {
            return;
        }

        if (srid.Value != layerSrid.Value)
        {
            throw new ArgumentException(
                $"Geometry SRID {srid.Value} does not match layer SRID {layerSrid.Value}.");
        }
    }

    private static int? GetGeometrySrid(byte[] geometry)
    {
        try
        {
            var reader = new WKBReader();
            var parsed = reader.Read(geometry);
            return parsed.SRID > 0 ? parsed.SRID : 0;
        }
        catch (Exception ex) when (ex is ParseException or FormatException)
        {
            throw new ArgumentException("Invalid geometry WKB.", ex);
        }
    }

    private async Task<(ImmutableArray<long> createdIds, ImmutableArray<EditOperationResult> results)> ProcessCreatesWithResultsAsync(
        int layerId,
        ImmutableArray<Feature> features,
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        SqlFragment? writeCheck,
        CancellationToken cancellationToken)
    {
        if (features.Length == 0)
        {
            return (ImmutableArray<long>.Empty, ImmutableArray<EditOperationResult>.Empty);
        }

        // When an outbox scope is active we serialize creates so the per-row snapshot
        // returned by CreateWithConnectionAsync can drive the outbox factory. The fast
        // bulk INSERT path returns ids only and would force a second projection just to
        // satisfy the outbox payload â€” single-row inserts give us the snapshot directly
        // and remain inside the same connection/transaction so atomicity is preserved.
        // TryUseTransactionalOutbox throws when scope is active but the repository is
        // missing so the wiring error surfaces here instead of silently picking the bulk
        // path that would skip the outbox writes.
        var outboxActive = TryUseTransactionalOutbox(out _);

        // Replica uploads also require the row transaction so provenance is stamped atomically.
        // A row-level security write check does too: each row is re-selected with the
        // caller's predicate and rolled back when it falls outside it, which the autocommit
        // bulk INSERT cannot do. Creates carrying explicit object IDs (CreateUnderOwnId) also
        // stay on the single-row path because CreateBatchWithConnectionAsync omits objectid.
        if (transaction == null
            && features.Length > 1
            && !outboxActive
            && !FeatureOperationEvidenceScope.IsActive
            && ReplicaUploadOriginScope.Current is null
            && writeCheck is null
            && !features.Any(static feature => feature.CreateUnderOwnId))
        {
            return await ExecuteAdaptiveNonTransactionalCreateBatchAsync(
                features,
                (batch, ct) => CreateBatchWithConnectionAsync(layerId, batch, connection, transaction, ct),
                async (feature, ct) =>
                {
                    try
                    {
                        var created = await CreateWithConnectionAsync(layerId, feature, connection, transaction, ct).ConfigureAwait(false);
                        return (
                            created.Id,
                            EditOperationResult.Success(
                                created.Id,
                                feature.Attributes.GetValueOrDefault("globalId")?.ToString()));
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        // Let the adaptive splitter keep the committed prefix and stop.
                        throw;
                    }
                    // Intentionally broad: per-feature failure in an adaptive batch; sanitize via
                    // GetSafeEditOperationError and let the remaining features in the batch continue.
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        return (null, CreateLoggedFailedOperationResult(ex, new("Create", layerId)));
                    }
                },
                (feature, createdId) => EditOperationResult.Success(
                    createdId,
                    feature.Attributes.GetValueOrDefault("globalId")?.ToString()),
                cancellationToken).ConfigureAwait(false);
        }

        var createdIds = new List<long>();
        var results = new List<EditOperationResult>();

        foreach (var feature in features)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                if (transaction != null)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                return (createdIds.ToImmutableArray(), results.ToImmutableArray());
            }

            // Advance per-operation outbox metadata once per attempt; a failed mutation
            // must consume its slot so the next successful row of the same kind picks
            // up its own GeometryChanged / requestId, not the failed row's.
            FeatureMutationOutboxScope.Current?.BeginRowAttempt?.Invoke("create");
            try
            {
                var created = await RunRowMutationAtomicallyAsync(
                    connection,
                    transaction,
                    async (conn, tx, ct) =>
                    {
                        var c = await CreateCheckedAsync(layerId, feature, writeCheck, conn, tx, ct).ConfigureAwait(false);
                        await TryWriteOutboxRowForBatchAsync(conn, tx, c.Id, "create", c, ct).ConfigureAwait(false);
                        return c;
                    },
                    cancellationToken,
                    requireTransaction: writeCheck is not null).ConfigureAwait(false);
                createdIds.Add(created.Value.Id);
                results.Add(EditOperationResult.Success(created.Value.Id, feature.Attributes.GetValueOrDefault("globalId")?.ToString()) with { OperationEvidence = created.Evidence });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Stop the rest of the batch. An open transaction still rolls
                // back, so that cancellation propagates. Autocommit returns the rows
                // already recorded; the in-flight row stays in the unknown tail.
                if (transaction != null)
                {
                    throw;
                }

                return (createdIds.ToImmutableArray(), results.ToImmutableArray());
            }
            // Intentionally broad: per-feature failure in the row-by-row create path; sanitize
            // via GetSafeEditOperationError and let the rest of the batch continue.
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                results.Add(CreateLoggedFailedOperationResult(ex, new("Create", layerId)));
            }
        }

        return (createdIds.ToImmutableArray(), results.ToImmutableArray());
    }

    internal static async Task<(ImmutableArray<long> createdIds, ImmutableArray<EditOperationResult> results)> ExecuteAdaptiveNonTransactionalCreateBatchAsync<TFeature>(
        ImmutableArray<TFeature> features,
        Func<ImmutableArray<TFeature>, CancellationToken, Task<ImmutableArray<long>>> batchCreateAsync,
        Func<TFeature, CancellationToken, Task<(long? createdId, EditOperationResult result)>> singleCreateAsync,
        Func<TFeature, long, EditOperationResult> createSuccessResult,
        CancellationToken cancellationToken)
    {
        if (features.Length == 0)
        {
            return (ImmutableArray<long>.Empty, ImmutableArray<EditOperationResult>.Empty);
        }

        if (features.Length == 1)
        {
            var singleOutcome = await singleCreateAsync(features[0], cancellationToken).ConfigureAwait(false);
            return singleOutcome.createdId.HasValue
                ? ([singleOutcome.createdId.Value], [singleOutcome.result])
                : (ImmutableArray<long>.Empty, [singleOutcome.result]);
        }

        try
        {
            var batchCreatedIds = await batchCreateAsync(features, cancellationToken).ConfigureAwait(false);
            var batchResults = new EditOperationResult[batchCreatedIds.Length];
            for (var i = 0; i < batchCreatedIds.Length; i++)
            {
                batchResults[i] = createSuccessResult(features[i], batchCreatedIds[i]);
            }

            return (batchCreatedIds, batchResults.ToImmutableArray());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // One autocommit statement: its ids were not observed. Splitting would
            // insert the same rows again if the statement had already committed.
            throw;
        }
        // Intentionally broad: adaptive bisection only on confirmed non-commit failures so a
        // single bad row can't fail the whole batch. Unknown-outcome and connection errors are
        // rethrown without splitting because retrying could duplicate committed rows.
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            if (!IsKnownNonCommitFailure(caughtException))
            {
                throw;
            }

            var midpoint = features.Length / 2;
            var left = Slice(features, 0, midpoint);
            var right = Slice(features, midpoint, features.Length - midpoint);

            var leftOutcome = await ExecuteAdaptiveNonTransactionalCreateBatchAsync(
                left,
                batchCreateAsync,
                singleCreateAsync,
                createSuccessResult,
                cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested || leftOutcome.results.Length < left.Length)
            {
                return leftOutcome;
            }

            return await AppendAdaptiveRightHalfAsync(
                leftOutcome,
                () => ExecuteAdaptiveNonTransactionalCreateBatchAsync(
                    right,
                    batchCreateAsync,
                    singleCreateAsync,
                    createSuccessResult,
                    cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<(ImmutableArray<long> createdIds, ImmutableArray<EditOperationResult> results)> AppendAdaptiveRightHalfAsync(
        (ImmutableArray<long> createdIds, ImmutableArray<EditOperationResult> results) leftOutcome,
        Func<Task<(ImmutableArray<long> createdIds, ImmutableArray<EditOperationResult> results)>> runRightAsync,
        CancellationToken cancellationToken)
    {
        try
        {
            var rightOutcome = await runRightAsync().ConfigureAwait(false);
            return (
                leftOutcome.createdIds.AddRange(rightOutcome.createdIds),
                leftOutcome.results.AddRange(rightOutcome.results));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return leftOutcome;
        }
        catch (AdaptiveCreatePartialFailureException partial)
        {
            throw new AdaptiveCreatePartialFailureException(
                leftOutcome.createdIds.AddRange(partial.CreatedIds),
                leftOutcome.results.AddRange(partial.Results),
                partial.InnerException!);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !IsKnownNonCommitFailure(ex))
        {
            throw new AdaptiveCreatePartialFailureException(
                leftOutcome.createdIds,
                leftOutcome.results,
                ex);
        }
    }

    internal sealed class AdaptiveCreatePartialFailureException(
        ImmutableArray<long> createdIds,
        ImmutableArray<EditOperationResult> results,
        Exception innerException)
        : Exception("Adaptive create batch failed after committing earlier rows.", innerException)
    {
        public ImmutableArray<long> CreatedIds { get; } = createdIds;

        public ImmutableArray<EditOperationResult> Results { get; } = results;
    }

    private static ImmutableArray<T> Slice<T>(ImmutableArray<T> source, int start, int length)
    {
        var builder = ImmutableArray.CreateBuilder<T>(length);
        for (var index = start; index < start + length; index++)
        {
            builder.Add(source[index]);
        }

        return builder.MoveToImmutable();
    }

    private async Task<ImmutableArray<long>> CreateBatchWithConnectionAsync(
        int layerId,
        ImmutableArray<Feature> features,
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var geometryStorageType = await _cacheManager.GetGeometryStorageTypeAsync(cancellationToken).ConfigureAwait(false);
        var layerSrid = await _cacheManager.GetLayerSridAsync(layerId, cancellationToken).ConfigureAwait(false);
        var geometryPayload = new byte[]?[features.Length];
        var attributesPayload = new string[features.Length];

        for (var i = 0; i < features.Length; i++)
        {
            var feature = features[i];
            ValidateGeometrySrid(feature.Geometry, layerSrid);
            geometryPayload[i] = feature.Geometry;

            var attributesDictionary = feature.Attributes.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
            attributesPayload[i] = SerializeToJsonString(attributesDictionary);
        }

        var geometryValueExpression = _geometryProcessor.GetGeometryWriteExpression(geometryStorageType, "payload.geometry", layerSrid);
        var sql = $@"
            WITH payload(geometry, attributes, ordinality) AS (
                SELECT source.geometry, source.attributes, source.ordinality
                FROM unnest($2::bytea[], $3::jsonb[]) WITH ORDINALITY AS source(geometry, attributes, ordinality)
            ),
            inserted AS (
                INSERT INTO {_tableName} (layer_id, geometry, attributes)
                SELECT $1, {geometryValueExpression}, payload.attributes
                FROM payload
                ORDER BY payload.ordinality
                RETURNING objectid
            ),
            numbered AS (
                -- BH3-020: ORDER BY ctid diverges from insertion order on tables with
                -- free pages from prior deletes. Use ROW_NUMBER() OVER () instead:
                -- PostgreSQL returns RETURNING rows in insertion order, which we control
                -- via ORDER BY payload.ordinality above, so row numbers map 1:1 to input
                -- feature array indices.
                SELECT objectid, ROW_NUMBER() OVER () AS rn
                FROM inserted
            )
            SELECT objectid,
                   pg_advisory_xact_lock(
                       hashtextextended($1::text || ':' || objectid::text, 0)) AS feature_lock
            FROM numbered
            ORDER BY rn";

        await using var command = new NpgsqlCommand(sql, connection)
        {
            Transaction = transaction
        };
        ApplyCommandTimeout(command, _queryTimeoutSeconds);
        command.Parameters.AddWithValue(layerId);
        command.Parameters.Add(new NpgsqlParameter
        {
            Value = geometryPayload,
            NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea
        });
        command.Parameters.Add(new NpgsqlParameter
        {
            Value = attributesPayload,
            NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Jsonb
        });

        var createdIds = ImmutableArray.CreateBuilder<long>(features.Length);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            createdIds.Add(reader.GetInt64(0));
        }

        if (createdIds.Count != features.Length)
        {
            throw new InvalidOperationException("Failed to create all features in batch.");
        }

        return createdIds.MoveToImmutable();
    }
}

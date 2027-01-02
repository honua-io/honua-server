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
    private static Dictionary<long, FeatureEditPrecondition>? BuildPreconditionMap(FeatureEditBatch editBatch)
    {
        if (editBatch.Preconditions.IsDefaultOrEmpty)
        {
            return null;
        }

        var map = new Dictionary<long, FeatureEditPrecondition>(editBatch.Preconditions.Length);
        foreach (var precondition in editBatch.Preconditions.Where(
                     p => p.ExpectedRowAbsent || !string.IsNullOrEmpty(p.ExpectedStateToken) || p.ExpectedMaxGeneration.HasValue))
        {
            map[precondition.ObjectId] = precondition;
        }

        return map.Count == 0 ? null : map;
    }

    private async Task<Feature?> EnsurePreconditionSatisfiedAsync(
        RowSecurityContext row,
        FeatureEditPrecondition precondition,
        CancellationToken cancellationToken)
    {
        var layerId = row.Target.LayerId;
        var objectId = row.Target.Row.ObjectId;
        if (precondition.ExpectedRowAbsent)
        {
            await ReserveExpectedAbsenceKeyAsync(row, cancellationToken).ConfigureAwait(false);
        }

        var current = await ReadFeatureForUpdateAsync(
            layerId,
            objectId,
            row.Connection,
            row.Transaction!,
            cancellationToken).ConfigureAwait(false);
        var checkedRow = ValidatePreconditionAgainstRow(objectId, current, precondition);
        if (precondition.ExpectedMaxGeneration is { } expectedMaxGeneration)
        {
            var currentGeneration = await ReadRowChangeGenerationAsync(row, cancellationToken).ConfigureAwait(false);
            if (currentGeneration > expectedMaxGeneration)
            {
                throw new FeatureEditPreconditionFailedException(
                    objectId, MaskConflictFeature(checkedRow, precondition));
            }
        }

        return checkedRow;
    }

    private async Task<long> ReadRowChangeGenerationAsync(RowSecurityContext row, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT COALESCE(MAX(generation), 0)::bigint
            FROM honua.feature_changes
            WHERE layer_id = $1 AND objectid = $2 AND version_id IS NULL
            """;
        await using var command = new NpgsqlCommand(sql, row.Connection) { Transaction = row.Transaction };
        ApplyCommandTimeout(command, _queryTimeoutSeconds);
        command.Parameters.AddWithValue(row.Target.LayerId);
        command.Parameters.AddWithValue(row.Target.Row.ObjectId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is long generation
            ? generation
            : 0L;
    }

    private static Feature? MaskConflictFeature(Feature? current, FeatureEditPrecondition precondition)
    {
        if (!current.HasValue || precondition.MaskedFields.IsDefaultOrEmpty)
        {
            return current;
        }

        var masked = precondition.MaskedFields.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return current.Value with
        {
            Attributes = current.Value.Attributes.RemoveRange(current.Value.Attributes.Keys.Where(masked.Contains))
        };
    }

    internal static Feature? ValidatePreconditionAgainstRow(
        long objectId,
        Feature? current,
        FeatureEditPrecondition precondition)
    {
        if (!current.HasValue)
        {
            if (precondition.ExpectedRowAbsent)
            {
                return null;
            }

            throw new FeatureEditPreconditionFailedException(objectId, currentFeature: null);
        }

        if (precondition.ExpectedRowAbsent ||
            (!string.IsNullOrEmpty(precondition.ExpectedStateToken) &&
             !string.Equals(
                 FeatureStateToken.Compute(current.Value),
                 precondition.ExpectedStateToken,
                 StringComparison.Ordinal)))
        {
            throw new FeatureEditPreconditionFailedException(objectId, MaskConflictFeature(current, precondition));
        }

        return current;
    }

    private async Task<Feature?> ReadFeatureForUpdateAsync(
        int layerId,
        long objectId,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var geometryStorageType = await _cacheManager.GetGeometryStorageTypeAsync(cancellationToken).ConfigureAwait(false);
        var geometrySelect = _geometryProcessor.GetGeometrySelectExpression(geometryStorageType, new FeatureQuery());
        var sql = $@"
            SELECT objectid, {geometrySelect}, attributes
            FROM {_tableName}
            WHERE layer_id = $1 AND objectid = $2
            FOR UPDATE";

        await using (var command = new NpgsqlCommand(sql, connection) { Transaction = transaction })
        {
            ApplyCommandTimeout(command, _queryTimeoutSeconds);
            command.Parameters.AddWithValue(layerId);
            command.Parameters.AddWithValue(objectId);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            return ReadFeature(reader);
        }
    }

    private sealed record BatchUpdateExecution(
        RowSecurityContext Row, (SqlFragment? Filter, OwnerEditGuard? Owner) Policy,
        Dictionary<long, FeatureEditPrecondition>? Preconditions);

    private async Task<RowMutationResult<Feature>> ApplyBatchUpdateAsync(
        Feature feature, BatchUpdateExecution execution, CancellationToken cancellationToken)
    {
        var (row, policy, preconditions) = execution;
        FeatureEditPrecondition precondition = default;
        var hasPrecondition = preconditions?.TryGetValue(feature.Id, out precondition) == true;
        var updated = await RunRowMutationAtomicallyAsync(row.Connection, row.Transaction,
            async (connection, transaction, token) =>
            {
                var preparation = new RowMutationPreparation(row with { Connection = connection, Transaction = transaction },
                    hasPrecondition ? precondition : null, policy.Filter);
                var update = await PrepareCheckedUpdateAsync(feature, preparation, token).ConfigureAwait(false);
                var written = await UpdateCheckedAsync(row.Target.LayerId, update, policy.Filter,
                    connection, transaction, policy.Owner, token).ConfigureAwait(false);
                await TryWriteOutboxRowForBatchAsync(connection, transaction, written.Id, "update", written, token).ConfigureAwait(false);
                return written;
            }, cancellationToken,
            requireTransaction: hasPrecondition || feature.PreserveOmittedMaskedAttributes ||
                !feature.PreservedAttributeNames.IsDefaultOrEmpty || feature.PreserveOmittedGeometry || policy.Filter is not null).ConfigureAwait(false);
        if (hasPrecondition)
        {
            preconditions![updated.Value.Id] = precondition with
            {
                ExpectedStateToken = ComputeWrittenStateToken(updated.Value),
                ExpectedMaxGeneration = null
            };
        }
        return updated;
    }

    // ApplyBatchUpdateAsync advances the precondition of every row it writes.
    private static string? WrittenStateTokenOf(long objectId, Dictionary<long, FeatureEditPrecondition>? preconditions)
        => preconditions is not null && preconditions.TryGetValue(objectId, out var advanced)
            ? advanced.ExpectedStateToken
            : null;

    private async Task ReserveExpectedAbsenceKeyAsync(RowSecurityContext row, CancellationToken cancellationToken)
    {
        if (row.Transaction is null)
        {
            throw new InvalidOperationException("Edit preconditions require an active transaction.");
        }
        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended($1::text || ':' || $2::text, 0))", row.Connection)
        {
            Transaction = row.Transaction
        };
        ApplyCommandTimeout(command, _queryTimeoutSeconds);
        command.Parameters.AddWithValue(row.Target.LayerId);
        command.Parameters.AddWithValue(row.Target.Row.ObjectId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> PrepareCheckedDeleteAsync(RowMutationPreparation preparation, CancellationToken cancellationToken)
    {
        var (row, precondition, rowPolicy) = preparation;
        if (precondition is { ExpectedRowAbsent: true })
        {
            await ReserveExpectedAbsenceKeyAsync(row, cancellationToken).ConfigureAwait(false);
            if (!await IsRowVisibleAndLockedAsync(new SqlFragment("TRUE", []), row, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
        }
        await EnsureExistingRowVisibleAsync(rowPolicy, row, cancellationToken).ConfigureAwait(false);
        if (!precondition.HasValue)
        {
            return true;
        }
        var current = await EnsurePreconditionSatisfiedAsync(row, precondition.Value, cancellationToken).ConfigureAwait(false);
        return current.HasValue;
    }

    private sealed record RowMutationPreparation(RowSecurityContext Row, FeatureEditPrecondition? Precondition, SqlFragment? RowPolicy);

    private async Task<Feature> PrepareCheckedUpdateAsync(
        Feature update, RowMutationPreparation preparation, CancellationToken cancellationToken)
    {
        var (row, precondition, rowPolicy) = preparation;
        await EnsureExistingRowVisibleAsync(rowPolicy, row, cancellationToken).ConfigureAwait(false);
        Feature? current = null;
        if (precondition.HasValue)
        {
            var targetRow = row with { Target = new(_tableName, row.Target.LayerId, (null, update.Id)) };
            current = await EnsurePreconditionSatisfiedAsync(targetRow, precondition.Value, cancellationToken).ConfigureAwait(false);
        }
        else if (update.PreserveOmittedMaskedAttributes || !update.PreservedAttributeNames.IsDefaultOrEmpty || update.PreserveOmittedGeometry)
        {
            current = await ReadFeatureForUpdateAsync(row.Target.LayerId, update.Id,
                row.Connection, row.Transaction!, cancellationToken).ConfigureAwait(false);
        }
        return current.HasValue ? KeepOmittedAttributes(update, current.Value) : update;
    }

    // Lists the stored attributes the update keeps. Their values stay in the database: a value read into
    // .NET and written back would round every number that Int64 and double cannot hold.
    internal static Feature KeepOmittedAttributes(Feature update, Feature current)
    {
        // A partial update that omitted geometry takes it from the row locked in this
        // transaction, not from the caller's earlier unlocked read.
        if (update.PreserveOmittedGeometry)
        {
            update = update with { Geometry = current.Geometry };
        }

        if (!update.PreserveOmittedMaskedAttributes && update.PreservedAttributeNames.IsDefaultOrEmpty)
        {
            return update;
        }

        var preserved = ToNameSet(update.PreservedAttributeNames);
        var supplied = update.Attributes.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removals = ToNameSet(update.ExplicitAttributeRemovals);

        // Reads project the physical feature ID into attributes. It is not
        // an omitted JSON property to persist during a partial update.
        return update with
        {
            PreservedAttributeNames = [.. current.Attributes.Keys.Where(name =>
                !name.Equals("objectid", StringComparison.OrdinalIgnoreCase) && !supplied.Contains(name) &&
                (preserved.Contains(name) || (update.PreserveOmittedMaskedAttributes && !removals.Contains(name))))]
        };
    }

    private static HashSet<string> ToNameSet(ImmutableArray<string> names)
        => (names.IsDefault ? [] : names).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string KeptAttributesExpression(string storedAttributes, int namesParameter)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"COALESCE((SELECT jsonb_object_agg(kept.key, kept.value) FROM jsonb_each({storedAttributes}) AS kept(key, value) WHERE kept.key = ANY(${namesParameter})), '{{}}'::jsonb)");

    private static NpgsqlParameter KeptAttributeNames(Feature? update)
        => new()
        {
            Value = update is { PreservedAttributeNames: { IsDefault: false } names } ? names.ToArray() : Array.Empty<string>(),
            NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text
        };
}

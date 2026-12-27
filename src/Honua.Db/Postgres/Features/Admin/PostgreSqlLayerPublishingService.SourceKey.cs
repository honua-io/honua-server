// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FileImport;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

// A source layer's object ids are its key column, and paging orders by that column alone,
// so the column must be unique and never null. A single-column primary key or unique index
// proves it; otherwise validation checks the rows under its time budget, and publish and
// refresh check them again inside the transaction that copies them.
internal sealed partial class PostgreSqlLayerPublishingService
{
    private const string PrimaryKeyUniqueCheckCode = "primary-key-unique";

    private readonly record struct SourceKeyCandidate(string Schema, string Table, string? Column);

    private enum SourceKeyProof
    {
        Constraint,
        VerifiedRows,
        Repeats,
        Unverified
    }

    private static bool HasRejectedKey(List<TablePublishValidationCheck> checks)
        => checks.Any(check => check.Severity == SeverityError && check.Code is "primary-key" or "primary-key-type");

    private async Task<TablePublishValidationCheck?> CheckSourceKeyUniquenessAsync(
        SourceScanScope scope,
        SourceKeyCandidate candidate,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(candidate.Column))
        {
            return null;
        }

        var proof = await ProveSourceKeyUniqueAsync(scope, candidate, cancellationToken).ConfigureAwait(false);
        return ToKeyCheck(candidate, proof);
    }

    // Runs inside the repeatable-read transaction that copies the rows, so the rows checked are the rows copied.
    private async Task RequireUniqueSourceKeyInTransactionAsync(
        NpgsqlTransaction transaction,
        SourceKeyCandidate candidate,
        CancellationToken cancellationToken)
    {
        var connection = transaction.Connection!;
        if (string.IsNullOrWhiteSpace(candidate.Column)
            || await HasUniqueKeyConstraintAsync(connection, candidate, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await using var command = new NpgsqlCommand(RepeatedOrNullKeySql(candidate), connection, transaction);
        if (await ExecuteSnapshotCommandAsync(command, cancellationToken).ConfigureAwait(false) is true)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                BuildPublishValidationFailureMessage(ToKeyCheck(candidate, SourceKeyProof.Repeats)));
        }
    }

    // The new rows can still be in a staging table, which lacks an index someone added to the live one.
    private static async Task RequireIdentifyingKeyAsync(
        ImportedRows rows, PublishedImportLayers.Layer layer, CancellationToken cancellationToken)
    {
        var candidate = new SourceKeyCandidate(rows.Schema, rows.Table, layer.KeyColumn);
        if (candidate.Column is null
            || await HasUniqueKeyConstraintAsync(rows.Connection, candidate, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var timeoutSeconds = LayerMaterializationBudget.CurrentSeconds
            ?? new LayerPublishingOptions().GetValidatedMaterializationTimeoutSeconds();
        await using var command = new NpgsqlCommand(
            RepeatedOrNullKeySql(candidate, RowsServedBy(layer, rows)), rows.Connection, rows.Transaction);
        try
        {
            if (await ExecuteBoundedSnapshotScalarAsync(command, timeoutSeconds, cancellationToken).ConfigureAwait(false) is true)
            {
                throw InvalidPublication($"{RepeatedKeyReason(candidate)} Layer '{layer.Name}' reads its features by that column.");
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedColumn)
        {
            throw InvalidPublication($"Key column '{candidate.Column}' of layer '{layer.Name}' is missing from the new rows.");
        }
    }

    private static string RowsServedBy(PublishedImportLayers.Layer layer, ImportedRows rows)
    {
        if (layer.Binding == PublishedImportLayers.Binding.Table || string.IsNullOrWhiteSpace(rows.GeometryColumn))
        {
            return "TRUE";
        }

        var family = GeometryFamilyViews.Families.First(
            family => GeometryFamilyViews.ViewName(rows.PublishedTable!, family) == layer.SourceTable);
        return GeometryFamilyViews.RowPredicate(new(family, rows.GeometryColumn));
    }

    private async Task<SourceKeyProof> ProveSourceKeyUniqueAsync(
        SourceScanScope scope,
        SourceKeyCandidate candidate,
        CancellationToken cancellationToken)
    {
        if (await HasUniqueKeyConstraintAsync(scope.Connection, candidate, cancellationToken).ConfigureAwait(false))
        {
            return SourceKeyProof.Constraint;
        }

        var repeats = await RunBoundedSourceScanAsync(
                scope,
                transaction => FindRepeatedOrNullKeyAsync(transaction, candidate, cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);
        return repeats switch
        {
            null => SourceKeyProof.Unverified,
            true => SourceKeyProof.Repeats,
            false => SourceKeyProof.VerifiedRows
        };
    }

    private static async Task<bool> HasUniqueKeyConstraintAsync(
        NpgsqlConnection connection,
        SourceKeyCandidate candidate,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT EXISTS (
                SELECT 1
                FROM pg_index i
                JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = i.indkey[0]
                WHERE i.indrelid = to_regclass(format('%I.%I', @schema, @table))
                  AND (i.indisprimary OR i.indisunique)
                  AND i.indisvalid
                  AND i.indislive
                  AND i.indnkeyatts = 1
                  AND i.indpred IS NULL
                  AND i.indexprs IS NULL
                  AND a.attname = @column
                  AND (i.indisprimary OR a.attnotnull)
                  AND NOT EXISTS (SELECT 1 FROM pg_inherits h WHERE h.inhparent = i.indrelid));
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("schema", candidate.Schema);
        command.Parameters.AddWithValue("table", candidate.Table);
        command.Parameters.AddWithValue("column", candidate.Column!);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private async Task<bool?> FindRepeatedOrNullKeyAsync(
        NpgsqlTransaction transaction,
        SourceKeyCandidate candidate,
        CancellationToken cancellationToken)
    {
        await using var command = BoundedScanCommand(RepeatedOrNullKeySql(candidate), transaction);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private static string RepeatedOrNullKeySql(SourceKeyCandidate candidate, string rows = "TRUE")
    {
        var source = $"{SqlIdentifier.QuoteIdentifier(candidate.Schema)}.{SqlIdentifier.QuoteIdentifier(candidate.Table)}";
        var key = SqlIdentifier.QuoteIdentifier(candidate.Column!);
        return $"""
            SELECT EXISTS (SELECT 1 FROM {source} WHERE {key} IS NULL AND ({rows}))
                OR EXISTS (SELECT 1 FROM {source} WHERE {rows} GROUP BY {key} HAVING COUNT(*) > 1);
            """;
    }

    private static string RepeatedKeyReason(SourceKeyCandidate candidate)
        => $"Key column '{candidate.Column}' repeats or is null, so it cannot identify features.";

    private TablePublishValidationCheck ToKeyCheck(SourceKeyCandidate candidate, SourceKeyProof proof)
    {
        const string chooseAnother =
            "Set 'primaryKey' to a unique, never-null column, add a unique index, or use storageMode 'managed'.";
        return proof switch
        {
            SourceKeyProof.Constraint => Pass(
                PrimaryKeyUniqueCheckCode,
                $"Key column '{candidate.Column}' is backed by a single-column primary key or unique index."),
            SourceKeyProof.VerifiedRows => Pass(
                PrimaryKeyUniqueCheckCode,
                $"Key column '{candidate.Column}' has no repeated or null values."),
            SourceKeyProof.Repeats => Error(
                PrimaryKeyUniqueCheckCode,
                $"{RepeatedKeyReason(candidate)} {chooseAnother}",
                "unique, not null",
                candidate.Column),
            _ => Error(
                PrimaryKeyUniqueCheckCode,
                $"Key column '{candidate.Column}' has no unique index and checking it did not finish in " +
                $"{_validationTimeoutSeconds.ToString(CultureInfo.InvariantCulture)} s. {chooseAnother}",
                "unique, not null",
                candidate.Column)
        };
    }
}

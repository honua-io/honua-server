// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Queries.Filters;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

// A source layer's object ids are its key column, and paging orders by that column alone,
// so the column must be unique and never null. A single-column primary key or unique index
// proves it; otherwise the rows are checked under the validation time budget.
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
        NpgsqlConnection connection,
        SourceKeyCandidate candidate,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(candidate.Column))
        {
            return null;
        }

        var proof = await ProveSourceKeyUniqueAsync(connection, candidate, cancellationToken).ConfigureAwait(false);
        return ToKeyCheck(candidate, proof);
    }

    private async Task RequireUniqueSourceKeyAsync(
        NpgsqlConnection connection,
        SourceKeyCandidate candidate,
        CancellationToken cancellationToken)
    {
        if (await CheckSourceKeyUniquenessAsync(connection, candidate, cancellationToken).ConfigureAwait(false) is
            { Severity: SeverityError } check)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                BuildPublishValidationFailureMessage(check));
        }
    }

    private async Task<SourceKeyProof> ProveSourceKeyUniqueAsync(
        NpgsqlConnection connection,
        SourceKeyCandidate candidate,
        CancellationToken cancellationToken)
    {
        if (await HasUniqueKeyConstraintAsync(connection, candidate, cancellationToken).ConfigureAwait(false))
        {
            return SourceKeyProof.Constraint;
        }

        var repeats = await RunBoundedSourceScanAsync(
                connection,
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
        var source = $"{SqlIdentifier.QuoteIdentifier(candidate.Schema)}.{SqlIdentifier.QuoteIdentifier(candidate.Table)}";
        var key = SqlIdentifier.QuoteIdentifier(candidate.Column!);
        var sql = $"""
            SELECT EXISTS (SELECT 1 FROM {source} WHERE {key} IS NULL)
                OR EXISTS (SELECT 1 FROM {source} GROUP BY {key} HAVING COUNT(*) > 1);
            """;
        await using var command = BoundedScanCommand(sql, transaction);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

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
                $"Key column '{candidate.Column}' repeats or is null, so it cannot identify features. {chooseAnother}",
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

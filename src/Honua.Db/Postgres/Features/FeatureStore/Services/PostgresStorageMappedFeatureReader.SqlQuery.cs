// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader
{
    internal const string SqlQuerySubqueryAlias = "__honua_sqlq";

    private readonly CompiledSqlQuery? _compiledSqlQuery;

    private string BuildSqlQueryFeatureSource(FeatureQuery query, SqlBuilder sql)
    {
        if (query.VersionContext is { IsDefault: false })
        {
            throw new NotSupportedException(UnsupportedVersionMappingMessage);
        }

        var compiled = _compiledSqlQuery!;
        var supplied = query.SqlQueryParameters ?? SqlQueryParameterScope.Current;
        var resolved = SqlQueryParameterValidator.ResolveBoundValues(compiled, supplied);
        var placeholderByParamIndex = new string?[compiled.Parameters.Length];
        var expanded = new StringBuilder(compiled.Binding.Sql.Length + 64);
        expanded.Append('(');

        foreach (var segment in compiled.Segments)
        {
            expanded.Append(segment.LiteralSql);
            if (segment.ParameterIndex is not { } parameterIndex)
            {
                continue;
            }

            var placeholder = placeholderByParamIndex[parameterIndex]
                ??= sql.AddParameter(resolved.TypedValues[parameterIndex]);
            expanded.Append(placeholder);
        }

        expanded.Append(") AS ").Append(SqlQuerySubqueryAlias);
        return expanded.ToString();
    }

    private async Task<NpgsqlConnectionLease> WrapSqlQueryReadOnlyLeaseAsync(
        NpgsqlConnectionLease lease,
        TimeSpan? statementBudget,
        CancellationToken cancellationToken)
    {
        if (_compiledSqlQuery is null || lease.Transaction is not null)
        {
            return lease;
        }

        var timeoutMs = ResolveSqlQueryTimeoutMs(_compiledSqlQuery, statementBudget);
        NpgsqlTransaction? transaction = null;
        try
        {
            transaction = await lease.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await ConfigureReadOnlySqlQueryTransactionAsync(transaction, timeoutMs, cancellationToken)
                .ConfigureAwait(false);
            return NpgsqlConnectionLease.WithOwnedTransaction(lease, transaction);
        }
        catch
        {
            try
            {
                if (transaction is not null)
                {
                    await transaction.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    internal static async Task ConfigureReadOnlySqlQueryTransactionAsync(
        NpgsqlTransaction transaction,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        var boundedMs = Math.Clamp(
            timeoutMs,
            MetadataV2SqlQueryBinding.MinStatementTimeoutMs,
            MetadataV2SqlQueryBinding.MaxStatementTimeoutMs);

        await using var readOnlyCommand = new NpgsqlCommand(
            "SET TRANSACTION READ ONLY",
            transaction.Connection!,
            transaction);
        await readOnlyCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await using var timeoutCommand = new NpgsqlCommand(
            "SELECT pg_catalog.set_config('statement_timeout', @timeout, true)",
            transaction.Connection!,
            transaction);
        timeoutCommand.Parameters.AddWithValue(
            "@timeout",
            string.Create(CultureInfo.InvariantCulture, $"{boundedMs}ms"));
        await timeoutCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static int ResolveSqlQueryTimeoutMs(CompiledSqlQuery compiled, TimeSpan? statementBudget)
    {
        var budgetMs = statementBudget is { } budget
            ? (int)Math.Clamp(Math.Ceiling(budget.TotalMilliseconds), MetadataV2SqlQueryBinding.MinStatementTimeoutMs, MetadataV2SqlQueryBinding.MaxStatementTimeoutMs)
            : compiled.EffectiveTimeoutMs;
        return Math.Min(compiled.EffectiveTimeoutMs, budgetMs);
    }
}

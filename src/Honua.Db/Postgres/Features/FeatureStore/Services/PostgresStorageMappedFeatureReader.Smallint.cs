// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader
{
    private sealed record SmallintComparison(string FieldName, string Operator, object Value);

    private SmallintComparison? TryGetSmallintComparison(FeatureQuery query)
    {
        if (!_mapping.IsSourceBacked || _mapping.IsSqlQuery || !string.IsNullOrWhiteSpace(_mapping.AttributesColumn) ||
            string.IsNullOrWhiteSpace(_mapping.SchemaName) || query.Distinct ||
            query.VersionContext is { IsDefault: false } ||
            query.SqlFilter is not { Parameters.Count: 1 } filter ||
            filter.Parameters[0] is not (int or long))
        {
            return null;
        }

        // Match the complete canonical predicate, never an operand inside arithmetic,
        // an explicit cast, a function, IN/BETWEEN, or a compound expression.
        var text = filter.Sql.Trim();
        var match = SmallintComparisonRegex().Match(text);
        if (!match.Success && text.StartsWith('(') && text.EndsWith(')'))
        {
            match = SmallintComparisonRegex().Match(text[1..^1].Trim());
        }

        if (!match.Success)
        {
            return null;
        }

        var name = match.Groups["field"].Value.Replace("''", "'", StringComparison.Ordinal);
        var field = _resource.SchemaFields.FirstOrDefault(candidate =>
            candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (field is null || TryResolveFieldType(field.Name) != MetadataV2FieldType.Integer ||
            !_mapping.ProviderOptions.TryGetValue(PostgresColumnTypeHints.SmallintColumnPrefix + field.Name, out var hint) ||
            !bool.TryParse(hint, out var isSmallint) || !isSmallint)
        {
            return null;
        }

        return new SmallintComparison(field.Name, match.Groups["op"].Value, filter.Parameters[0]!);
    }

    private string BuildSmallintTypeGuard(SmallintComparison comparison, bool lockRelation)
    {
        var column = QuoteFieldColumn(comparison.FieldName);
        var typedValue = lockRelation
            ? $"(SELECT {column} FROM {_qualifiedTableName} LIMIT 0)"
            : $"(NULL::{_qualifiedTableName}).{column}";
        // Preserve the canonical operator's meaning even when a source explicitly puts
        // user-defined operators ahead of pg_catalog in its search path.
        return $"pg_catalog.pg_typeof({typedValue}) OPERATOR(pg_catalog.=) 'pg_catalog.int2'::pg_catalog.regtype" +
               " AND (pg_catalog.current_schemas(true))[1] OPERATOR(pg_catalog.=) 'pg_catalog'";
    }

    private NpgsqlBatch CreateSmallintReadBatch(NpgsqlConnection connection, SqlBuilder sql, ScopedPlannerStatement? plan)
    {
        var batch = plan is not null
            ? CreateScopedPlannerReadBatch(connection, sql, plan)
            : new NpgsqlBatch(connection) { EnableErrorBarriers = false };
        if (plan is null)
        {
            var commandText = sql.ToString();
            PostgresSqlSafety.ValidateReadOnlySingleStatement(commandText);
            var queryCommand = new NpgsqlBatchCommand(commandText);
            sql.BindTo(queryCommand.Parameters);

            batch.BatchCommands.Add(queryCommand);
        }

        // LIMIT 0 reads no source rows but acquires the source relation lock. Without
        // error barriers, PostgreSQL holds that lock through the following statement
        // in the same implicit transaction/roundtrip. External DDL cannot change the
        // physical type between verification and execution. Domains are not int2.
        batch.BatchCommands.Insert(0, new NpgsqlBatchCommand(
            "SELECT " + BuildSmallintTypeGuard(sql.SmallintComparison!, lockRelation: true)));
        return batch;
    }

    private enum FeatureReadPagingMode
    {
        Exact,
        ProbeNextPage,
        PageWithTotal
    }

    private enum FeatureReadPlanMode
    {
        Default,
        AllowSerial
    }

    private enum ConnectionOwnership
    {
        Owned,
        Borrowed
    }

    private readonly record struct FeatureReadOpenOptions(
        FeatureReadPagingMode PagingMode,
        FeatureReadPlanMode PlanMode,
        NpgsqlConnectionLease? BorrowedConnection = null)
    {
        public FeatureSelectProjection Projection { get; init; }

        public RasterPointWindow? Window { get; init; }

        public SkippedRows? SkippedRows { get; init; }

        public bool IsRaster => Projection is FeatureSelectProjection.RasterGeometry or FeatureSelectProjection.RasterPoints;
    }

    private async Task<FeatureReadSession> OpenFeatureReadSessionAsync(
        FeatureQuery query,
        FeatureReadOpenOptions options,
        CancellationToken cancellationToken)
    {
        var probeLimit = options.PagingMode == FeatureReadPagingMode.ProbeNextPage;
        var sql = options.IsRaster
            ? BuildRasterSelect(query, options, TryGetSmallintComparison(query))
            : BuildSessionSelect(query, options);
        var ownership = options.BorrowedConnection is null ? ConnectionOwnership.Owned : ConnectionOwnership.Borrowed;
        var lease = options.BorrowedConnection ?? await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var session = new FeatureReadSession(lease, ownership)
        {
            ReadsDistinctRows = query.Distinct,
            ReadsDecimalsAsNumbers = query.ReadDecimalsAsNumbers,
            MatchedTotal = sql.ProjectsMatchedTotal ? 0 : null,
            ReadsTotalBasis = sql.RemembersTableTotal
        };
        try
        {
            var connection = session.Connection;
            if (sql.NativeAttributeNames.Length > 0 &&
                (connection.Transaction is not null || System.Transactions.Transaction.Current is not null))
            {
                // A caller-owned transaction cannot be rolled back/retried here.
                // Keep its original stable JSON descriptor so external source DDL
                // does not introduce a new prepared-result failure in that scope.
                sql = BuildFeatureSelectCore(query, (FeatureSelectProjection.Json, probeLimit), comparison: null);
            }
            var plan = connection.Transaction is null ? ResolveFeatureReadPlan(query, options, sql) : null;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    if (sql.SmallintComparison is not null && connection.Transaction is null &&
                        System.Transactions.Transaction.Current is null)
                    {
                        session.Batch = CreateSmallintReadBatch(connection, sql, plan);
                        var guardedReader = await session.Batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                        session.Reader = guardedReader;
                        if (!await guardedReader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            throw new InvalidOperationException("The smallint type-verification batch returned no verdict.");
                        }

                        if (guardedReader.GetBoolean(0))
                        {
                            await AdvanceToSmallintFeaturesAsync(guardedReader, plan, cancellationToken).ConfigureAwait(false);
                            session.NativeAttributes = BindNativeAttributeDecoder(sql, guardedReader);
                            return session;
                        }

                        // The second statement's one-time guard suppresses row/RLS/volatile
                        // expression execution on stale hints. A boolean/text column can still
                        // fail operator resolution at parse time, after the first false verdict.
                        // Drain that batch before the single canonical retry. Never replay
                        // feature execution, cancellation or an existing transaction. Cached
                        // result metadata revalidation is handled separately below.
                        try
                        {
                            await AdvanceToSmallintFeaturesAsync(guardedReader, plan, cancellationToken).ConfigureAwait(false);
                            if (await guardedReader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                throw new InvalidOperationException("A rejected smallint query unexpectedly returned features.");
                            }
                        }
                        catch (PostgresException exception) when (
                            exception.SqlState == PostgresErrorCodes.UndefinedFunction && !cancellationToken.IsCancellationRequested)
                        {
                            // PostgreSQL has rolled back the implicit batch transaction.
                        }

                        await session.DisposeQueryAsync().ConfigureAwait(false);
                    }

                    if (sql.SmallintComparison is not null)
                    {
                        sql = options.IsRaster
                            ? BuildRasterSelect(query, options, comparison: null)
                            : BuildFeatureSelectCore(query, (options.Projection, probeLimit), comparison: null);
                    }

                    if (plan is not null)
                    {
                        session.Batch = CreateScopedPlannerReadBatch(connection, sql, plan);
                        session.Reader = await session.Batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                        if (!await session.Reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                        {
                            throw new InvalidOperationException("The scoped planner batch did not return feature query results.");
                        }
                    }
                    else
                    {
                        session.Command = CreateReadCommand(connection, sql);
                        if (query.StatementBudget is { } budget)
                        {
                            session.Command.CommandTimeout = TransactionStatementBudget.CommandTimeoutSeconds(budget);
                        }

                        session.Reader = await session.Command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    }

                    session.NativeAttributes = BindNativeAttributeDecoder(sql, session.Reader!);
                    RecordStorageMappedSelectHealIfRetried(attempt);
                    return session;
                }
                catch (PostgresException exception) when (
                    attempt == 0 && !sql.ProjectsMatchedTotal && !cancellationToken.IsCancellationRequested &&
                    CanHealStorageMappedSelect(connection, exception))
                {
                    var retrySpec = new StorageMappedHealRetrySpec { Sql = sql, Query = query, ProbeLimit = probeLimit };
                    sql = await RecoverFromCachedResultTypeChangeAsync(session, retrySpec, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (attempt > 0 && ex is not OutOfMemoryException)
                {
                    Honua.Db.Postgres.Features.Infrastructure.Caching.PostgresCachedPlanHealer.RecordHealOutcome("storage_mapped_select", "retry_failed");
                    throw;
                }
            }
        }
        catch (Exception exception)
        {
            // Initialization owns every partial resource until it returns the session.
            // Failures, including cancellation before the verdict, release the full lease.
            await ReleaseFailedSessionAsync(session, exception, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    // The drift check reads the catalogs on the session's own connection before the lease is returned.
    private async Task ReleaseFailedSessionAsync(FeatureReadSession session, Exception failure, CancellationToken cancellationToken)
    {
        try
        {
            await session.DisposeQueryAsync().ConfigureAwait(false);
            if (failure is PostgresException postgres)
            {
                var probe = new SchemaDriftProbe(session.Connection.Connection, session.Connection.Transaction);
                await ThrowIfSchemaDriftAsync(postgres, probe, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class StorageMappedHealRetrySpec
    {
        public required SqlBuilder Sql { get; init; }
        public required FeatureQuery Query { get; init; }
        public required bool ProbeLimit { get; init; }
    }

    private static void RecordStorageMappedSelectHealIfRetried(int attempt)
    {
        if (attempt > 0)
        {
            Honua.Db.Postgres.Features.Infrastructure.Caching.PostgresCachedPlanHealer.RecordHealOutcome(
                "storage_mapped_select",
                "healed");
        }
    }

    private static bool CanHealStorageMappedSelect(NpgsqlConnectionLease connection, PostgresException exception)
        => connection.Transaction is null &&
           System.Transactions.Transaction.Current is null &&
           IsNativeCachedResultTypeChange(exception);

    private async Task<SqlBuilder> RecoverFromCachedResultTypeChangeAsync(
        FeatureReadSession session,
        StorageMappedHealRetrySpec spec,
        CancellationToken cancellationToken)
    {
        await session.DisposeQueryAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        Honua.Db.Postgres.Features.Infrastructure.Caching.PostgresCachedPlanHealer.HealConnection(
            session.Connection.Connection,
            _planHealContext,
            "storage_mapped_select");
        if (spec.Sql.NativeAttributeNames.Length > 0)
        {
            return BuildFeatureSelectCore(spec.Query, (FeatureSelectProjection.Json, spec.ProbeLimit), comparison: null);
        }

        return spec.Sql;
    }

    private sealed class FeatureReadSession(
        NpgsqlConnectionLease connection,
        ConnectionOwnership ownership = ConnectionOwnership.Owned) : IAsyncDisposable
    {
        public NpgsqlConnectionLease Connection { get; } = connection;
        public NpgsqlCommand? Command { get; set; }
        public NpgsqlBatch? Batch { get; set; }
        public NpgsqlDataReader? Reader { get; set; }
        public NativeAttributeDecoder? NativeAttributes { get; set; }
        public long? MatchedTotal { get; set; }
        public bool ReadsTotalBasis { get; init; }
        public string? TotalBasis { get; set; }

        public long OmittedGeometryCount { get; set; }
        public bool HasProbeRow { get; set; }
        public bool ReadsDistinctRows { get; init; }
        public bool ReadsDecimalsAsNumbers { get; init; }

        public async ValueTask DisposeQueryAsync()
        {
            var reader = Reader;
            var batch = Batch;
            var command = Command;
            Reader = null;
            NativeAttributes = null;
            Batch = null;
            Command = null;
            try
            {
                if (reader is not null)
                {
                    await reader.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                try
                {
                    if (batch is not null)
                    {
                        await batch.DisposeAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    if (command is not null)
                    {
                        await command.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await DisposeQueryAsync().ConfigureAwait(false);
            }
            finally
            {
                if (ownership == ConnectionOwnership.Owned)
                {
                    await Connection.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task AdvanceToSmallintFeaturesAsync(
        NpgsqlDataReader reader, ScopedPlannerStatement? plan, CancellationToken cancellationToken)
    {
        if (!await reader.NextResultAsync(cancellationToken).ConfigureAwait(false) ||
            (plan is not null && !await reader.NextResultAsync(cancellationToken).ConfigureAwait(false)))
        {
            throw new InvalidOperationException("The smallint batch did not return feature query results.");
        }
    }

    [GeneratedRegex(
        @"^NULLIF\(\s*(?:""attributes""|attributes)\s*->>\s*'(?<field>(?:''|[^'])+)'\s*,\s*''\s*\)\s*::\s*integer\s*(?<op>>=|<=|!=|<>|=|>|<)\s*@p0$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SmallintComparisonRegex();
}

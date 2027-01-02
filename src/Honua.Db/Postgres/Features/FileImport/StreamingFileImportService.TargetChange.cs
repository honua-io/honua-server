// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    private const string BeforeLoadCountSavepoint = "import_before_load_count";

    // Below the serving timeouts, so the server ends a slow count and the connection stays usable.
    private static readonly TimeSpan BeforeLoadCountBudget = TimeSpan.FromSeconds(20);

    // The count only informs the caller, so one that times out leaves the change unreported instead of failing the
    // import. Rolling back to the savepoint also restores the statement budget the count tightened.
    private static async Task<ImportTargetChange?> TargetBeforeLoadAsync(
        NpgsqlTransaction transaction, (ImportTargetOptions Options, bool Existed) target, CancellationToken cancellationToken)
    {
        var mode = target.Options.Request.LoadMode;
        if (!target.Existed)
        {
            return new() { LoadMode = mode, TargetExisted = false, RowsBefore = 0, RowsAfter = 0 };
        }

        await transaction.SaveAsync(BeforeLoadCountSavepoint, cancellationToken);
        var existingRows = await TryCountRowsBeforeLoadAsync(transaction, target.Options, cancellationToken);
        await transaction.RollbackAsync(BeforeLoadCountSavepoint, cancellationToken);
        await transaction.ReleaseAsync(BeforeLoadCountSavepoint, cancellationToken);
        return existingRows is { } rows
            ? new() { LoadMode = mode, TargetExisted = true, RowsBefore = rows, RowsAfter = rows }
            : null;
    }

    private static async Task<long?> TryCountRowsBeforeLoadAsync(
        NpgsqlTransaction transaction, ImportTargetOptions options, CancellationToken cancellationToken)
    {
        try
        {
            await TransactionStatementBudget.TightenAsync(transaction, BeforeLoadCountBudget, cancellationToken);
            return await CountTargetRowsAsync(transaction.Connection!, (options.Schema, options.Table), cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.QueryCanceled)
        {
            return null;
        }
        catch (NpgsqlException exception) when (exception.InnerException is TimeoutException)
        {
            return null;
        }
    }

    // Counted after the commit, so it is the table the caller will now read. The rows are already
    // committed, so a count that fails leaves the change unreported instead of failing the import.
    private static async Task<ImportTargetChange?> TargetAfterLoadAsync(
        NpgsqlConnection connection, ImportTargetChange? before, (string Schema, string Table) target)
    {
        if (before is null)
        {
            return null;
        }

        try
        {
            return before with { RowsAfter = await CountTargetRowsAsync(connection, target, CancellationToken.None) };
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException or TimeoutException)
        {
            return null;
        }
    }

    // A connection with an open transaction runs the count inside it.
    private static async Task<long> CountTargetRowsAsync(
        NpgsqlConnection connection, (string Schema, string Table) target, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT count(*) FROM {SqlIdentifier.QuoteIdentifier(target.Schema)}.{SqlIdentifier.QuoteIdentifier(target.Table)}",
            connection);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Domain;
using Honua.Core.Queries.Filters;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    private static ImportTargetChange TargetBeforeLoad(ImportLoadMode mode, long? existingRows) => new()
    {
        LoadMode = mode,
        TargetExisted = existingRows is not null,
        RowsBefore = existingRows ?? 0,
        RowsAfter = existingRows ?? 0
    };

    // Counted after the commit, so it is the table the caller will now read. The rows are already
    // committed, so a count that fails leaves the change unreported instead of failing the import.
    private static async Task<ImportTargetChange?> TargetAfterLoadAsync(
        NpgsqlConnection connection, ImportTargetChange before, (string Schema, string Table) target)
    {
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

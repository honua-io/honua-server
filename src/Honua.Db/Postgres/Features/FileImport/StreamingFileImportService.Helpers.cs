// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Infrastructure;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    internal static string FormatPostgresFailureMessage(Npgsql.PostgresException ex, string tableName) =>
        ImportTargetDependencies.IsFailure(ex)
            ? ImportTargetDependencies.Message
            : ex.SqlState == "HN409"
            ? $"IMPORT_TARGET_NOT_OWNED: Import target '{tableName}' or its staging table is not owned by the importer; it was not modified. Choose a new target or ask the database administrator to adopt a verified legacy import."
            : $"Import failed: {DescribePostgresError(ex.SqlState)} (SQL state {ex.SqlState}).";

    private FileStream OpenSequentialReadStream(string path) =>
        new(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read,
            BufferSize = _limits.StreamBufferSize,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        });

    private void RecordImportOutcome(ImportOutcome outcome)
    {
        RecordImportMetrics(
            outcome.FormatName, outcome.Mode, outcome.Status, outcome.Elapsed,
            outcome.BytesRead, outcome.ImportedCount, outcome.FailedCount);

        if (outcome.Status == "success")
        {
            ImportLog.ImportCompleted(_logger, outcome.JobId, outcome.TableName, outcome.FormatName, outcome.Mode,
                outcome.ImportedCount, outcome.FailedCount, outcome.Elapsed.TotalMilliseconds, outcome.BytesRead);
        }
        else if (outcome.Status == "cancelled")
        {
            ImportLog.ImportCancelled(_logger, outcome.JobId, outcome.TableName, outcome.FormatName, outcome.Mode,
                outcome.ImportedCount, outcome.FailedCount, outcome.Elapsed.TotalMilliseconds, outcome.BytesRead);
        }
        else
        {
            ImportLog.ImportFailed(_logger, outcome.JobId, outcome.TableName, outcome.FormatName, outcome.Mode,
                outcome.ImportedCount, outcome.FailedCount, outcome.ErrorMessage ?? "Unknown error",
                outcome.Elapsed.TotalMilliseconds, outcome.BytesRead);
        }
    }

    private readonly record struct ImportOutcome
    {
        public required string JobId { get; init; }
        public required string TableName { get; init; }
        public required string FormatName { get; init; }
        public required string Mode { get; init; }
        public required string Status { get; init; }
        public string? ErrorMessage { get; init; }
        public required TimeSpan Elapsed { get; init; }
        public long? BytesRead { get; init; }
        public required int ImportedCount { get; init; }
        public required int FailedCount { get; init; }
    }
}

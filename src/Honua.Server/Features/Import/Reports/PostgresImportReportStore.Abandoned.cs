// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Import.Domain;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Features.Import.Reports;

// Only the importer finishes a report. When its worker is gone, the report takes the outcome of the job instead of reading as running.
internal sealed partial class PostgresImportReportStore
{
    private const string NoRecordedResult = "The import stopped without recording a result.";
    private const string UnfinishedReport = "The import finished, but its report was not completed, so the row counts may be incomplete.";

    private static readonly TimeSpan LongestImport = TimeSpan.FromHours(24);

    private sealed record ImportJobState(ExecutionJobStatus Status, DateTimeOffset EndedAt, BackgroundImportFailure Failure);

    private async Task<IReadOnlyList<ImportReport>> SettleAbandonedAsync(
        NpgsqlConnection connection,
        List<ImportReport> reports,
        CancellationToken cancellationToken)
    {
        var unfinished = reports.Where(IsRunning).Select(report => report.ReportId).ToArray();
        if (unfinished.Length == 0)
        {
            return reports;
        }

        var jobs = await ReadImportJobsAsync(connection, unfinished, cancellationToken).ConfigureAwait(false);
        return [.. reports.Select(report => IsRunning(report) ? Settle(report, jobs.GetValueOrDefault(report.ReportId)) : report)];
    }

    private static bool IsRunning(ImportReport report) => report.Outcome == ImportReportOutcomes.Running;

    private static ImportReport Settle(ImportReport report, ImportJobState? job)
    {
        if (job is null)
        {
            return DateTimeOffset.UtcNow - report.StartedAt > LongestImport
                ? report with { Outcome = ImportReportOutcomes.Failed, ErrorMessage = NoRecordedResult }
                : report;
        }

        return job.Status switch
        {
            ExecutionJobStatus.Failed => report with
            {
                Outcome = ImportReportOutcomes.Failed,
                FinishedAt = job.EndedAt,
                ErrorCode = job.Failure.Code,
                ErrorMessage = job.Failure.Message,
            },
            ExecutionJobStatus.Cancelled => report with
            {
                Outcome = ImportReportOutcomes.Cancelled,
                FinishedAt = job.EndedAt,
                ErrorMessage = job.Failure.Message,
            },
            ExecutionJobStatus.Succeeded => report with
            {
                Outcome = ImportReportOutcomes.SucceededWithIssues,
                FinishedAt = job.EndedAt,
                ErrorMessage = UnfinishedReport,
            },
            _ => report,
        };
    }

    private async Task<Dictionary<string, ImportJobState>> ReadImportJobsAsync(
        NpgsqlConnection connection,
        string[] operationIds,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            SELECT operation_id, status, updated_at, record->>'errorCode', record->>'errorMessage'
            FROM {_jobs}
            WHERE operation_id = ANY(@operation_ids)
            """,
            connection);
        command.Parameters.AddWithValue("operation_ids", NpgsqlDbType.Array | NpgsqlDbType.Text, operationIds);
        var jobs = new Dictionary<string, ImportJobState>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            jobs[reader.GetString(0)] = new ImportJobState(
                Enum.Parse<ExecutionJobStatus>(reader.GetString(1)),
                reader.GetFieldValue<DateTimeOffset>(2),
                new BackgroundImportFailure(NullableText(reader, 3), NullableText(reader, 4) ?? NoRecordedResult));
        }

        return jobs;
    }
}

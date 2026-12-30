// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Observability.Domain;
using Honua.Geoprocessing.Diagnostics;
using Honua.Server.Features.Admin.Jobs;

namespace Honua.Infrastructure.Monitoring;

internal sealed partial class OpsFindingsService
{
    internal const string RuleBackgroundJobFailed = "background-job-failed";

    // A failed background job (including file imports) stays on the Findings page for a day after its latest failure.
    internal static readonly TimeSpan FailedJobWindow = TimeSpan.FromHours(24);

    // Long-queued or long-running jobs can fail days after they were created.
    private static readonly TimeSpan FailedJobCreatedWindow = TimeSpan.FromDays(7);

    private const string JobStoreBackendId = "execution-job-store";

    private const int FailedJobPageSize = 200;

    private const int FailedJobPageLimit = 10;

    internal sealed record RecentFailedJobs(List<ExecutionJobRecord> Jobs)
    {
        public bool HasUnreadPages { get; init; }
    }

    internal static async Task<RecentFailedJobs> QueryRecentFailedJobsAsync(
        IExecutionJobStore jobStore,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var recentFailures = new List<ExecutionJobRecord>();
        string? cursor = null;
        for (var pageNumber = 0; pageNumber < FailedJobPageLimit; pageNumber++)
        {
            var page = await jobStore.QueryAsync(new ExecutionJobQuery
            {
                Statuses = [ExecutionJobStatus.Failed],
                CreatedFrom = now - FailedJobCreatedWindow,
                Cursor = cursor,
                Limit = FailedJobPageSize,
            }, cancellationToken).ConfigureAwait(false);
            if (page?.Items is null)
            {
                return new(recentFailures);
            }

            recentFailures.AddRange(page.Items.Where(job => job.UpdatedAt >= now - FailedJobWindow));
            cursor = page.NextCursor;
            if (cursor is null)
            {
                return new(recentFailures);
            }
        }

        return new(recentFailures) { HasUnreadPages = true };
    }

    private async Task<EvidenceSourceEnvelope> EvaluateFailedJobsAsync(
        DateTimeOffset now, List<OpsFinding> findings, CancellationToken cancellationToken)
    {
        if (_jobStore is null)
        {
            return BuildStoreSource(EvidencePostureVocabulary.SourceIds.FindingsFailedJobs, JobStoreBackendId, configured: false, now);
        }

        var recentFailures = await QueryRecentFailedJobsAsync(_jobStore, now, cancellationToken).ConfigureAwait(false);
        OpsFindingsReadFailure? firstProgressFailure = null;

        foreach (var workload in recentFailures.Jobs
                     .GroupBy(job => job.Spec.WorkloadName, StringComparer.Ordinal)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var failures = workload.OrderByDescending(job => job.UpdatedAt).ToArray();
            var (reason, progressFailure) = await DescribeLatestFailureAsync(failures[0], cancellationToken).ConfigureAwait(false);
            firstProgressFailure ??= progressFailure;
            findings.Add(FailedJobFinding(workload.Key, failures, reason));
        }

        if (firstProgressFailure is not null)
        {
            _collectionLedger.RecordFailure(
                EvidencePostureVocabulary.SourceIds.FindingsFailedJobs,
                firstProgressFailure,
                _clock.GetUtcNow());
        }
        else
        {
            _collectionLedger.RecordNoFailure(EvidencePostureVocabulary.SourceIds.FindingsFailedJobs);
        }

        return recentFailures.HasUnreadPages
            ? BuildTruncatedStoreSource(EvidencePostureVocabulary.SourceIds.FindingsFailedJobs, JobStoreBackendId, now)
            : BuildStoreSource(EvidencePostureVocabulary.SourceIds.FindingsFailedJobs, JobStoreBackendId, configured: true, now);
    }

    // A finding is stored once for every reader, so it names a failed import by its error code and job.
    private async Task<(string Description, OpsFindingsReadFailure? ProgressFailure)> DescribeLatestFailureAsync(
        ExecutionJobRecord job,
        CancellationToken cancellationToken)
    {
        if (!ImportJobMessages.ImportsAFile(job))
        {
            var detail = string.IsNullOrWhiteSpace(job.ErrorMessage)
                ? ""
                : $" The latest failure: {GpDiagnosticRedactor.RedactProse(job.ErrorMessage, GpDiagnosticRedactor.ListedMessageLength)}";
            return (detail, null);
        }

        var (import, progressFailure) = await TryReadImportProgressAsync(job.OperationId, cancellationToken).ConfigureAwait(false);
        return ($" The latest failure: {ImportSourceValues.DescribeFailure(import?.ErrorCode)} Open import job '{job.OperationId}' for its details.", progressFailure);
    }

    private async Task<(ImportProgress? Progress, OpsFindingsReadFailure? Failure)> TryReadImportProgressAsync(
        string operationId,
        CancellationToken cancellationToken)
    {
        if (_jobProgress is null)
        {
            return (null, null);
        }

        try
        {
            var progress = await _jobProgress.GetProgressAsync<ImportProgress>(operationId, cancellationToken).ConfigureAwait(false);
            return (progress, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return (null, OpsFindingsReadFailure.From("import-job-progress", ex));
        }
    }

    private static OpsFinding FailedJobFinding(string workload, ExecutionJobRecord[] failures, string reason)
    {
        var subject = new OpsFindingSubject { WorkloadId = workload };
        var runs = failures.Length == 1 ? "One run" : $"{failures.Length} runs";
        return new OpsFinding
        {
            Id = OpsFindingId.Create(RuleBackgroundJobFailed, subject),
            Rule = RuleBackgroundJobFailed,
            Severity = OpsFindingSeverity.Warning,
            Title = "A background job failed",
            Explanation = $"{runs} of '{workload}' failed in the last 24 hours.{reason} Check the job's input and the server log before running it again.",
            DetectedAt = failures[^1].UpdatedAt,
            Subject = subject,
            EvidenceRefs = failures.Select(job => $"execution-job:{job.OperationId}").ToArray(),
        };
    }
}

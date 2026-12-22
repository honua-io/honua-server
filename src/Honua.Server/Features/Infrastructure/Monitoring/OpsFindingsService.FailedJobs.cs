// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Observability.Domain;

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

    // Truncated when the page limit was reached with failed jobs still unread.
    internal sealed record RecentFailedJobs(List<ExecutionJobRecord> Jobs, bool Truncated);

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
                return new(recentFailures, Truncated: false);
            }

            recentFailures.AddRange(page.Items.Where(job => job.UpdatedAt >= now - FailedJobWindow));
            cursor = page.NextCursor;
            if (cursor is null)
            {
                return new(recentFailures, Truncated: false);
            }
        }

        return new(recentFailures, Truncated: true);
    }

    private async Task<EvidenceSourceEnvelope> EvaluateFailedJobsAsync(
        DateTimeOffset now, List<OpsFinding> findings, CancellationToken cancellationToken)
    {
        if (_jobStore is null)
        {
            return BuildStoreSource(EvidencePostureVocabulary.SourceIds.FindingsFailedJobs, JobStoreBackendId, configured: false, now);
        }

        var recentFailures = await QueryRecentFailedJobsAsync(_jobStore, now, cancellationToken).ConfigureAwait(false);

        findings.AddRange(recentFailures.Jobs
            .GroupBy(job => job.Spec.WorkloadName, StringComparer.Ordinal)
            .Select(group => FailedJobFinding(group.Key, group.OrderByDescending(job => job.UpdatedAt).ToArray())));

        return recentFailures.Truncated
            ? BuildTruncatedStoreSource(EvidencePostureVocabulary.SourceIds.FindingsFailedJobs, JobStoreBackendId, now)
            : BuildStoreSource(EvidencePostureVocabulary.SourceIds.FindingsFailedJobs, JobStoreBackendId, configured: true, now);
    }

    private static OpsFinding FailedJobFinding(string workload, ExecutionJobRecord[] failures)
    {
        var latest = failures[0];
        var subject = new OpsFindingSubject { WorkloadId = workload };
        var runs = failures.Length == 1 ? "One run" : $"{failures.Length} runs";
        var reason = string.IsNullOrWhiteSpace(latest.ErrorMessage) ? "" : $" The latest failure: {latest.ErrorMessage}";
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

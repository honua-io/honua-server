// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

internal sealed partial class OpsFindingsService
{
    internal const string RuleQueuedJobStalled = "queued-job-stalled";

    private static void EvaluateStalledQueuedJobs(
        DateTimeOffset now,
        StalledQueueCheck check,
        List<OpsFinding> findings)
    {
        var threshold = TimeSpan.FromMinutes(check.ThresholdMinutes);
        var stalled = check.ActiveJobs
            .Where(job => job.Status == ExecutionJobStatus.Queued
                && now - (job.NextRetryAt ?? job.CreatedAt) >= threshold)
            .GroupBy(job => job.Spec.WorkloadName, StringComparer.Ordinal);

        foreach (var workload in stalled)
        {
            var jobs = workload.OrderBy(job => job.NextRetryAt ?? job.CreatedAt).ToArray();
            var oldestAge = now - (jobs[0].NextRetryAt ?? jobs[0].CreatedAt);
            var subject = new OpsFindingSubject { WorkloadId = workload.Key };
            var countLabel = jobs.Length == 1 ? "One queued job" : $"{jobs.Length} queued jobs";
            var minutes = Math.Floor(oldestAge.TotalMinutes).ToString("0", CultureInfo.InvariantCulture);
            findings.Add(new OpsFinding
            {
                Id = OpsFindingId.Create(RuleQueuedJobStalled, subject),
                Rule = RuleQueuedJobStalled,
                Severity = OpsFindingSeverity.Warning,
                Title = "A queued job has not started",
                Explanation = $"{countLabel} for '{workload.Key}' has been waiting to start for at least {minutes} minute(s). Check worker health, queue capacity, and backend availability.",
                DetectedAt = jobs[0].NextRetryAt ?? jobs[0].CreatedAt,
                Subject = subject,
                EvidenceRefs = jobs.Select(job => $"execution-job:{job.OperationId}").ToArray(),
            });
        }
    }

    private sealed class StalledQueueCheck
    {
        public required IReadOnlyList<ExecutionJobRecord> ActiveJobs { get; init; }

        public required double ThresholdMinutes { get; init; }
    }
}

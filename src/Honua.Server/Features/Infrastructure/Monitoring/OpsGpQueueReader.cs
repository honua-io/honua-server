// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;

namespace Honua.Infrastructure.Monitoring;

internal sealed partial class OpsGpQueueReader(ILogger<OpsGpQueueReader> logger, IExecutionJobStore? jobStore = null)
{
    private const string JobStoreBackendId = "execution-job-store";

    private static readonly OpsGpQueueView UnreadGpQueue = new() { TotalActive = 0, Available = false, Buckets = [] };

    // A server without a job store is not a failed read.
    public static bool CouldNotRead(IEnumerable<EvidenceSourceEnvelope> sources)
        => sources.Any(static source => source.SourceId == EvidencePostureVocabulary.SourceIds.GpQueue
            && source.Completeness == EvidencePostureVocabulary.Completeness.Unavailable);

    // The other sections, the database health check among them, still answer when the job store does not.
    public async Task<(OpsGpQueueView View, EvidenceSourceEnvelope Source)> ReadAsync(
        DateTimeOffset generatedAt,
        CancellationToken cancellationToken)
    {
        if (jobStore is null)
        {
            return (UnreadGpQueue, EvidencePostureFactory.NotConfigured(
                EvidencePostureVocabulary.SourceIds.GpQueue,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                JobStoreBackendId));
        }

        try
        {
            var view = await BuildViewAsync(jobStore, generatedAt, cancellationToken).ConfigureAwait(false);
            return (view, EvidencePostureFactory.Complete(
                EvidencePostureVocabulary.SourceIds.GpQueue,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                JobStoreBackendId,
                generatedAt,
                OpsHealthSnapshotService.SectionValidity));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            LogGpQueueUnread(logger, ex);
            return (UnreadGpQueue, EvidencePostureFactory.Unavailable(
                EvidencePostureVocabulary.SourceIds.GpQueue,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                JobStoreBackendId,
                EvidencePostureVocabulary.ReasonCodes.SourceUnavailable,
                maximumAge: OpsHealthSnapshotService.SectionValidity));
        }
    }

    private static async Task<OpsGpQueueView> BuildViewAsync(
        IExecutionJobStore jobStore,
        DateTimeOffset generatedAt,
        CancellationToken cancellationToken)
    {
        var activeJobs = await jobStore.ListActiveAsync(kind: null, cancellationToken: cancellationToken).ConfigureAwait(false);
        var buckets = ControlPlaneTelemetry.ComputeQueueDepth(activeJobs)
            .Select(entry => new OpsGpQueueBucketView
            {
                Status = entry.Status,
                Backend = entry.Backend,
                Count = entry.Count,
            })
            .OrderBy(bucket => bucket.Status, StringComparer.Ordinal)
            .ThenBy(bucket => bucket.Backend, StringComparer.Ordinal)
            .ToList();
        var recentFailures = (await OpsFindingsService
            .QueryRecentFailedJobsAsync(jobStore, generatedAt, cancellationToken)
            .ConfigureAwait(false)).Jobs;
        var failedByKind = recentFailures
            .GroupBy(static job => job.Spec.Kind.ToString(), StringComparer.Ordinal)
            .OrderBy(static group => group.Key, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.Count(), StringComparer.Ordinal);

        return new OpsGpQueueView
        {
            TotalActive = buckets.Sum(bucket => bucket.Count),
            Available = true,
            Buckets = buckets,
            FailedLast24h = recentFailures.Count,
            FailedByKindLast24h = failedByKind,
        };
    }

    [LoggerMessage(9116, LogLevel.Warning, "The job store could not be read for the operations health answer; the job queue section is marked unavailable")]
    private static partial void LogGpQueueUnread(ILogger logger, Exception exception);
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Share.Abstractions;
using Honua.Core.Features.Share.Domain;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Services;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Features.Admin.Share;

internal static partial class ShareAdminEndpoints
{
    private static async Task<IResult> HandleTrigger(
        HttpContext context,
        string exportId,
        [FromServices] IShareExportStore store,
        [FromServices] IShareExportDestinationResolver destinationResolver,
        [FromServices] TimeProvider timeProvider,
        [FromServices] ILogger<ShareAdminEndpointsLog> logger)
    {
        // The durable job runner is optional: only a Supported trigger needs it, and the
        // definition read plus unsupported/not-configured paths do not. Resolve both pieces from
        // the request scope instead of as injected handler parameters so this handler stays within
        // the endpoint dependency-injection limit (DependencyInjectionLimitsTests).
        var jobStore = context.RequestServices.GetService<IExecutionJobStore>();
        var jobQueue = context.RequestServices.GetService<IJobQueue>();

        try
        {
            var definition = await store.GetDefinitionAsync(exportId, context.RequestAborted).ConfigureAwait(false);
            if (definition is null)
            {
                return NotFound(context, "Share export definition was not found.");
            }

            var now = timeProvider.GetUtcNow();
            var currentStatus = destinationResolver.Resolve(definition.DestinationType);
            if (currentStatus != definition.DestinationStatus)
            {
                definition = definition with
                {
                    DestinationStatus = currentStatus,
                    UpdatedAt = now
                };
                await store.UpdateDefinitionAsync(definition, context.RequestAborted).ConfigureAwait(false);
            }

            ShareAdminTelemetry.RecordExportTriggered(
                definition.DestinationType.ToString(),
                currentStatus.ToString());

            using var activity = HonuaTelemetry.ActivitySource.StartActivity(HonuaTelemetry.Activities.ShareExportTrigger);
            activity?.SetTag(HonuaTelemetry.Tags.ShareExportId, definition.ExportId);
            activity?.SetTag(HonuaTelemetry.Tags.ShareDestinationType, definition.DestinationType.ToString());
            activity?.SetTag(HonuaTelemetry.Tags.ServiceId, definition.ServiceName);
            activity?.SetTag(HonuaTelemetry.Tags.LayerId, definition.LayerId);

            if (currentStatus != ShareExportDestinationStatus.Supported)
            {
                var failedRun = BuildRun(
                    definition,
                    now,
                    ShareExportRunStatus.Failed,
                    jobRunId: null,
                    lastError: currentStatus == ShareExportDestinationStatus.NotConfigured
                        ? "share-export-destination-not-configured"
                        : "share-export-destination-unsupported");
                await store.AppendRunAsync(failedRun, context.RequestAborted).ConfigureAwait(false);
                ShareAdminLog.ExportDestinationUnavailable(logger, exportId, currentStatus);
                activity?.SetTag(HonuaTelemetry.Tags.ShareRunId, failedRun.RunId);
                activity?.SetStatus(ActivityStatusCode.Error, failedRun.LastError);
                activity?.SetTag(HonuaTelemetry.Tags.Error, true);
                activity?.SetTag(HonuaTelemetry.Tags.ErrorMessage, failedRun.LastError);
                return UnprocessableDestination(context, currentStatus);
            }

            // A Supported destination runs on the local batch backend, which is dispatched by
            // enqueuing onto the durable job queue for a worker to claim. Both the durable job
            // store and the queue must be present, otherwise the job would be created but never
            // dispatched (stuck Queued forever). Bail before creating any record so no orphan job
            // is left behind.
            if (jobStore is null || jobQueue is null)
            {
                return Unavailable(context, "Share export job runner is not configured.");
            }

            var run = BuildRun(definition, now, ShareExportRunStatus.Queued, jobRunId: CreateJobRunId(), lastError: null);
            var job = BuildExecutionJob(context, definition, run, now);
            var created = await jobStore.TryCreateAsync(job, cancellationToken: context.RequestAborted).ConfigureAwait(false);
            if (!created)
            {
                return Unavailable(context, "Share export job runner could not create a job record.");
            }

            // Persist the run BEFORE dispatch so a dispatched job is never claimable without a Share
            // run record tracking it. The durable job record now exists, so run persist+dispatch as a
            // commit-once critical section under CancellationToken.None: a client disconnect must not
            // interrupt it midway and strand a job without a run (or a queued run/job that was never
            // enqueued). Any exception here is therefore a genuine store failure to compensate, not a
            // client cancellation to propagate. If the run cannot be persisted the job has not been
            // dispatched yet, so roll the created job back and surface the store failure to the outer
            // handler.
            try
            {
                run = await store.AppendRunAsync(run, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await ExecutionJobSubmissionHelper.TryRollbackCreatedJobAsync(
                        jobStore,
                        job.OperationId,
                        failureMessage: "Share export run could not be persisted.",
                        cancellationToken: CancellationToken.None)
                    .ConfigureAwait(false);

                ShareAdminLog.ExportRunPersistFailed(logger, run.RunId, exportId, job.OperationId, ex);
                activity?.SetTag(HonuaTelemetry.Tags.ShareRunId, run.RunId);
                activity?.SetTag(HonuaTelemetry.Tags.JobId, job.OperationId);
                activity?.SetStatus(ActivityStatusCode.Error, "share-export-run-persist-failed");
                activity?.SetTag(HonuaTelemetry.Tags.Error, true);
                activity?.SetTag(HonuaTelemetry.Tags.ErrorMessage, "share-export-run-persist-failed");
                throw;
            }

            try
            {
                // Dispatch last: enqueue the persisted job so a worker can claim and execute it. Uses
                // CancellationToken.None for the same commit-once reason as the run persist above, so a
                // client disconnect cannot leave a persisted run whose job was never enqueued.
                await jobQueue.EnqueueAsync(job.OperationId, OperationPriority.Normal, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            // Intentional broad catch: dispatch failed after the run was persisted, so this rolls the
            // created job back to a terminal Failed state and marks the already-persisted run Failed
            // so it never lingers as a Queued run no worker will execute. Use CancellationToken.None
            // so this durable correction completes even if the client has disconnected.
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                await ExecutionJobSubmissionHelper.TryRollbackCreatedJobAsync(
                        jobStore,
                        job.OperationId,
                        failureMessage: "Share export dispatch failed.",
                        cancellationToken: CancellationToken.None)
                    .ConfigureAwait(false);

                var failedRun = run with
                {
                    Status = ShareExportRunStatus.Failed,
                    CompletedAt = now,
                    LastError = "share-export-dispatch-failed"
                };
                await store.UpdateRunAsync(failedRun, CancellationToken.None).ConfigureAwait(false);

                ShareAdminLog.ExportDispatchFailed(logger, failedRun.RunId, exportId, job.OperationId, ex);
                activity?.SetTag(HonuaTelemetry.Tags.ShareRunId, failedRun.RunId);
                activity?.SetTag(HonuaTelemetry.Tags.JobId, job.OperationId);
                activity?.SetStatus(ActivityStatusCode.Error, failedRun.LastError);
                activity?.SetTag(HonuaTelemetry.Tags.Error, true);
                activity?.SetTag(HonuaTelemetry.Tags.ErrorMessage, failedRun.LastError);
                return Unavailable(context, "Share export job could not be dispatched.");
            }

            ShareAdminLog.ExportRunTriggered(logger, run.RunId, exportId, run.JobRunId);
            activity?.SetTag(HonuaTelemetry.Tags.ShareRunId, run.RunId);
            activity?.SetTag(HonuaTelemetry.Tags.JobId, run.JobRunId);
            HonuaTelemetry.SetSuccess(activity);
            var accepted = MapRun(run);
            context.Response.Headers.Location = accepted.StatusUrl;
            return Results.Json(
                accepted,
                ShareAdminJsonContext.Default.ShareExportRunResponse,
                statusCode: StatusCodes.Status202Accepted);
        }
        catch (ShareExportStoreUnavailableException ex)
        {
            return Unavailable(context, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShareAdminLog.EndpointFailed(logger, "share.exports.trigger", ex);
            return ServerError(context, "Share export trigger failed.");
        }
    }

    private static ShareExportRun BuildRun(
        ShareExportDefinition definition,
        DateTimeOffset now,
        ShareExportRunStatus status,
        string? jobRunId,
        string? lastError)
        => new()
        {
            RunId = Guid.NewGuid().ToString("N"),
            ExportId = definition.ExportId,
            TriggerKind = ShareExportTriggerKind.Manual,
            Status = status,
            JobRunId = jobRunId,
            TriggeredAt = now,
            StartedAt = null,
            CompletedAt = status is ShareExportRunStatus.Failed or ShareExportRunStatus.Cancelled or ShareExportRunStatus.Succeeded
                ? now
                : null,
            TargetSummary = BuildTargetSummary(definition),
            ResultArtifacts = Array.Empty<string>(),
            LastError = lastError
        };

    private static ExecutionJobRecord BuildExecutionJob(
        HttpContext context,
        ShareExportDefinition definition,
        ShareExportRun run,
        DateTimeOffset now)
    {
        var resourceRefs = BuildResourceRefs(definition);
        return new ExecutionJobRecord
        {
            OperationId = run.JobRunId!,
            Status = ExecutionJobStatus.Queued,
            CreatedAt = now,
            UpdatedAt = now,
            CurrentPhase = "Queued",
            // Share run history does not model per-attempt state and the run reconciler is
            // first-terminal-wins, so a generic Console retry of a failed/cancelled ShareExport job
            // would let the Operate job advance while the Share run stays frozen at its first
            // terminal status. Disable retry until Share retry semantics are modeled.
            RetryPolicy = JobRetryPolicy.None,
            Audit = new OperationAuditInfo
            {
                RequestedBy = context.User.Identity?.Name,
                TenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId,
                CorrelationId = context.TraceIdentifier,
                IdempotencyKey = run.RunId
            },
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.ShareExport,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = LocalBatchComputeBackend.BackendId,
                WorkloadName = $"share-export:{definition.ExportId}",
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [ExecutionJobParameterKeys.DefinitionId] = definition.ExportId,
                    [ExecutionJobParameterKeys.ResourceRefs] = string.Join(
                        ExecutionJobParameterKeys.MetadataListSeparator,
                        resourceRefs),
                    [ExecutionJobParameterKeys.ShareExportId] = definition.ExportId,
                    [ExecutionJobParameterKeys.ShareRunId] = run.RunId,
                    [ExecutionJobParameterKeys.ShareDestinationType] = definition.DestinationType.ToString(),
                    [ExecutionJobParameterKeys.ShareFormat] = definition.Format
                }
            }
        };
    }

    private static string CreateJobRunId() => $"share-export-{Guid.NewGuid():N}";

    private static string[] BuildResourceRefs(ShareExportDefinition definition)
    {
        var refs = new List<string>(3)
        {
            $"service/{definition.ServiceName}",
            $"layer/{definition.ServiceName}/{definition.LayerId.ToString(CultureInfo.InvariantCulture)}"
        };
        if (!string.IsNullOrWhiteSpace(definition.ResourceId))
        {
            refs.Add($"share/{definition.ResourceId}");
        }

        return refs.ToArray();
    }

    private static string BuildTargetSummary(ShareExportDefinition definition)
        => definition.DestinationType switch
        {
            ShareExportDestinationType.S3 => TryGetConfig(definition, "bucket", out var bucket)
                ? $"S3 bucket {bucket}"
                : "S3 destination",
            ShareExportDestinationType.Sftp => TryGetConfig(definition, "host", out var host)
                ? $"SFTP host {host}"
                : "SFTP destination",
            ShareExportDestinationType.Webhook => TryGetConfig(definition, "url", out var url)
                ? $"Webhook {ConfigurationSecretRedactor.RedactUrl(url)}"
                : "Webhook destination",
            ShareExportDestinationType.AuditSnapshot => "Audit snapshot export",
            _ => definition.DestinationType.ToString()
        };

    private static bool TryGetConfig(ShareExportDefinition definition, string key, out string value)
    {
        // Not a simple filter: the matched pair's value is assigned to the out parameter
        // and the loop returns immediately, so a LINQ Where/FirstOrDefault would not
        // simplify this TryGetValue-style lookup.
        foreach (var pair in (definition.DestinationConfig).Where(pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)))
        {
            value = pair.Value;
            return true;
        }

        value = string.Empty;
        return false;
    }
}

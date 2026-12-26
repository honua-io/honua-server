// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Infrastructure.Admission;
using Honua.Infrastructure.Authentication;
using Honua.Core.Features.Licensing.Abstractions;
using System.Threading.Channels;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Infrastructure.Services;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Progress;
using Honua.Infrastructure.Rendering;
using Honua.Server.Features.PrintingTools.Models;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.PrintingTools;

internal sealed class PrintingToolsBackgroundService : BackgroundService
{
    private static readonly TimeSpan DefaultJobTimeout = new ConnectionLimits().RequestTimeout;

    private readonly ILicenseOperationPolicy? _licensePolicy;
    private readonly Channel<PrintJob> _channel;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly PrintJobCancellationTokens _cancellationTokens;
    private readonly ILogger<PrintingToolsBackgroundService> _logger;
    private readonly PrintJobTracker? _jobTracker;
    private readonly IOptions<LimitsOptions>? _limitsOptions;

    public PrintingToolsBackgroundService(
        Channel<PrintJob> channel,
        IServiceScopeFactory scopeFactory,
        PrintJobCancellationTokens cancellationTokens,
        ILogger<PrintingToolsBackgroundService> logger,
        ILicenseOperationPolicy? licensePolicy = null,
        PrintJobTracker? jobTracker = null,
        IOptions<LimitsOptions>? limitsOptions = null)
    {
        _licensePolicy = licensePolicy;
        _channel = channel;
        _scopeFactory = scopeFactory;
        _cancellationTokens = cancellationTokens;
        _logger = logger;
        _jobTracker = jobTracker;
        _limitsOptions = limitsOptions;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var pending = new List<PrintJob>();
        while (await HasPendingAsync(pending, stoppingToken).ConfigureAwait(false))
        {
            var job = PrintJobOrder.TakeNext(pending);
            using var queueSlot = job.QueueSlot;
            using var submitter = WorkCaller.Begin(job.Submitter);
            try
            {
                await ProcessJobAsync(job, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            // Intentionally generic: this is a long-running background print-job
            // processing loop. A single job's failure must not kill the host's
            // background service; log and keep dequeuing the next job.
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                PrintingToolsLog.JobFailed(_logger, job.JobId, ex.Message, ex);
            }
        }
    }

    private async ValueTask<bool> HasPendingAsync(List<PrintJob> pending, CancellationToken stoppingToken)
    {
        while (true)
        {
            while (_channel.Reader.TryRead(out var queued))
            {
                pending.Add(queued);
            }

            if (pending.Count > 0)
            {
                return true;
            }

            if (!await _channel.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false))
            {
                return false;
            }
        }
    }

    private async Task ProcessJobAsync(PrintJob job, CancellationToken stoppingToken)
    {
        var licenseCancellation = _licensePolicy?.OperationCancellation ?? CancellationToken.None;
        using var timeoutCts = new CancellationTokenSource(ResolveJobTimeout());
        using var licensedStopping = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, licenseCancellation, timeoutCts.Token);
        using var linkedCts = _cancellationTokens.CreateLinkedTokenSource(job.JobId, licensedStopping.Token);

        try
        {
            licenseCancellation.ThrowIfCancellationRequested();
            await ProcessJobCoreAsync(job, linkedCts.Token).ConfigureAwait(false);
            licenseCancellation.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (licenseCancellation.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var progressStore = scope.ServiceProvider.GetRequiredService<IUniversalProgressStore>();
            if (await progressStore.GetProgressAsync(job.JobId, CancellationToken.None) is PrintProgress progress)
            {
                await progressStore.SetProgressAsync(job.JobId, progress with
                {
                    Status = OperationStatus.Failed,
                    ErrorMessage = "license expired",
                    CurrentPhase = "Failed: license expired",
                    CompletedAt = DateTimeOffset.UtcNow,
                    DownloadUrl = null,
                    OutputSizeBytes = 0
                }, PrintingToolsRequestHandlers.ResultTtl, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
        {
            PrintingToolsLog.JobFailed(_logger, job.JobId, "Print job timed out.");
            await PersistTimedOutStateAsync(job.JobId).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
        {
            PrintingToolsLog.JobCancelled(_logger, job.JobId);
            await PersistCancelledStateAsync(job.JobId).ConfigureAwait(false);
        }
        finally
        {
            _cancellationTokens.Remove(job.JobId);
            _jobTracker?.Forget(job.JobId);
        }
    }

    private TimeSpan ResolveJobTimeout()
    {
        var configured = _limitsOptions?.Value?.Connections?.RequestTimeout;
        return configured is { } timeout && timeout > TimeSpan.Zero ? timeout : DefaultJobTimeout;
    }

    private async Task ProcessJobCoreAsync(PrintJob job, CancellationToken cancellationToken)
    {
        using var securityScope = JobSecurityScope.Begin(job.SubmitterSecurityContext);
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("print.job", ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, "PrintingTools");
        activity?.SetTag(HonuaTelemetry.Tags.Operation, "job");
        activity?.SetTag("print.job_id", job.JobId);
        activity?.SetTag("print.template", job.TemplateName);
        activity?.SetTag("print.format", job.Format);
        activity?.SetTag("print.dpi", job.Dpi);

        await using var scope = _scopeFactory.CreateAsyncScope();
        var progressStore = scope.ServiceProvider.GetRequiredService<IUniversalProgressStore>();
        var resourceValidator = scope.ServiceProvider.GetRequiredService<IResourceValidator>();
        var metadataGraphProvider = scope.ServiceProvider.GetRequiredService<IMetadataV2GraphProvider>();
        var featureReader = scope.ServiceProvider.GetRequiredService<IFeatureReader>();
        var styleCatalog = scope.ServiceProvider.GetRequiredService<ILayerStyleCatalog>();
        var temporaryFileService = scope.ServiceProvider.GetRequiredService<ITemporaryFileService>();

        // Check if the job was cancelled before we start processing
        var existing = await progressStore.GetProgressAsync(job.JobId, cancellationToken);
        if (existing is PrintProgress { Status: OperationStatus.Cancelled })
        {
            return;
        }

        // Advance to processing state
        var progress = existing is PrintProgress queued
            ? queued with
            {
                Status = OperationStatus.Processing,
                CurrentPhase = "Rendering map",
                HeartbeatAt = DateTimeOffset.UtcNow
            }
            : PrintProgress.CreateInitial(job.JobId, job.Format, job.TemplateName, job.TotalElements) with
            {
                TenantId = job.SubmitterSecurityContext?.TenantId,
                Status = OperationStatus.Processing,
                CurrentPhase = "Rendering map",
                HeartbeatAt = DateTimeOffset.UtcNow
            };
        await progressStore.SetProgressAsync(job.JobId, progress, PrintingToolsRequestHandlers.ResultTtl, cancellationToken);

        try
        {
            if (job.SubmitterSecurityContext is null)
                throw new UnauthorizedAccessException("Print job has no submitter security context.");
            var principal = JobSecurityContextCapture.Restore(job.SubmitterSecurityContext);
            var result = await PrintingToolsRequestHandlers.ExecuteAsync(
                job.WebMap,
                job.Format,
                job.TemplateName,
                job.Dpi,
                resourceValidator,
                metadataGraphProvider,
                featureReader,
                styleCatalog,
                _logger,
                cancellationToken,
                callerPrincipal: principal,
                crsRegistry: scope.ServiceProvider.GetService<ICrsRegistry>(),
                authorizationServices: scope.ServiceProvider,
                tenantId: job.SubmitterSecurityContext.TenantId);

            if (result is null)
            {
                var failed = progress with
                {
                    Status = OperationStatus.Failed,
                    ErrorMessage = "Print composition failed. Verify template, format, and edition compatibility.",
                    CompletedAt = DateTimeOffset.UtcNow,
                    CurrentPhase = "Print failed"
                };
                await progressStore.SetProgressAsync(job.JobId, failed, PrintingToolsRequestHandlers.ResultTtl, CancellationToken.None);
                PrintingToolsLog.JobFailed(_logger, job.JobId, "Print composition failed.");
                return;
            }

            var (outputBytes, contentType, _) = result;

            // Check cancellation before storing the file to avoid orphaning
            // a temp file when a cancel request arrived during rendering.
            // A narrow race remains between this check and the store call, but
            // the post-store check below covers that; the TTL-based cleanup is
            // the final safety net.
            var preStoreProgress = await progressStore.GetProgressAsync(job.JobId, CancellationToken.None);
            if (preStoreProgress is PrintProgress { Status: OperationStatus.Cancelled })
            {
                return;
            }

            // Once rendering is complete, the completion path must not be interrupted
            // by an incoming cancellation signal.  Using CancellationToken.None here
            // ensures that a cancel request racing with job completion cannot disrupt
            // the temp-file store or the Completed state write, which would leave
            // a finished job without a downloadable result.
            //
            // When the admin cancel endpoint's Cancel() call reaches the CTS
            // (workerOwnsTerminalState = true), terminal-state ownership is
            // delegated to this worker.  However, when Cancel() returns false
            // (job not yet dequeued, or CTS registration gap), the admin
            // endpoint's fallback path may write Cancelled directly.  The
            // post-write guard below re-asserts Completed if that race occurs.
            string downloadUrl;
            try
            {
                downloadUrl = job.TemporaryFileOwnerKey is { } ownerKey
                    && temporaryFileService is ITemporaryFileOwnerKeyStore ownerKeyStore
                    ? await ownerKeyStore.StoreTemporaryFileForOwnerAsync(
                        new TemporaryFileOwnerWrite(
                            outputBytes,
                            contentType,
                            ownerKey,
                            PrintingToolsRequestHandlers.ResultTtl),
                        CancellationToken.None)
                    : await temporaryFileService.StoreTemporaryFileAsync(
                        outputBytes,
                        contentType,
                        PrintingToolsRequestHandlers.ResultTtl,
                        principal: principal,
                        cancellationToken: CancellationToken.None);
            }
            catch (TemporaryStorageLimitExceededException)
            {
                await PersistFailedProgressAsync(progressStore, progress, "Temporary printing storage is currently at capacity. Please retry shortly.");
                PrintingToolsLog.JobFailed(_logger, job.JobId, "Temporary storage at capacity.");
                return;
            }

            // Request warnings were persisted at submit time; layers that drew nothing are known only now.
            var completed = progress with
            {
                Warnings = [.. progress.Warnings, .. result.Warnings.Select(warning => warning.Description ?? "").Where(description => description.Length > 0)],
                Status = OperationStatus.Completed,
                ProcessedElements = job.TotalElements,
                OutputSizeBytes = outputBytes.LongLength,
                DownloadUrl = downloadUrl,
                CompletedAt = DateTimeOffset.UtcNow,
                CurrentPhase = "Print completed"
            };
            await progressStore.SetProgressAsync(job.JobId, completed, PrintingToolsRequestHandlers.ResultTtl, CancellationToken.None);

            // Guard: a racing admin-cancel fallback can overwrite Completed
            // with Cancelled when the cancel request arrives in the narrow
            // window between channel dequeue and CTS registration (before
            // Cancel() can return true).  Since the output file is already
            // stored, Completed is the authoritative terminal state.
            var postWrite = await progressStore.GetProgressAsync(job.JobId, CancellationToken.None);
            if (postWrite is PrintProgress { Status: not OperationStatus.Completed })
            {
                await progressStore.SetProgressAsync(job.JobId, completed, PrintingToolsRequestHandlers.ResultTtl, CancellationToken.None);
            }

            // Second guard: yield to let any in-flight admin-cancel write settle,
            // then re-assert Completed if it was overwritten.  Together with the
            // pre-write check added to the admin cancel endpoint, this makes the
            // race window vanishingly small (formal closure requires CAS semantics
            // in IUniversalProgressStore, tracked as follow-on).
            await Task.Yield();
            var finalGuard = await progressStore.GetProgressAsync(job.JobId, CancellationToken.None);
            if (finalGuard is PrintProgress { Status: not OperationStatus.Completed })
            {
                await progressStore.SetProgressAsync(job.JobId, completed, PrintingToolsRequestHandlers.ResultTtl, CancellationToken.None);
            }

            activity?.SetTag("print.output_bytes", outputBytes.LongLength);
            activity?.SetStatus(ActivityStatusCode.Ok);
            PrintingToolsLog.JobCompleted(_logger, job.JobId, outputBytes.LongLength);
        }
        catch (PrintRenderCapacityExceededException)
        {
            await PersistFailedProgressAsync(progressStore, progress, RasterRenderCapacityLimiter.CapacityExceededMessage);
            PrintingToolsLog.JobFailed(_logger, job.JobId, RasterRenderCapacityLimiter.CapacityExceededMessage);
        }
        catch (PrintRequestRejectedException ex)
        {
            await PersistFailedProgressAsync(progressStore, progress, ex.Message);
            PrintingToolsLog.JobFailed(_logger, job.JobId, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            PrintingToolsLog.JobFailed(_logger, job.JobId, ex.Message, ex);

            try
            {
                var failed = progress with
                {
                    Status = OperationStatus.Failed,
                    ErrorMessage = "An internal error occurred during print processing.",
                    CompletedAt = DateTimeOffset.UtcNow,
                    CurrentPhase = "Print failed"
                };
                await progressStore.SetProgressAsync(job.JobId, failed, PrintingToolsRequestHandlers.ResultTtl, CancellationToken.None);
            }
            // Intentional catch-all: this is a best-effort write of the failed-job
            // status after the job itself already failed; a second failure here
            // must not escape and crash the processing loop.
            catch (Exception progressEx) when (progressEx is not OutOfMemoryException)
            {
                PrintingToolsLog.JobProgressPersistFailed(_logger, job.JobId, ex.Message, progressEx);
            }
        }
    }

    private static Task PersistFailedProgressAsync(
        IUniversalProgressStore progressStore,
        PrintProgress progress,
        string errorMessage)
    {
        var failed = progress with
        {
            Status = OperationStatus.Failed,
            ErrorMessage = errorMessage,
            CompletedAt = DateTimeOffset.UtcNow,
            CurrentPhase = "Print failed"
        };
        return progressStore.SetProgressAsync(progress.JobId, failed, PrintingToolsRequestHandlers.ResultTtl, CancellationToken.None);
    }

    private async Task PersistTimedOutStateAsync(string jobId)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var progressStore = scope.ServiceProvider.GetRequiredService<IUniversalProgressStore>();
            var existing = await progressStore.GetProgressAsync(jobId, CancellationToken.None).ConfigureAwait(false);
            if (existing is PrintProgress { Status: not OperationStatus.Completed and not OperationStatus.Cancelled } p)
            {
                await PersistFailedProgressAsync(progressStore, p, "Print job timed out.").ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            PrintingToolsLog.JobProgressPersistFailed(_logger, jobId, "Print job timed out.", ex);
        }
    }

    private async Task PersistCancelledStateAsync(string jobId)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var progressStore = scope.ServiceProvider.GetRequiredService<IUniversalProgressStore>();
            var existing = await progressStore.GetProgressAsync(jobId, CancellationToken.None);
            if (existing is PrintProgress { Status: not OperationStatus.Cancelled } p)
            {
                var cancelled = p with
                {
                    Status = OperationStatus.Cancelled,
                    CompletedAt = DateTimeOffset.UtcNow,
                    CurrentPhase = "Cancelled"
                };
                await progressStore.SetProgressAsync(jobId, cancelled, PrintingToolsRequestHandlers.ResultTtl, CancellationToken.None);
            }
        }
        // Intentional catch-all: this is a best-effort write of the cancelled-job
        // status after the caller has already been cancelled; a failure here
        // must not propagate out of the background processing loop.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            PrintingToolsLog.JobCancelPersistFailed(_logger, jobId, ex);
        }
    }
}

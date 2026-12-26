// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Import.Models;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.MultiTenancy;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Import;
using Honua.Migration;
using Honua.Import.FileImport;
using Honua.Import.RasterImport;

namespace Honua.Migration;

internal static partial class GeoServerImportEndpoints
{
    public static void MapGeoServerImportEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v{version:apiVersion}/admin/import/geoserver")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("GeoServerImport")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthorization();

        // Discover GeoServer service configuration
        _ = group.MapPost("/discover", HandleDiscoverService)
            .WithName("DiscoverGeoServerService")
            .WithSummary("Discover GeoServer configuration and assess migration compatibility")
            .WithRouteAgentRule("Reads a source service and changes nothing.");

        // Start a background import job
        _ = group.MapPost("/start", HandleStartImport)
            .WithName("StartGeoServerImport")
            .WithSummary("Start importing configuration from a GeoServer instance");

        // List active jobs
        _ = group.MapGet("/jobs", HandleListJobs)
            .WithName("ListGeoServerImportJobs")
            .WithSummary("List active GeoServer import jobs");

        // Get job status
        _ = group.MapGet("/jobs/{jobId}", HandleGetJobStatus)
            .WithName("GetGeoServerImportJobStatus")
            .WithSummary("Get GeoServer import job status");

        // Cancel job
        _ = group.MapPost("/jobs/{jobId}/cancel", HandleCancelJob)
            .WithName("CancelGeoServerImportJob")
            .WithSummary("Cancel a GeoServer import job");
    }

    private static async Task HandleDiscoverService(HttpContext context)
    {
        var entitlementGate = LicenseGate.RequireEntitlement(
            context, "import.geoserver", "GeoServer Import");
        if (entitlementGate is not null)
        {
            await entitlementGate.ExecuteAsync(context);
            return;
        }

        var cancellationToken = context.RequestAborted;

        GeoServerDiscoveryApiRequest? request;
        try
        {
            request = await context.Request.ReadFromJsonAsync(
                GeoServerImportApiJsonContext.Default.GeoServerDiscoveryApiRequest,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: ReadFromJsonAsync can throw JsonException, NotSupportedException,
        // or IOException for malformed/unreadable request bodies; map all of them to a 400 response.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.RequestDeserializationFailed(GetLogger(context), ex);
            await AdminResponseWriter.WriteErrorAsync(context, "Invalid request body", StatusCodes.Status400BadRequest);
            return;
        }

        if (request == null || string.IsNullOrWhiteSpace(request.GeoServerRestUrl))
        {
            await AdminResponseWriter.WriteErrorAsync(context, "GeoServerRestUrl is required", StatusCodes.Status400BadRequest);
            return;
        }

        if (MigrationTimeoutValidation.Validate(request.TimeoutSeconds, "TimeoutSeconds") is { } timeoutError)
        {
            await AdminResponseWriter.WriteErrorAsync(context, timeoutError, StatusCodes.Status400BadRequest);
            return;
        }

        var allowUnsafeLocalUrls = GeoServerImportExecutionSettings.ShouldAllowUnsafeLocalUrls(context.RequestServices);
        var allowedHostSuffixes = context.RequestServices.GetAllowedMigrationServiceHostSuffixes();
        var discoverUrlValidation = await GeoServerServiceUrlValidation.ValidateAsync(
            request.GeoServerRestUrl,
            allowUnsafeLocalUrls,
            allowedHostSuffixes,
            cancellationToken);
        if (!discoverUrlValidation.IsValid)
        {
            await AdminResponseWriter.WriteErrorAsync(context,
                discoverUrlValidation.ErrorMessage!,
                StatusCodes.Status400BadRequest);
            return;
        }

        try
        {
            var importService = context.RequestServices.GetRequiredService<IGeoServerImportService>();
            var discoveryRequest = new GeoServerDiscoveryRequest
            {
                GeoServerRestUrl = request.GeoServerRestUrl,
                Username = request.Username,
                Password = request.Password,
                TimeoutSeconds = request.TimeoutSeconds ?? 120,
                IncludeCompatibilityAnalysis = request.IncludeCompatibilityAnalysis ?? true,
                IncludeStyleContent = request.IncludeStyleContent ?? false,
                AllowUnsafeLocalUrls = allowUnsafeLocalUrls
            };

            var serviceInfo = await importService.DiscoverServiceAsync(discoveryRequest, cancellationToken);

            await Results.Json(serviceInfo, GeoServerImportApiJsonContext.Default.GeoServerServiceInfo)
                .ExecuteAsync(context);
        }
        catch (InvalidOperationException ex)
        {
            Log.ServiceDiscoveryFailed(GetLogger(context), request.GeoServerRestUrl, ex);
            await AdminResponseWriter.WriteErrorAsync(context,
                "Failed to discover GeoServer service with the supplied configuration.",
                StatusCodes.Status400BadRequest);
        }
        // Intentionally generic: top-level endpoint boundary after the specific
        // InvalidOperationException case above; any remaining unexpected failure maps to a
        // generic 500 rather than leaking exception details to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.ServiceDiscoveryFailed(GetLogger(context), request.GeoServerRestUrl, ex);
            await AdminResponseWriter.WriteErrorAsync(context,
                "Failed to discover service",
                StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task HandleStartImport(HttpContext context)
    {
        var entitlementGate = LicenseGate.RequireEntitlement(
            context, "import.geoserver", "GeoServer Import");
        if (entitlementGate is not null)
        {
            await entitlementGate.ExecuteAsync(context);
            return;
        }

        var cancellationToken = context.RequestAborted;
        GeoServerImportJobManager? jobManager = null;
        string? jobId = null;

        GeoServerImportApiRequest? request;
        try
        {
            request = await context.Request.ReadFromJsonAsync(
                GeoServerImportApiJsonContext.Default.GeoServerImportApiRequest,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: ReadFromJsonAsync can throw JsonException, NotSupportedException,
        // or IOException for malformed/unreadable request bodies; map all of them to a 400 response.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.RequestDeserializationFailed(GetLogger(context), ex);
            await AdminResponseWriter.WriteErrorAsync(context, "Invalid request body", StatusCodes.Status400BadRequest);
            return;
        }

        if (request == null)
        {
            await AdminResponseWriter.WriteErrorAsync(context, "Request body is required", StatusCodes.Status400BadRequest);
            return;
        }

        // Validate required fields
        if (string.IsNullOrWhiteSpace(request.GeoServerRestUrl))
        {
            await AdminResponseWriter.WriteErrorAsync(context, "GeoServerRestUrl is required", StatusCodes.Status400BadRequest);
            return;
        }

        if (MigrationTimeoutValidation.Validate(request.RequestTimeoutSeconds, "RequestTimeoutSeconds") is { } timeoutError)
        {
            await AdminResponseWriter.WriteErrorAsync(context, timeoutError, StatusCodes.Status400BadRequest);
            return;
        }

        var allowUnsafeLocalStartUrls = GeoServerImportExecutionSettings.ShouldAllowUnsafeLocalUrls(context.RequestServices);
        var allowedHostSuffixes = context.RequestServices.GetAllowedMigrationServiceHostSuffixes();
        var startUrlValidation = await GeoServerServiceUrlValidation.ValidateAsync(
            request.GeoServerRestUrl,
            allowUnsafeLocalStartUrls,
            allowedHostSuffixes,
            cancellationToken);
        if (!startUrlValidation.IsValid)
        {
            await AdminResponseWriter.WriteErrorAsync(context,
                startUrlValidation.ErrorMessage!,
                StatusCodes.Status400BadRequest);
            return;
        }

        if (ValidateSupportedImportOptions(request) is { } unsupportedOptionError)
        {
            await AdminResponseWriter.WriteErrorAsync(context, unsupportedOptionError, StatusCodes.Status400BadRequest);
            return;
        }

        var queuedCredentialValidationError = ValidateQueuedCredentialRequest(context, request);
        if (queuedCredentialValidationError != null)
        {
            await AdminResponseWriter.WriteErrorAsync(context, queuedCredentialValidationError, StatusCodes.Status400BadRequest);
            return;
        }

        // Safety gate: non-dry-run imports apply the reviewed migration manifest to the
        // Honua catalog. Require explicit operator opt-in via applyMode=true so that an
        // unintended request body cannot trigger catalog mutation.
        var isDryRun = request.DryRun ?? false;
        var isApplyMode = request.ApplyMode ?? false;
        if (!isDryRun && !isApplyMode)
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                "Non-dry-run GeoServer imports require applyMode=true to acknowledge that the reviewed migration manifest will be applied to the Honua catalog.",
                StatusCodes.Status400BadRequest);
            return;
        }

        try
        {
            jobManager = context.RequestServices.GetRequiredService<GeoServerImportJobManager>();
            // Generate job ID
            jobId = Guid.NewGuid().ToString("N")[..12];

            // Create import request
            var importRequest = new GeoServerImportRequest
            {
                JobId = jobId,
                TenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId,
                GeoServerRestUrl = request.GeoServerRestUrl,
                Username = request.Username,
                PasswordSecretReference = request.PasswordSecretReference,
                TargetHonuaUrl = request.TargetHonuaUrl ?? "https://localhost", // Placeholder for dry run
                HonuaApiKeySecretReference = request.HonuaApiKeySecretReference,
                WorkspaceNames = request.WorkspaceNames,
                DataStoreNames = request.DataStoreNames,
                LayerNames = request.LayerNames,
                ImportStyles = request.ImportStyles ?? false,
                OverwriteExisting = request.OverwriteExisting ?? false,
                DryRun = isDryRun,
                ApplyMode = isApplyMode,
                TargetSrid = request.TargetSrid,
                RequestTimeoutSeconds = request.RequestTimeoutSeconds ?? 120,
                MaxRetries = request.MaxRetries ?? 3,
                AutoPublishLayers = request.AutoPublishLayers ?? true,
                BatchSize = request.BatchSize ?? 10,
                ImportOptions = request.ImportOptions != null ? new GeoServerImportOptions
                {
                    UnsupportedDataStoreBehavior = request.ImportOptions.UnsupportedDataStoreBehavior ?? UnsupportedResourceBehavior.LogWarning,
                    UnsupportedLayerBehavior = request.ImportOptions.UnsupportedLayerBehavior ?? UnsupportedResourceBehavior.LogWarning,
                    UnsupportedStyleBehavior = request.ImportOptions.UnsupportedStyleBehavior ?? UnsupportedResourceBehavior.LogWarning,
                    ContinueOnResourceFailure = request.ImportOptions.ContinueOnResourceFailure ?? true,
                    WorkspaceNameMappings = request.ImportOptions.WorkspaceNameMappings,
                    DefaultWorkspaceName = request.ImportOptions.DefaultWorkspaceName ?? "geoserver-import"
                } : null,
                AllowUnsafeLocalUrls = allowUnsafeLocalStartUrls
            };

            var progress = GeoServerImportProgress.CreateInitial(
                jobId,
                request.GeoServerRestUrl,
                importRequest.TargetHonuaUrl);

            await jobManager.SubmitAsync(importRequest, progress, cancellationToken).ConfigureAwait(false);

            Log.ImportJobQueued(GetLogger(context), jobId, request.GeoServerRestUrl);

            var response = new GeoServerImportJobResponse
            {
                JobId = jobId,
                Message = "GeoServer import job started",
                StatusUrl = $"jobs/{jobId}",
                CancelUrl = $"jobs/{jobId}/cancel"
            };

            await Results.Json(response, GeoServerImportApiJsonContext.Default.GeoServerImportJobResponse,
                    statusCode: StatusCodes.Status202Accepted)
                .ExecuteAsync(context);
        }
        catch (InvalidOperationException ex) when (ex.Message == ImportExecutionJobQueue<GeoServerImportRequest, GeoServerImportProgress>.DurableQueueUnavailableMessage)
        {
            Log.ImportStartFailed(GetLogger(context), request.GeoServerRestUrl, ex);
            await AdminResponseWriter.WriteErrorAsync(
                context,
                "Durable import storage is unavailable. Configure the system database and job worker.",
                StatusCodes.Status503ServiceUnavailable);
        }
        catch (ArgumentException ex)
        {
            Log.ImportStartFailed(GetLogger(context), request.GeoServerRestUrl, ex);
            await AdminResponseWriter.WriteErrorAsync(
                context,
                "Invalid GeoServer import request.",
                StatusCodes.Status400BadRequest);
        }
        // Intentionally generic: the endpoint maps unexpected admission failures to a
        // generic 500 rather than exposing storage exception details.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.ImportStartFailed(GetLogger(context), request.GeoServerRestUrl, ex);
            await AdminResponseWriter.WriteErrorAsync(context, "Failed to queue import job", StatusCodes.Status500InternalServerError);
        }
    }

    private static string? ValidateSupportedImportOptions(GeoServerImportApiRequest request)
    {
        if (request.OverwriteExisting == true)
        {
            return "overwriteExisting=true is not supported for GeoServer imports; existing resources are kept and not replaced.";
        }

        if (request.MaxRetries is { } maxRetries && maxRetries != 3)
        {
            return "maxRetries is not supported for GeoServer imports; each request uses the client's fixed retry behavior instead.";
        }

        if (request.BatchSize is { } batchSize && batchSize != 10)
        {
            return "batchSize is not supported for GeoServer imports; resources are imported individually instead.";
        }

        return ValidateSupportedNestedOptions(request.ImportOptions);
    }

    private static string? ValidateSupportedNestedOptions(GeoServerImportApiOptions? options)
    {
        if (options is null)
        {
            return null;
        }

        if (options.UnsupportedDataStoreBehavior is { } dataStoreBehavior && dataStoreBehavior != UnsupportedResourceBehavior.LogWarning)
        {
            return "importOptions.unsupportedDataStoreBehavior is not supported for GeoServer imports; unsupported data stores are always recorded with warnings.";
        }

        if (options.UnsupportedLayerBehavior is { } layerBehavior && layerBehavior != UnsupportedResourceBehavior.LogWarning)
        {
            return "importOptions.unsupportedLayerBehavior is not supported for GeoServer imports; unsupported layers are always recorded with warnings.";
        }

        if (options.ContinueOnResourceFailure == false)
        {
            return "importOptions.continueOnResourceFailure=false is not supported for GeoServer imports; the importer continues past per-resource failures and records them on the job.";
        }

        if (options.WorkspaceNameMappings is { Count: > 0 })
        {
            return "importOptions.workspaceNameMappings is not supported for GeoServer imports; source workspace names are kept unchanged.";
        }

        if (!string.IsNullOrWhiteSpace(options.DefaultWorkspaceName) &&
            !string.Equals(options.DefaultWorkspaceName, "geoserver-import", StringComparison.Ordinal))
        {
            return "importOptions.defaultWorkspaceName is not supported for GeoServer imports; source workspace names are kept unchanged.";
        }

        return null;
    }

    private static string? ValidateQueuedCredentialRequest(HttpContext context, GeoServerImportApiRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.Password))
        {
            return "Password must be provided as passwordSecretReference for queued GeoServer imports.";
        }

        if (!string.IsNullOrWhiteSpace(request.HonuaApiKey))
        {
            return "HonuaApiKey must be provided as honuaApiKeySecretReference for queued GeoServer imports.";
        }

        if (string.IsNullOrWhiteSpace(request.PasswordSecretReference) &&
            string.IsNullOrWhiteSpace(request.HonuaApiKeySecretReference))
        {
            return null;
        }

        return RequestSecretReferenceValidation.Validate(
                context.RequestServices, request.PasswordSecretReference, "PasswordSecretReference")
            ?? RequestSecretReferenceValidation.Validate(
                context.RequestServices, request.HonuaApiKeySecretReference, "HonuaApiKeySecretReference");
    }

    private static async Task HandleListJobs(HttpContext context)
    {
        var cancellationToken = context.RequestAborted;
        var jobManager = context.RequestServices.GetRequiredService<GeoServerImportJobManager>();
        var jobIds = await jobManager.ProgressStore.GetActiveJobIdsAsync(cancellationToken).ConfigureAwait(false);
        var jobs = new List<GeoServerImportJob>(jobIds.Count);

        foreach (var jobId in jobIds)
        {
            var progress = await jobManager.ProgressStore.GetProgressAsync(jobId, cancellationToken).ConfigureAwait(false);
            if (progress != null && IsActiveStatus(progress.Status)
                && await OperationTenantAuthorization.CanAccessJobAsync(context, jobId, cancellationToken).ConfigureAwait(false))
            {
                jobs.Add(ToJob(progress));
            }
        }

        var response = new GeoServerImportJobsResponse { Jobs = jobs.ToArray() };
        await Results.Json(response, GeoServerImportApiJsonContext.Default.GeoServerImportJobsResponse)
            .ExecuteAsync(context);
    }

    private static async Task HandleGetJobStatus(HttpContext context)
    {
        var jobId = context.GetRouteValue("jobId")?.ToString();
        if (string.IsNullOrWhiteSpace(jobId))
        {
            await AdminResponseWriter.WriteErrorAsync(context, "Job ID is required", StatusCodes.Status400BadRequest);
            return;
        }

        var cancellationToken = context.RequestAborted;
        var jobManager = context.RequestServices.GetRequiredService<GeoServerImportJobManager>();

        try
        {
            var progress = await jobManager.ProgressStore.GetProgressAsync(jobId, cancellationToken);
            if (progress == null || !await OperationTenantAuthorization.CanAccessJobAsync(context, jobId, cancellationToken).ConfigureAwait(false))
            {
                await AdminResponseWriter.WriteErrorAsync(context, "GeoServer import job not found", StatusCodes.Status404NotFound);
                return;
            }

            await Results.Json(ToJob(progress), GeoServerImportApiJsonContext.Default.GeoServerImportJob)
                .ExecuteAsync(context);
        }
        // Intentionally generic: top-level endpoint boundary; any unexpected failure reading
        // job status maps to a generic 500 rather than leaking exception details to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.JobStatusFailed(GetLogger(context), jobId, ex);
            await AdminResponseWriter.WriteErrorAsync(context, "Failed to retrieve import job", StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task HandleCancelJob(HttpContext context)
    {
        var jobId = context.GetRouteValue("jobId")?.ToString();
        if (string.IsNullOrWhiteSpace(jobId))
        {
            await AdminResponseWriter.WriteErrorAsync(context, "Job ID is required", StatusCodes.Status400BadRequest);
            return;
        }

        var cancellationToken = context.RequestAborted;
        var jobManager = context.RequestServices.GetRequiredService<GeoServerImportJobManager>();

        try
        {
            var progress = await jobManager.ProgressStore.GetProgressAsync(jobId, cancellationToken);
            if (progress == null || !await OperationTenantAuthorization.CanAccessJobAsync(context, jobId, cancellationToken).ConfigureAwait(false))
            {
                await AdminResponseWriter.WriteErrorAsync(context, "GeoServer import job not found", StatusCodes.Status404NotFound);
                return;
            }

            if (!IsActiveStatus(progress.Status))
            {
                await AdminResponseWriter.WriteErrorAsync(context,
                    $"Cannot cancel job in {progress.Status} status",
                    StatusCodes.Status409Conflict);
                return;
            }

            await jobManager.RequestCancellationAsync(jobId, cancellationToken).ConfigureAwait(false);

            var cancelledProgress = progress with
            {
                Status = GeoServerImportStatus.Cancelled,
                CompletedAt = DateTimeOffset.UtcNow,
                CurrentPhase = "Cancellation requested"
            };

            var transition = await jobManager.TryTransitionAsync(jobId, cancelledProgress,
                ((IOperationProgress)progress).Status, cancellationToken).ConfigureAwait(false);
            while (transition.Outcome == ProgressCompareAndSetOutcome.StatusMismatch &&
                transition.CurrentProgress is GeoServerImportProgress current && IsActiveStatus(current.Status))
            {
                cancelledProgress = current with
                {
                    Status = GeoServerImportStatus.Cancelled,
                    CompletedAt = DateTimeOffset.UtcNow,
                    CurrentPhase = "Cancellation requested"
                };
                transition = await jobManager.TryTransitionAsync(jobId, cancelledProgress,
                    ((IOperationProgress)current).Status, cancellationToken).ConfigureAwait(false);
            }
            if (transition.Outcome != ProgressCompareAndSetOutcome.Updated)
            {
                await AdminResponseWriter.WriteErrorAsync(context,
                    "GeoServer import job is no longer active", StatusCodes.Status409Conflict);
                return;
            }

            await context.RequestServices.GetRequiredService<ImportRunTerminalCallback>()
                .EndRunAsync(jobId, MigrationRunStatus.Cancelled).ConfigureAwait(false);
            Log.ImportJobCancelled(GetLogger(context), jobId);

            var response = new GeoServerImportCancelResponse
            {
                JobId = jobId,
                Message = "GeoServer import job cancelled successfully"
            };

            await Results.Json(response, GeoServerImportApiJsonContext.Default.GeoServerImportCancelResponse)
                .ExecuteAsync(context);
        }
        // Intentionally generic: top-level endpoint boundary; any unexpected failure
        // cancelling the job maps to a generic 500 rather than leaking exception details.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.JobCancelFailed(GetLogger(context), jobId, ex);
            await AdminResponseWriter.WriteErrorAsync(context, "Failed to cancel import job", StatusCodes.Status500InternalServerError);
        }
    }

    private static bool IsActiveStatus(GeoServerImportStatus status)
        => status is not (GeoServerImportStatus.Completed or GeoServerImportStatus.Failed or GeoServerImportStatus.Cancelled);

    private static GeoServerImportJob ToJob(GeoServerImportProgress progress)
        => new()
        {
            JobId = progress.JobId,
            Status = MapProgressStatusToJobStatus(progress.Status),
            QueuedAt = progress.StartedAt,
            StartedAt = progress.StartedAt,
            CompletedAt = progress.CompletedAt,
            GeoServerUrl = progress.SourceGeoServerUrl,
            ErrorMessage = progress.ErrorMessage,
            Progress = progress
        };

    private static GeoServerImportJobStatus MapProgressStatusToJobStatus(GeoServerImportStatus status) => status switch
    {
        GeoServerImportStatus.Queued => GeoServerImportJobStatus.Queued,
        GeoServerImportStatus.Discovering => GeoServerImportJobStatus.Processing,
        GeoServerImportStatus.ImportingWorkspaces => GeoServerImportJobStatus.Processing,
        GeoServerImportStatus.ImportingDataStores => GeoServerImportJobStatus.Processing,
        GeoServerImportStatus.ImportingLayers => GeoServerImportJobStatus.Processing,
        GeoServerImportStatus.ImportingStyles => GeoServerImportJobStatus.Processing,
        GeoServerImportStatus.Validating => GeoServerImportJobStatus.Processing,
        GeoServerImportStatus.Completed => GeoServerImportJobStatus.Completed,
        GeoServerImportStatus.Failed => GeoServerImportJobStatus.Failed,
        GeoServerImportStatus.Cancelled => GeoServerImportJobStatus.Cancelled,
        _ => GeoServerImportJobStatus.Queued
    };

    private static ILogger<GeoServerImportEndpointsLog> GetLogger(HttpContext context) =>
        context.RequestServices.GetRequiredService<ILogger<GeoServerImportEndpointsLog>>();

    internal sealed class GeoServerImportEndpointsLog;

    private static partial class Log
    {
        [LoggerMessage(7950, LogLevel.Warning, "Failed to deserialize request")]
        public static partial void RequestDeserializationFailed(ILogger logger, Exception exception);

        [LoggerMessage(7951, LogLevel.Warning, "Service discovery failed for {GeoServerUrl}")]
        public static partial void ServiceDiscoveryFailed(ILogger logger, string geoServerUrl, Exception exception);

        [LoggerMessage(7952, LogLevel.Information, "GeoServer import job {JobId} queued: {GeoServerUrl}")]
        public static partial void ImportJobQueued(ILogger logger, string jobId, string geoServerUrl);

        [LoggerMessage(7953, LogLevel.Warning, "Failed to start import for {GeoServerUrl}")]
        public static partial void ImportStartFailed(ILogger logger, string geoServerUrl, Exception exception);

        [LoggerMessage(7954, LogLevel.Information, "GeoServer import job {JobId} cancelled by user")]
        public static partial void ImportJobCancelled(ILogger logger, string jobId);

        [LoggerMessage(7956, LogLevel.Warning, "Failed to get import job status for {JobId}")]
        public static partial void JobStatusFailed(ILogger logger, string jobId, Exception exception);

        [LoggerMessage(7957, LogLevel.Warning, "Failed to cancel import job {JobId}")]
        public static partial void JobCancelFailed(ILogger logger, string jobId, Exception exception);
    }
}

// Request/Response DTOs for the API

internal sealed record GeoServerImportJobResponse
{
    public required string JobId { get; init; }

    public required string Message { get; init; }

    public required string StatusUrl { get; init; }

    public required string CancelUrl { get; init; }
}

internal sealed record GeoServerImportJobsResponse
{
    public required GeoServerImportJob[] Jobs { get; init; }
}

internal sealed record GeoServerImportCancelResponse
{
    public required string JobId { get; init; }

    public required string Message { get; init; }
}

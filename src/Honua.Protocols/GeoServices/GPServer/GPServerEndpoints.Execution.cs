// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Geoprocessing;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Honua.Protocols.GeoServices.GPServer.Models;
using Honua.Protocols.GeoServices.NAServer;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.GeoServices.GPServer;

internal static partial class GPServerEndpoints
{
    private static async Task<IResult> HandleSubmitJob(HttpContext context, CancellationToken ct,
        Func<IReadOnlyDictionary<string, string>>? readSoapParameters = null)
    {
        ct = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var serviceId = context.Request.RouteValues["serviceId"]?.ToString() ?? "";
        var taskName = context.Request.RouteValues["taskName"]?.ToString() ?? "";
        EnrichActivity("SubmitJob", serviceId, taskName);
        var logger = ResolveLogger(context);

        var jobService = context.RequestServices.GetRequiredService<IGeoprocessingJobService>();

        try
        {
            if (readSoapParameters is null && NAServerMetadata.IsUtilityTask(taskName))
            {
                // The utility tasks are synchronous by contract (GSR publishes them as
                // esriExecutionTypeSynchronous); there is no job to enqueue.
                return SetSpanErrorAndReturn(
                    StandardErrorHelpers.CreateBadRequest(
                        context,
                        $"Task '{taskName}' is synchronous. Use the execute route."),
                    "Utility task has no job form");
            }

            var serviceValidation = await ValidateServiceAsync(context, serviceId, logger, ct);
            if (!serviceValidation.IsValid)
            {
                return serviceValidation.ErrorResult!;
            }

            // Auth must precede parameter reading to guarantee 401/403 before 400
            // on invalid input from unauthenticated callers (see IGeoprocessingJobService contract).
            var processCatalog = context.RequestServices.GetRequiredService<IProcessCatalog>();
            var definition = ResolveTaskDefinition(processCatalog, taskName);
            if (definition is null)
            {
                // Preserve auth-before-validation for an unknown task without inventing
                // a canonical process identity from an untrusted route alias.
                await jobService.EnsureCallerAuthorizedAsync(context.User,
                    OperatorResourceType.Process, OperatorOperation.Execute, ct).ConfigureAwait(false);
                throw new GeoprocessingNotFoundException($"Task '{taskName}' was not found.");
            }
            var execution = new GPServerExecutionContext(serviceId, taskName, definition.ProcessId);
            await jobService.EnsureGPServerExecutionAuthorizedAsync(context.User, execution, ct).ConfigureAwait(false);

            var contentTypeError = readSoapParameters is null ? ValidateFormPostContentType(context) : null;
            if (contentTypeError is not null)
            {
                return contentTypeError;
            }

            var parameters = readSoapParameters is null
                ? await GPServerParameterTranslation.ReadRequestParametersAsync(context, ct)
                : readSoapParameters();
            var formatError = ValidateJsonFormat(context, parameters);
            if (formatError != null)
            {
                return formatError;
            }

            // Recognized GP environment controls use the same parsing/threading as
            // synchronous execute. env:outSR, env:workspace, and
            // env:overwriteOutput affect result handling. Processing spatial-reference
            // overrides are rejected until the engine can honor them; other
            // unsupported env:* controls also yield a clear 400.
            var envError = TryParseEnvControls(context, logger, parameters, out var envControls);
            if (envError != null)
            {
                return envError;
            }

            if (definition.RuntimeProfile == RuntimeProfiles.Native
                && (envControls.Workspace is not null || envControls.OverwriteOutput is not null))
            {
                return SetSpanErrorAndReturn(
                    StandardErrorHelpers.CreateBadRequest(context,
                        "env:workspace and env:overwriteOutput are not supported by the native GDAL worker runtime."),
                    "Native workspace controls unavailable");
            }

            if (RoutingProcessDefinitions.Handles(definition.ProcessId))
            {
                if (envControls.ProcessSr is not null || envControls.Workspace is not null || envControls.OverwriteOutput is not null)
                {
                    return StandardErrorHelpers.CreateBadRequest(context, "Routing jobs support only output spatial-reference GP environment controls.");
                }
                parameters = RoutingAsyncWebTools.Translate(definition, parameters, envControls.OutSr);
            }

            var planResult = BuildSubmissionPlan(
                definition,
                serviceId,
                parameters,
                GeoServicesGeometryConverter.ResolveConfiguredCurveVertexBudget(context.RequestServices));
            if (planResult.CapabilityError is not null)
            {
                return SetSpanErrorAndReturn(
                    StandardErrorHelpers.CreateBadRequest(context, planResult.CapabilityError),
                    "FeatureSet requires feature-collection execution");
            }

            var plan = planResult.Plan!;
            var workingSrid = RoutingProcessDefinitions.Handles(definition.ProcessId)
                ? int.Parse(parameters["output_srid"], CultureInfo.InvariantCulture)
                : ResolveWorkingSrid(parameters, planResult.InputSpatialReference);
            var protocolMetadata = BuildProtocolMetadata(
                serviceId, taskName, definition, parameters, envControls, workingSrid, planResult.FeatureSchema);
            var job = await jobService.SubmitGPServerJobAsync(
                plan,
                ResolveIdempotencyKey(parameters),
                context.User,
                execution,
                protocolMetadata,
                ct);

            var response = new GPSubmitJobResponse
            {
                JobId = job.OperationId,
                JobStatus = FormatJobStatus(job.Status)
            };

            return Results.Json(
                response,
                GPServerJsonContext.Default.GPSubmitJobResponse,
                contentType: "application/json");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all: this is the request-handling boundary for the
            // submitJob endpoint. MapExceptionToResult records telemetry and always
            // logs (LogAndReturn) before translating any exception type into a
            // GeoServices-format error response, so nothing here is silently swallowed.
            return MapExceptionToResult(context, logger, "SubmitJob", ex);
        }
    }

    private static async Task<IResult> HandleExecute(HttpContext context, CancellationToken ct,
        Func<IReadOnlyDictionary<string, string>>? readSoapParameters = null)
    {
        ct = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var serviceId = context.Request.RouteValues["serviceId"]?.ToString() ?? "";
        var taskName = context.Request.RouteValues["taskName"]?.ToString() ?? "";
        EnrichActivity("Execute", serviceId, taskName);
        // Tag the activity so telemetry can distinguish sync /execute from
        // async /submitJob even though both flow through the same job runtime.
        Activity.Current?.SetTag("gpserver.syncExecute", true);
        var logger = ResolveLogger(context);
        GPServerLog.ExecuteRequested(logger, taskName);

        var jobService = context.RequestServices.GetRequiredService<IGeoprocessingJobService>();
        var terminalService = context.RequestServices.GetRequiredService<IGeoprocessingJobTerminalService>();

        // Tracks a successfully submitted job so an abandoned synchronous request
        // (timeout / client disconnect) can best-effort cancel it instead of leaving
        // it running with no client left to consume the result.
        string? submittedJobId = null;

        try
        {
            if (readSoapParameters is null && NAServerMetadata.IsUtilityTask(taskName))
            {
                // Read-only projection of the routing provider: no job, no job
                // authorization, anonymous like the NAServer solves it describes, and
                // answered for every service id like them.
                return await HandleNetworkAnalysisUtilityExecuteAsync(context, taskName, ct).ConfigureAwait(false);
            }

            var serviceValidation = await ValidateServiceAsync(context, serviceId, logger, ct);
            if (!serviceValidation.IsValid)
            {
                return serviceValidation.ErrorResult!;
            }

            // Auth must precede parameter reading to guarantee 401/403 before 400.
            var processCatalog = context.RequestServices.GetRequiredService<IProcessCatalog>();
            var definition = ResolveTaskDefinition(processCatalog, taskName);
            if (definition is null)
            {
                // Preserve auth-before-validation for an unknown task without inventing
                // a canonical process identity from an untrusted route alias.
                await jobService.EnsureCallerAuthorizedAsync(context.User,
                    OperatorResourceType.Process, OperatorOperation.Execute, ct).ConfigureAwait(false);
                throw new GeoprocessingNotFoundException($"Task '{taskName}' was not found.");
            }
            var execution = new GPServerExecutionContext(serviceId, taskName, definition.ProcessId);
            await jobService.EnsureGPServerExecutionAuthorizedAsync(context.User, execution, ct).ConfigureAwait(false);

            var contentTypeError = readSoapParameters is null ? ValidateFormPostContentType(context) : null;
            if (contentTypeError is not null)
            {
                return contentTypeError;
            }

            var parameters = readSoapParameters is null
                ? await GPServerParameterTranslation.ReadRequestParametersAsync(context, ct)
                : readSoapParameters();
            var formatError = ValidateJsonFormat(context, parameters);
            if (formatError != null)
            {
                return formatError;
            }

            var envError = TryParseEnvControls(context, logger, parameters, out var envControls);
            if (envError != null)
            {
                return envError;
            }

            if (!GPServerExecutionPolicy.IsJobCallable(definition))
            {
                return SetSpanErrorAndReturn(
                    StandardErrorHelpers.CreateBadRequest(
                        context,
                        $"Task '{definition.ProcessId}' cannot execute through GPServer because it is "
                        + $"classified as {definition.ExecutionKind} with modes "
                        + $"'{definition.SupportedExecutionModes}'. "
                        + (definition.ExecutionCapabilityReason
                            ?? "The catalog does not declare an asynchronous job capability.")),
                    "Task is not job-callable");
            }

            // Respect the task's ExecutionType: only sync-eligible tasks may run
            // inline. Async-only tasks get a clear, correct capability message
            // pointing at submitJob instead of a faked synchronous result.
            if (!GPServerExecutionPolicy.IsSynchronous(definition))
            {
                return SetSpanErrorAndReturn(
                    StandardErrorHelpers.CreateBadRequest(context,
                        $"Task '{definition.ProcessId}' is asynchronous ({GPServerExecutionPolicy.AsynchronousExecutionType}). " +
                        "Use the submitJob route and poll the job status; the synchronous execute route is only " +
                        "available for sync-eligible (deterministic single-geometry) tasks."),
                    "Task is not sync-eligible");
            }

            if (definition.RuntimeProfile == RuntimeProfiles.Native
                && (envControls.Workspace is not null || envControls.OverwriteOutput is not null))
            {
                return SetSpanErrorAndReturn(
                    StandardErrorHelpers.CreateBadRequest(context,
                        "env:workspace and env:overwriteOutput are not supported by the native GDAL worker runtime."),
                    "Native workspace controls unavailable");
            }

            var planResult = BuildSubmissionPlan(
                definition,
                serviceId,
                parameters,
                GeoServicesGeometryConverter.ResolveConfiguredCurveVertexBudget(context.RequestServices));
            if (planResult.CapabilityError is not null)
            {
                return SetSpanErrorAndReturn(
                    StandardErrorHelpers.CreateBadRequest(context, planResult.CapabilityError),
                    "FeatureSet requires feature-collection execution");
            }

            var workingSrid = ResolveWorkingSrid(parameters, planResult.InputSpatialReference);
            var protocolMetadata = BuildProtocolMetadata(
                serviceId, taskName, definition, parameters, envControls, workingSrid, planResult.FeatureSchema);
            var job = await jobService.SubmitGPServerJobAsync(
                planResult.Plan!,
                ResolveIdempotencyKey(parameters),
                context.User,
                execution,
                protocolMetadata,
                ct);
            submittedJobId = job.OperationId;

            // Synchronous contract: block until the canonical runtime reaches a
            // terminal state, then return results inline. Execution itself flows
            // through the same job runtime as submitJob — sync is a protocol
            // projection, not a separate engine.
            var terminal = await terminalService.WaitForResultAsync(
                job.OperationId,
                context.User,
                TimeSpan.FromSeconds(30),
                ct);

            if (terminal.Outcome == GeoprocessingTerminalResultOutcome.Failed)
            {
                return BuildExecuteFailureResponse(context, terminal.Job!, "esriJobFailed");
            }

            if (terminal.Outcome == GeoprocessingTerminalResultOutcome.Cancelled)
            {
                return BuildExecuteFailureResponse(context, terminal.Job!, "esriJobCancelled");
            }

            if (terminal.Outcome == GeoprocessingTerminalResultOutcome.Timeout)
            {
                DispatchOrphanedExecuteJobCancellation(
                    terminalService, job.OperationId, serviceId, taskName, context.User, logger);
                return SetSpanErrorAndReturn(
                    StandardErrorHelpers.CreateRequestTimeout(context,
                        "Synchronous GP execution did not complete within the request timeout. " +
                        "Use submitJob for long-running execution."),
                    "Synchronous execution timed out");
            }

            if (terminal.Outcome == GeoprocessingTerminalResultOutcome.ClientDisconnected)
            {
                DispatchOrphanedExecuteJobCancellation(
                    terminalService, job.OperationId, serviceId, taskName, context.User, logger);
                return context.RequestAborted.IsCancellationRequested
                    ? Results.StatusCode(499)
                    : SetSpanErrorAndReturn(
                        StandardErrorHelpers.CreateRequestTimeout(context,
                            "Synchronous GP execution exceeded the configured request timeout."),
                        "Synchronous execution timed out");
            }

            if (terminal.Outcome == GeoprocessingTerminalResultOutcome.NotFound)
            {
                throw new GeoprocessingNotFoundException($"Job '{job.OperationId}' not found.");
            }

            var resultPackage = await InlineFeatureStreamsAsync(context, terminal.Job!, terminal.ResultPackage!)
                .ConfigureAwait(false);
            return BuildExecuteSuccessResponse(
                resultPackage, terminal.Job!, envControls, workingSrid,
                BaseUrlResolver.GetBaseUrl(context),
                context.RequestServices
                    .GetService<Honua.Core.Features.Geoprocessing.Abstractions.IGeoprocessingOutputObjectStore>());
        }
        catch (TimeoutException)
        {
            DispatchOrphanedExecuteJobCancellation(terminalService, submittedJobId, serviceId, taskName, context.User, logger);
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateRequestTimeout(context,
                    "Synchronous GP execution did not complete within the request timeout. " +
                    "Use submitJob for long-running execution."),
                "Synchronous execution timed out");
        }
        catch (OperationCanceledException ex)
        {
            // Caller disconnected or the limits timeout token tripped while the
            // submitted job was still running; cancel the orphan before mapping.
            DispatchOrphanedExecuteJobCancellation(terminalService, submittedJobId, serviceId, taskName, context.User, logger);
            return MapExceptionToResult(context, logger, "Execute", ex);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all: final fallback after the TimeoutException/
            // OperationCanceledException cases above. MapExceptionToResult logs and
            // records telemetry for every exception type before mapping to a response.
            return MapExceptionToResult(context, logger, "Execute", ex);
        }
    }

    // Cancellation of a synchronous job whose client has gone runs on a detached token and never throws, because the request token has already tripped and the orphaned job is a capacity leak.
    private static void DispatchOrphanedExecuteJobCancellation(
        IGeoprocessingJobTerminalService terminalService,
        string? jobId,
        string serviceId,
        string taskName,
        System.Security.Claims.ClaimsPrincipal user,
        ILogger logger)
    {
        if (string.IsNullOrEmpty(jobId))
        {
            return;
        }

        GPServerLog.OrphanedExecuteJobCancelRequested(logger, jobId);
        terminalService.DispatchGPServerOrphanedCancellation(
            jobId,
            serviceId,
            taskName,
            user,
            TimeSpan.FromSeconds(10));
    }
}

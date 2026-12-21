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
    private static Task<AnalysisResultPackage> InlineFeatureStreamsAsync(
        HttpContext context,
        ExecutionJobRecord job,
        AnalysisResultPackage package)
    {
        var services = context.RequestServices;
        var projection = new FeatureStreamInlineProjection(
            new FeatureStreamRouteContext(
                job.OperationId,
                services.GetService<IGeoprocessingOutputObjectStore>(),
                BaseUrlResolver.GetBaseUrl(context)),
            new FeatureStreamMaterializeRequest
            {
                Job = job,
                Reader = services.GetService<Honua.Geoprocessing.Execution.IGeoprocessingFeatureStreamReader>(),
                MaximumBytes = services.GetService<IOptions<GeoprocessingExecutorOptions>>()?.Value.MaxArtifactBytes ?? 0,
            });
        return GeoprocessingFeatureStreamResults.WithFeaturesOrContentRoutesAsync(package, projection, context.RequestAborted);
    }

    // A staged artifact result carries the authenticated content route, and when this host cannot serve it the value degrades to the label rather than a link that cannot succeed.
    private static string ResolveArtifactValue(
        ArtifactRef artifact,
        string jobId,
        int artifactIndex,
        string baseUrl,
        Honua.Core.Features.Geoprocessing.Abstractions.IGeoprocessingOutputObjectStore? outputStore)
    {
        if (artifact.Metadata.TryGetValue(
                Honua.Core.Features.Geoprocessing.Raster.RasterOutputArtifactMetadata.Staged, out var staged)
            && string.Equals(staged, "true", StringComparison.OrdinalIgnoreCase))
        {
            return Honua.Core.Features.Geoprocessing.Raster.RasterOutputContentRoutes.CanServe(
                    outputStore,
                    artifact.Metadata.GetValueOrDefault(
                        Honua.Core.Features.Geoprocessing.Raster.RasterOutputArtifactMetadata.StoreProvider),
                    artifact.Metadata.GetValueOrDefault(
                        Honua.Core.Features.Geoprocessing.Raster.RasterOutputArtifactMetadata.StoreReference))
                ? Honua.Core.Features.Geoprocessing.Raster.RasterOutputContentRoutes.Build(
                    baseUrl, jobId, artifactIndex)
                : artifact.Label;
        }

        if (artifact.Uri is { } uri)
        {
            return uri.StartsWith('/') && !string.IsNullOrWhiteSpace(baseUrl)
                ? $"{baseUrl.TrimEnd('/')}{uri}"
                : uri;
        }

        return artifact.Label;
    }

    // GSR clients treat a response with no error object as success, so a failed or cancelled synchronous job returns an error envelope rather than an empty result that only carries a failed jobStatus.
    private static IResult BuildExecuteFailureResponse(HttpContext context, ExecutionJobRecord job, string jobStatus)
    {
        var cancelled = string.Equals(jobStatus, "esriJobCancelled", StringComparison.Ordinal);
        var details = new List<string>
        {
            $"jobId: {job.OperationId}",
            $"jobStatus: {jobStatus}"
        };
        if (!string.IsNullOrWhiteSpace(job.ErrorMessage))
        {
            details.Add(job.ErrorMessage);
        }

        return SetSpanErrorAndReturn(
            StandardErrorHelpers.CreateInternalServerError(
                context,
                cancelled
                    ? $"Error executing tool: synchronous GP job '{job.OperationId}' was cancelled."
                    : $"Error executing tool: synchronous GP job '{job.OperationId}' failed.",
                details),
            $"Synchronous execution {jobStatus}");
    }

    private static IResult BuildExecuteSuccessResponse(
        AnalysisResultPackage resultPackage,
        ExecutionJobRecord job,
        EnvControls envControls,
        int workingSrid,
        string baseUrl,
        Honua.Core.Features.Geoprocessing.Abstractions.IGeoprocessingOutputObjectStore? outputStore)
    {
        var results = new List<GPResultResponse>();
        var messages = new List<GPJobMessage>();

        foreach (var warning in job.Warnings)
        {
            messages.Add(new GPJobMessage { Type = "esriJobMessageTypeWarning", Description = warning });
        }

        if (resultPackage != null)
        {
            var allKinds = resultPackage.Artifacts.Select(a => a.Kind).ToArray();
            for (var index = 0; index < resultPackage.Artifacts.Count; index++)
            {
                var artifact = resultPackage.Artifacts[index];
                var paramName = ResolvePublishedOutputParameterName(job, artifact, index, allKinds);
                var dataType = FormatDataType(artifact.Kind);
                var value = ResolveArtifactValue(artifact, job.OperationId, index, baseUrl, outputStore);
                var resultSrid = workingSrid;

                if (envControls.OutSr is { } outSr && artifact.Kind == ArtifactKind.FeatureLayer)
                {
                    var outcome = TryResolveFeatureStreamOutSr(new FeatureStreamOutSrRequest
                    { Job = job, Value = value, WorkingSrid = workingSrid, OutSrid = outSr })
                        ?? GPServerOutputReprojection.TryReprojectGeoJsonValue(value, workingSrid, outSr);
                    if (outcome.Reprojected && outcome.Value is { } reprojectedValue)
                    {
                        value = reprojectedValue;
                        resultSrid = outSr;
                    }
                    else if (outcome.CapabilityMessage is not null)
                    {
                        messages.Add(new GPJobMessage
                        {
                            Type = "esriJobMessageTypeWarning",
                            Description = outcome.CapabilityMessage
                        });
                    }
                }
                else if (envControls.OutSr is { } requestedSr && artifact.Kind != ArtifactKind.FeatureLayer)
                {
                    messages.Add(new GPJobMessage
                    {
                        Type = "esriJobMessageTypeWarning",
                        Description =
                            $"env:outSR={requestedSr} was ignored: output '{paramName}' is a " +
                            $"{artifact.Kind} and is not a reprojectable geometry."
                    });
                }

                // Normalize FeatureLayer ring winding to the right-hand rule at the egress point so
                // the non-reprojected (and identity-SRID) paths emit the same winding the
                // reprojected path already produces. Idempotent for already-normalized
                // values and a no-op for non-GeoJSON artifacts.
                if (artifact.Kind == ArtifactKind.FeatureLayer)
                {
                    value = GPServerOutputReprojection.NormalizeGeoJsonWinding(value) ?? value;
                }

                results.Add(new GPResultResponse
                {
                    ParamName = paramName,
                    DataType = dataType,
                    Value = TranslateOutputValue(new OutputValueFormat(
                        artifact.Kind,
                        value,
                        resultSrid,
                        job.Spec.Parameters.GetValueOrDefault(GeoprocessingProtocolMetadataKeys.GPServerFeatureSchema)))
                });
            }
        }

        var response = new GPExecuteResponse
        {
            Results = [.. results],
            Messages = messages.Count > 0 ? [.. messages] : null,
            JobStatus = "esriJobSucceeded"
        };

        return Results.Json(response, GPServerJsonContext.Default.GPExecuteResponse, contentType: "application/json");
    }

    private static async Task<IResult> HandleJobResult(HttpContext context, CancellationToken ct)
    {
        ct = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var serviceId = context.Request.RouteValues["serviceId"]?.ToString() ?? "";
        var taskName = context.Request.RouteValues["taskName"]?.ToString() ?? "";
        EnrichActivity("JobResult", serviceId, taskName);
        var jobId = context.Request.RouteValues["jobId"]?.ToString();
        var paramName = context.Request.RouteValues["paramName"]?.ToString();
        var logger = ResolveLogger(context);

        if (string.IsNullOrWhiteSpace(jobId))
        {
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateBadRequest(context, "Missing jobId."),
                "Missing jobId");
        }

        if (string.IsNullOrWhiteSpace(paramName))
        {
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateBadRequest(context, "Missing paramName."),
                "Missing paramName");
        }

        GPServerLog.JobResultRequested(logger, jobId, paramName);
        var formatError = ValidateJsonFormat(context);
        if (formatError != null)
        {
            return formatError;
        }

        var jobService = context.RequestServices.GetRequiredService<IGeoprocessingJobService>();

        try
        {
            var serviceValidation = await ValidateServiceAsync(context, serviceId, logger, ct);
            if (!serviceValidation.IsValid)
            {
                return serviceValidation.ErrorResult!;
            }

            // Validate route binding before accessing results.
            var job = await jobService.GetGPServerJobAsync(jobId, serviceId, taskName, context.User, ct);
            var bindingError = ValidateJobBinding(context, logger, job, serviceId, taskName);
            if (bindingError != null)
            {
                return bindingError;
            }

            var results = await InlineFeatureStreamsAsync(
                context, job, await jobService.GetGPServerJobResultsAsync(jobId, serviceId, taskName, context.User, ct))
                .ConfigureAwait(false);
            var artifact = ResolveArtifactByPublishedOutputName(job, results, paramName, out var publishedName);

            if (artifact == null)
            {
                return SetSpanErrorAndReturn(
                    StandardErrorHelpers.CreateNotFound(context,
                        $"Output parameter '{paramName}' not found in job results."),
                    $"Output parameter '{paramName}' not found");
            }

            var artifactIndex = 0;
            for (var index = 0; index < results.Artifacts.Count; index++)
            {
                if (ReferenceEquals(results.Artifacts[index], artifact))
                {
                    artifactIndex = index;
                    break;
                }
            }

            var value = ResolveArtifactValue(
                artifact, job.OperationId, artifactIndex, BaseUrlResolver.GetBaseUrl(context),
                context.RequestServices
                    .GetService<Honua.Core.Features.Geoprocessing.Abstractions.IGeoprocessingOutputObjectStore>());

            // Honor env:outSR on the async path: when the job was submitted with
            // env:outSR, apply the same reprojection the synchronous execute path
            // applies inline (BuildExecuteSuccessResponse). Without this the
            // async path accepted env:outSR at submitJob and then silently served an
            // unprojected geometry from results/{param}.
            var outSrError = TryApplyAsyncOutSr(context, job, artifact, ref value);
            if (outSrError is not null)
            {
                return outSrError;
            }

            // Normalize FeatureLayer ring winding to the right-hand rule at the egress point so the
            // non-reprojected (and identity-SRID) async paths match the reprojected path.
            if (artifact.Kind == ArtifactKind.FeatureLayer)
            {
                value = GPServerOutputReprojection.NormalizeGeoJsonWinding(value) ?? value;
            }

            var response = new GPResultResponse
            {
                ParamName = publishedName,
                DataType = publishedName == "Solve_Succeeded" && IsRoutingJob(job) ? "GPBoolean" : FormatDataType(artifact.Kind),
                Value = publishedName == "Solve_Succeeded" && IsRoutingJob(job) ? RoutingAsyncWebTools.BooleanResult(value)
                    : TranslateOutputValue(new OutputValueFormat(
                        artifact.Kind,
                        value,
                        ResolveResultSrid(job, artifact.Kind),
                        job.Spec.Parameters.GetValueOrDefault(GeoprocessingProtocolMetadataKeys.GPServerFeatureSchema)))
            };

            return Results.Json(response, GPServerJsonContext.Default.GPResultResponse,
                contentType: "application/json");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all: request-handling boundary for the job-result
            // endpoint; MapExceptionToResult logs and records telemetry for every
            // exception type before mapping to a GeoServices-format error response.
            return MapExceptionToResult(context, logger, "JobResult", ex);
        }
    }

    private static async Task<IResult> HandleCancelJob(HttpContext context, CancellationToken ct)
    {
        ct = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var serviceId = context.Request.RouteValues["serviceId"]?.ToString() ?? "";
        var taskName = context.Request.RouteValues["taskName"]?.ToString() ?? "";
        EnrichActivity("CancelJob", serviceId, taskName);
        var jobId = context.Request.RouteValues["jobId"]?.ToString();
        var logger = ResolveLogger(context);

        if (string.IsNullOrWhiteSpace(jobId))
        {
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateBadRequest(context, "Missing jobId."),
                "Missing jobId");
        }

        GPServerLog.JobCancelRequested(logger, jobId);
        var formatError = ValidateJsonFormat(context);
        if (formatError != null)
        {
            return formatError;
        }

        var jobService = context.RequestServices.GetRequiredService<IGeoprocessingJobService>();
        var terminalService = context.RequestServices.GetRequiredService<IGeoprocessingJobTerminalService>();

        try
        {
            var serviceValidation = await ValidateServiceAsync(context, serviceId, logger, ct);
            if (!serviceValidation.IsValid)
            {
                return serviceValidation.ErrorResult!;
            }

            // Validate route binding before attempting cancellation.
            var existing = await jobService.GetGPServerJobAsync(jobId, serviceId, taskName, context.User, ct);
            var bindingError = ValidateJobBinding(context, logger, existing, serviceId, taskName);
            if (bindingError != null)
            {
                return bindingError;
            }

            var cancellation = await terminalService.CancelGPServerAsync(
                jobId,
                serviceId,
                taskName,
                context.User,
                TimeSpan.FromSeconds(30),
                ct);
            if (cancellation.Outcome == GeoprocessingCancelOutcome.NotFound)
            {
                throw new GeoprocessingNotFoundException($"Job '{jobId}' not found.");
            }

            if (cancellation.Outcome == GeoprocessingCancelOutcome.AlreadyTerminal)
            {
                var status = cancellation.Job?.Status.ToString() ?? "terminal";
                return SetSpanErrorAndReturn(
                    StandardErrorHelpers.CreatePreconditionFailed(
                        context,
                        $"Job '{jobId}' is in terminal state '{status}' and cannot be cancelled."),
                    "Job is already terminal");
            }

            if (cancellation.Outcome == GeoprocessingCancelOutcome.Unsupported)
            {
                return SetSpanErrorAndReturn(
                    StandardErrorHelpers.CreatePreconditionFailed(
                        context,
                        $"Job '{jobId}' runs on a backend which does not support cancellation."),
                    "Cancellation is unsupported");
            }

            if (cancellation.Outcome == GeoprocessingCancelOutcome.Unconfirmed)
            {
                return SetSpanErrorAndReturn(
                    StandardErrorHelpers.CreatePreconditionFailed(
                        context,
                        $"Job '{jobId}' cancellation could not be confirmed after retries."),
                    "Cancellation could not be confirmed");
            }

            if (cancellation.Outcome == GeoprocessingCancelOutcome.Timeout)
            {
                return SetSpanErrorAndReturn(
                    StandardErrorHelpers.CreateRequestTimeout(context, $"Job '{jobId}' cancellation timed out."),
                    "Cancellation timed out");
            }

            if (cancellation.Outcome == GeoprocessingCancelOutcome.ClientDisconnected)
            {
                return context.RequestAborted.IsCancellationRequested
                    ? Results.StatusCode(499)
                    : SetSpanErrorAndReturn(
                        StandardErrorHelpers.CreateRequestTimeout(context, $"Job '{jobId}' cancellation timed out."),
                        "Cancellation timed out");
            }

            var job = cancellation.Job;

            var jobStatus = job != null
                ? FormatJobStatus(job.Status)
                : "esriJobCancelled";

            var response = new GPJobStatusResponse
            {
                JobId = jobId,
                JobStatus = jobStatus,
                Messages =
                [
                    new GPJobMessage
                    {
                        Type = "esriJobMessageTypeInformative",
                        Description = "Job cancellation requested."
                    }
                ]
            };

            return Results.Json(response, GPServerJsonContext.Default.GPJobStatusResponse,
                contentType: "application/json");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all: request-handling boundary for the cancel-job
            // endpoint; MapExceptionToResult logs and records telemetry for every
            // exception type before mapping to a GeoServices-format error response.
            return MapExceptionToResult(context, logger, "CancelJob", ex);
        }
    }

    // -----------------------------------------------------------------------
    // Shared helpers
    // -----------------------------------------------------------------------

    internal static Task<ServiceResourceValidationHelpers.ServiceValidationV2Result> ValidateServiceAsync(
        HttpContext context,
        string serviceId,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        return ServiceResourceValidationHelpers.ValidateServiceV2Async(
            resourceValidator,
            serviceId,
            ProtocolName,
            context,
            id => GPServerLog.ServiceNotFound(logger, id),
            requireServiceAccess: true,
            cancellationToken);
    }
}

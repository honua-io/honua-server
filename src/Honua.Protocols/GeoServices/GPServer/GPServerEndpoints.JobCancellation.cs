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
}

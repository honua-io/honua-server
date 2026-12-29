// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.GPServer.Models;

namespace Honua.Protocols.GeoServices.GPServer;

internal static partial class GPServerEndpoints
{
    private static async Task<IResult> HandleJobsList(HttpContext context, CancellationToken ct)
    {
        ct = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var serviceId = context.Request.RouteValues["serviceId"]?.ToString() ?? "";
        var taskName = context.Request.RouteValues["taskName"]?.ToString() ?? "";
        EnrichActivity("JobsList", serviceId, taskName);
        var logger = ResolveLogger(context);

        // A request to ".../jobs/" (trailing slash, empty {jobId}) is collapsed by
        // ASP.NET routing onto this listing route. A GSR client addressing a
        // specific job with an empty/missing id must receive an error, not the full
        // job listing, so treat the trailing-slash form as a missing job id rather
        // than a listing request.
        if (context.Request.Path.Value is { } requestPath && requestPath.EndsWith('/'))
        {
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateBadRequest(context, "Missing jobId."),
                "Missing jobId");
        }

        var formatError = ValidateJsonFormat(context);
        if (formatError != null)
        {
            return formatError;
        }

        if (!TryParseJobsListQuery(context, out var statuses, out var limit, out var cursor, out var queryError))
        {
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateBadRequest(context, queryError!),
                queryError!);
        }

        var jobService = context.RequestServices.GetRequiredService<IGeoprocessingJobService>();

        try
        {
            var serviceValidation = await ValidateServiceAsync(context, serviceId, logger, ct);
            if (!serviceValidation.IsValid)
            {
                return serviceValidation.ErrorResult!;
            }

            // Constrain the listing to jobs submitted through this service/task so the
            // shared service cannot surface another protocol's or task's jobs.
            var filter = new GeoprocessingJobListFilter
            {
                RequiredParameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [GeoprocessingProtocolMetadataKeys.GPServerServiceId] = serviceId,
                    [GeoprocessingProtocolMetadataKeys.GPServerTaskName] = taskName
                },
                Statuses = statuses,
                Cursor = cursor,
                Limit = limit
            };

            var page = await jobService.ListJobsAsync(filter, context.User, ct);
            var requiredProtocol = ResolveRequiredProtocol(context);

            var jobs = new List<GPJobListItem>(page.Items.Count);
            foreach (var job in page.Items)
            {
                if (!IsJobProtocolMatch(job, requiredProtocol))
                {
                    continue;
                }

                jobs.Add(new GPJobListItem
                {
                    JobId = job.OperationId,
                    JobStatus = FormatJobStatus(job.Status),
                    SubmissionTime = job.CreatedAt.ToUnixTimeMilliseconds(),
                    LastUpdatedTime = (job.CompletedAt ?? job.UpdatedAt).ToUnixTimeMilliseconds()
                });
            }

            GPServerLog.JobsListed(logger, serviceId, taskName, jobs.Count);

            var response = new GPJobsListResponse
            {
                Jobs = jobs,
                NextCursor = page.NextCursor
            };

            return Results.Json(response, GPServerJsonContext.Default.GPJobsListResponse,
                contentType: "application/json");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all: request-handling boundary for the jobs-list
            // endpoint; MapExceptionToResult logs and records telemetry for every
            // exception type before mapping to a GeoServices-format error response.
            return MapExceptionToResult(context, logger, "JobsList", ex);
        }
    }

    internal const int MaxJobsListLimit = 200;

    private static bool TryParseJobsListQuery(
        HttpContext context,
        out IReadOnlyList<ExecutionJobStatus> statuses,
        out int limit,
        out string? cursor,
        out string? error)
    {
        statuses = Array.Empty<ExecutionJobStatus>();
        limit = 50;
        cursor = null;
        error = null;

        var query = context.Request.Query;

        // GSR clients use `num` for page size; accept `limit` as an alias.
        var rawLimit = query["num"].FirstOrDefault() ?? query["limit"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(rawLimit))
        {
            if (!int.TryParse(rawLimit, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                || parsed <= 0
                || parsed > MaxJobsListLimit)
            {
                error = $"'num' must be an integer between 1 and {MaxJobsListLimit}.";
                return false;
            }

            limit = parsed;
        }

        cursor = query["cursor"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(cursor))
        {
            cursor = null;
        }

        var rawStatus = query["status"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(rawStatus))
        {
            if (ParseJobStatus(rawStatus) is not { } status)
            {
                error = $"'status' contains unsupported value '{rawStatus}'.";
                return false;
            }

            statuses = [status];
        }

        return true;
    }

    private static GPJobMessage[] BuildJobMessages(ExecutionJobRecord job)
    {
        var messages = new List<GPJobMessage>();
        if (job.CurrentPhase != null)
        {
            messages.Add(new GPJobMessage
            {
                Type = "esriJobMessageTypeInformative",
                Description = job.CurrentPhase
            });
        }

        foreach (var warning in job.Warnings)
        {
            messages.Add(new GPJobMessage
            {
                Type = "esriJobMessageTypeWarning",
                Description = warning
            });
        }

        if (job.ErrorMessage != null)
        {
            messages.Add(new GPJobMessage
            {
                Type = "esriJobMessageTypeError",
                Description = job.ErrorMessage
            });
        }

        return [.. messages];
    }

    private static async Task<IResult> HandleJobStatus(HttpContext context, CancellationToken ct)
    {
        ct = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var serviceId = context.Request.RouteValues["serviceId"]?.ToString() ?? "";
        var taskName = context.Request.RouteValues["taskName"]?.ToString() ?? "";
        EnrichActivity("JobStatus", serviceId, taskName);
        var jobId = context.Request.RouteValues["jobId"]?.ToString();
        var logger = ResolveLogger(context);

        if (string.IsNullOrWhiteSpace(jobId))
        {
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateBadRequest(context, "Missing jobId."),
                "Missing jobId");
        }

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

            var job = await jobService.GetGPServerJobAsync(jobId, serviceId, taskName, context.User, ct);

            var bindingError = ValidateJobBinding(context, logger, job, serviceId, taskName);
            if (bindingError != null)
            {
                return bindingError;
            }

            var jobStatus = FormatJobStatus(job.Status);
            GPServerLog.JobStatusPolled(logger, jobId, jobStatus);

            var messages = BuildJobMessages(job);

            // Include result references when job succeeded
            Dictionary<string, GPJobResultRef>? results = null;
            if (job.Status == ExecutionJobStatus.Succeeded)
            {
                results = new Dictionary<string, GPJobResultRef>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    var resultPackage = await jobService.GetGPServerJobResultsAsync(jobId, serviceId, taskName, context.User, ct);
                    foreach (var outputName in ResolvePublishedOutputParameterNames(job, resultPackage))
                    {
                        results[outputName] = new GPJobResultRef
                        {
                            ParamUrl = $"results/{Uri.EscapeDataString(outputName)}"
                        };
                    }
                }
                catch (GeoprocessingNotFoundException)
                {
                    // Result-package persistence is not yet universal across all
                    // execution backends. Preserve the GPServer shape with an empty
                    // results dictionary until a package becomes available.
                }
            }

            var response = new GPJobStatusResponse
            {
                JobId = jobId,
                JobStatus = jobStatus,
                Messages = [.. messages],
                Results = results
            };

            return Results.Json(response, GPServerJsonContext.Default.GPJobStatusResponse,
                contentType: "application/json");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all: request-handling boundary for the job-status
            // endpoint; MapExceptionToResult logs and records telemetry for every
            // exception type before mapping to a GeoServices-format error response.
            return MapExceptionToResult(context, logger, "JobStatus", ex);
        }
    }

    private static async Task<IResult> HandleJobMessages(HttpContext context, CancellationToken ct)
    {
        ct = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var serviceId = context.Request.RouteValues["serviceId"]?.ToString() ?? "";
        var taskName = context.Request.RouteValues["taskName"]?.ToString() ?? "";
        EnrichActivity("JobMessages", serviceId, taskName);
        var jobId = context.Request.RouteValues["jobId"]?.ToString();
        var logger = ResolveLogger(context);

        if (string.IsNullOrWhiteSpace(jobId))
        {
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateBadRequest(context, "Missing jobId."),
                "Missing jobId");
        }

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

            var job = await jobService.GetGPServerJobAsync(jobId, serviceId, taskName, context.User, ct);

            var bindingError = ValidateJobBinding(context, logger, job, serviceId, taskName);
            if (bindingError != null)
            {
                return bindingError;
            }

            var response = new GPJobMessagesResponse
            {
                Messages = [.. BuildJobMessages(job)]
            };

            return Results.Json(response, GPServerJsonContext.Default.GPJobMessagesResponse,
                contentType: "application/json");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return MapExceptionToResult(context, logger, "JobMessages", ex);
        }
    }

    internal static IResult? ValidateJobBinding(
        HttpContext context, ILogger logger, ExecutionJobRecord job,
        string serviceId, string taskName)
    {
        var storedService = job.Spec.Parameters.GetValueOrDefault(GeoprocessingProtocolMetadataKeys.GPServerServiceId);
        var storedTask = job.Spec.Parameters.GetValueOrDefault(GeoprocessingProtocolMetadataKeys.GPServerTaskName);

        // Jobs without GPServer binding metadata were not submitted through GPServer.
        // Reject them to prevent cross-protocol job access.
        if (storedService == null && storedTask == null)
        {
            GPServerLog.JobBindingMismatch(logger, job.OperationId, serviceId, taskName);
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateNotFound(context,
                    $"Job '{job.OperationId}' does not belong to task '{taskName}' on this service."),
                "Job binding mismatch");
        }

        if (string.Equals(storedService, serviceId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(storedTask, taskName, StringComparison.OrdinalIgnoreCase) &&
            IsJobProtocolMatch(job, ResolveRequiredProtocol(context)))
        {
            return null;
        }

        GPServerLog.JobBindingMismatch(logger, job.OperationId, serviceId, taskName);
        return SetSpanErrorAndReturn(
            StandardErrorHelpers.CreateNotFound(context,
                $"Job '{job.OperationId}' does not belong to task '{taskName}' on this service."),
            "Job binding mismatch");
    }

    private static bool IsJobProtocolMatch(ExecutionJobRecord job, string requiredProtocol)
    {
        var storedProtocol = job.Spec.Parameters.GetValueOrDefault("submittedVia");
        var effectiveProtocol = string.IsNullOrWhiteSpace(storedProtocol) ? ProtocolName : storedProtocol;
        if (string.Equals(effectiveProtocol, requiredProtocol, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Async routing web tools expose /NAServer/{taskName}/... as an alias over the same
        // durable GPServer job runtime; ValidateServiceAsync enforces the requested protocol gate.
        var storedTask = job.Spec.Parameters.GetValueOrDefault(GeoprocessingProtocolMetadataKeys.GPServerTaskName);
        return RoutingAsyncWebTools.IsTask(storedTask)
            && IsGeoServicesJobProtocol(effectiveProtocol)
            && IsGeoServicesJobProtocol(requiredProtocol);
    }

    private static bool IsGeoServicesJobProtocol(string protocol)
        => string.Equals(protocol, ProtocolName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(protocol, "NAServer", StringComparison.OrdinalIgnoreCase);
}

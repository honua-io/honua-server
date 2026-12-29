// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Geoprocessing;
using Honua.Infrastructure.Helpers;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Api.Processes.Models;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.Ogc.Api.Processes;

internal static partial class ProcessEndpoints
{
    private const string BasePath = "/ogc/processes";
    private const string Tag = "OGC API Processes";

    // Canonical process representing the Honua geoprocessing runtime. The
    // first process-migration evidence slice also projects selected catalog
    // process ids individually, but the canonical plan surface remains
    // available for multi-step DAG submission.
    internal const string CanonicalProcessId = "honua-geoprocessing";

    private static readonly OgcProcessSummary CanonicalProcessSummary = new()
    {
        Id = CanonicalProcessId,
        Title = "Honua Geoprocessing",
        Description = "Executes an analysis plan through the Honua canonical geoprocessing runtime.",
        Version = "1.0.0",
        JobControlOptions = ImmutableArray.Create("async-execute"),
        OutputTransmission = ImmutableArray.Create("value")
    };

    // V1 canonical process declares no value-typed outputs. `/jobs/{id}/results` returns
    // `200 OK` with an empty document-mode body (OGC API Processes Part 1 §7.11.1) until
    // result storage is populated; the empty `Outputs` map keeps the published
    // description in sync with that contract.
    private static readonly OgcProcessDescription CanonicalProcessDescription = new()
    {
        Id = CanonicalProcessId,
        Title = "Honua Geoprocessing",
        Description = "Executes an analysis plan through the Honua canonical geoprocessing runtime. " +
                      "Accepts a plan specification with steps, inputs, and output expectations. " +
                      "Job status is available on the job endpoint; successful jobs return a " +
                      "document-mode results body (empty until the canonical process declares " +
                      "value-typed outputs).",
        Version = "1.0.0",
        JobControlOptions = ImmutableArray.Create("async-execute"),
        OutputTransmission = ImmutableArray.Create("value"),
        Inputs = ImmutableDictionary.CreateRange(new[]
        {
            KeyValuePair.Create("plan", new OgcProcessIoDescription
            {
                Title = "Analysis Plan",
                Description = "JSON-encoded analysis plan with steps, inputs, and output expectations.",
                Schema = new OgcProcessIoSchema { Type = "object", ContentMediaType = "application/json" }
            })
        }),
        Outputs = ImmutableDictionary<string, OgcProcessIoDescription>.Empty
    };

    public static void MapOgcProcessesProcessEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet($"{BasePath}/processes", GetProcessList)
            .WithTags(Tag)
            .WithName("OgcProcessesList")
            .WithSummary("List available processes")
            .Produces<OgcProcessList>()
            .Produces<OgcProcessError>(StatusCodes.Status400BadRequest)
            .ExcludeFromDescription();

        endpoints.MapGet($"{BasePath}/processes/{{processId}}", GetProcessDescription)
            .WithTags(Tag)
            .WithName("OgcProcessDescription")
            .WithSummary("Get process description")
            .Produces<OgcProcessDescription>()
            .Produces<OgcProcessError>(StatusCodes.Status404NotFound)
            .ExcludeFromDescription();

        endpoints.MapOgcProcessesAgentNoteEndpoints();

        // HANDLER-AUTHORIZED: the handler calls
        // IGeoprocessingJobService.EnsureCallerAuthorizedAsync for Process+Execute
        // before reading the body so unauthenticated callers get 401 ahead of
        // 400. Marked AllowAnonymous so the audit architecture guard records
        // the explicit decision.
        endpoints.MapPost($"{BasePath}/processes/{{processId}}/execution", ExecuteProcess)
            .WithTags(Tag)
            .WithName("OgcProcessExecute")
            .WithSummary("Execute a process")
            .Accepts<OgcExecuteRequest>(MediaTypes.Json)
            .Produces<OgcResultsDocument>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status200OK, contentType: MediaTypes.GeoJson)
            .Produces<OgcStatusInfo>(StatusCodes.Status201Created)
            .Produces<OgcProcessError>(StatusCodes.Status400BadRequest)
            .Produces<OgcProcessError>(StatusCodes.Status401Unauthorized)
            .Produces<OgcProcessError>(StatusCodes.Status403Forbidden)
            .Produces<OgcProcessError>(StatusCodes.Status404NotFound)
            .Produces<OgcProcessError>(StatusCodes.Status409Conflict)
            .Produces<OgcProcessError>(StatusCodes.Status410Gone)
            .Produces<OgcProcessError>(StatusCodes.Status413PayloadTooLarge)
            .Produces<OgcProcessError>(StatusCodes.Status408RequestTimeout)
            .Produces(StatusCodes.Status499ClientClosedRequest)
            .Produces<OgcProcessError>(StatusCodes.Status500InternalServerError)
            .Produces<OgcProcessError>(StatusCodes.Status501NotImplemented)
            .Produces<OgcProcessError>(StatusCodes.Status503ServiceUnavailable)
            .ExcludeFromDescription()
            .AllowAnonymous();
    }

    internal static IResult GetProcessList(
        HttpContext context,
        ILogger<OgcProcessesEndpointsLog> logger,
        IOgcProcessesCatalog processCatalog)
    {
        EnrichActivity("GetProcessList");
        OgcProcessesLog.ProcessListRequested(logger);

        if (!TryParseProcessListLimit(context.Request, out var limit))
        {
            return OgcProcessesResults.Error(
                StatusCodes.Status400BadRequest,
                "Invalid limit",
                "The 'limit' parameter must be a positive integer.");
        }

        if (!TryParseProcessListOffset(context.Request, out var offset))
        {
            return OgcProcessesResults.Error(
                StatusCodes.Status400BadRequest,
                "Invalid offset",
                "The 'offset' parameter must be a non-negative integer.");
        }

        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        var summary = CanonicalProcessSummary with
        {
            Links = ImmutableArray.Create(
                Link.Create(
                    $"{baseUrl}{BasePath}/processes/{CanonicalProcessId}",
                    RelationTypes.Self,
                    MediaTypes.Json,
                    "Process description"))
        };

        var allProcesses = ImmutableArray.CreateBuilder<OgcProcessSummary>();
        allProcesses.Add(summary);
        foreach (var definition in processCatalog.ListProcesses()
                     .Where(IsPublishedOgcProcess)
                     .OrderBy(process => process.ProcessId, StringComparer.Ordinal))
        {
            allProcesses.Add(ToOgcProcessSummary(definition, baseUrl));
        }

        var pageStart = Math.Min(offset, allProcesses.Count);
        var available = allProcesses.Count - pageStart;
        var pageSize = limit.HasValue ? Math.Min(limit.Value, available) : available;
        var page = allProcesses
            .Skip(pageStart)
            .Take(pageSize)
            .ToImmutableArray();

        var processListUrl = $"{baseUrl}{BasePath}/processes";
        var selfUrl = BuildProcessListUrl(processListUrl, limit, offset);
        var links = ImmutableArray.CreateBuilder<Link>();
        links.Add(
            Link.Create(
                selfUrl,
                RelationTypes.Self,
                MediaTypes.Json,
                "This document"));

        var nextOffset = pageStart + pageSize;
        if (limit.HasValue && nextOffset < allProcesses.Count)
        {
            links.Add(
                Link.Create(
                    BuildProcessListUrl(processListUrl, limit, nextOffset),
                    RelationTypes.Next,
                    MediaTypes.Json,
                    "Next page"));
        }

        if (offset > 0)
        {
            var prevOffset = limit.HasValue ? Math.Max(0, offset - limit.Value) : 0;
            links.Add(
                Link.Create(
                    BuildProcessListUrl(processListUrl, limit, prevOffset),
                    RelationTypes.Prev,
                    MediaTypes.Json,
                    "Previous page"));
        }

        var processList = new OgcProcessList
        {
            Processes = page,
            Links = links.ToImmutable()
        };

        return Results.Json(processList, OgcProcessesJsonContext.Default.OgcProcessList, MediaTypes.Json);
    }

    private const int MaxIdempotencyKeyLength = 512;

    private static bool TryResolveIdempotencyKey(HttpContext context, out string? idempotencyKey, out string? error)
    {
        idempotencyKey = null;
        error = null;

        if (!context.Request.Headers.TryGetValue("Idempotency-Key", out var values) || values.Count == 0)
        {
            return true;
        }

        var raw = values[0];
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Idempotency-Key header must not be empty.";
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length > MaxIdempotencyKeyLength)
        {
            error = $"Idempotency-Key header must be at most {MaxIdempotencyKeyLength} characters.";
            return false;
        }

        idempotencyKey = trimmed;
        return true;
    }

    private static bool TryParseProcessListLimit(HttpRequest request, out int? limit)
    {
        limit = null;
        if (!request.Query.TryGetValue("limit", out var values))
        {
            return true;
        }

        if (values.Count != 1 ||
            !int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ||
            parsed <= 0)
        {
            return false;
        }

        limit = parsed;
        return true;
    }

    private static bool TryParseProcessListOffset(HttpRequest request, out int offset)
    {
        offset = 0;
        if (!request.Query.TryGetValue("offset", out var values))
        {
            return true;
        }

        return values.Count == 1
            && int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out offset);
    }

    private static string BuildProcessListUrl(string processListUrl, int? limit, int offset)
    {
        if (!limit.HasValue)
        {
            return offset == 0
                ? processListUrl
                : $"{processListUrl}?offset={offset.ToString(CultureInfo.InvariantCulture)}";
        }

        var url = $"{processListUrl}?limit={limit.Value.ToString(CultureInfo.InvariantCulture)}";
        return offset == 0
            ? url
            : $"{url}&offset={offset.ToString(CultureInfo.InvariantCulture)}";
    }

    private static IResult GetProcessDescription(
        string processId,
        HttpContext context,
        ILogger<OgcProcessesEndpointsLog> logger,
        IOgcProcessesCatalog processCatalog)
    {
        EnrichActivity("GetProcess");
        OgcProcessesLog.ProcessDescriptionRequested(logger, processId);

        if (string.Equals(processId, CanonicalProcessId, StringComparison.OrdinalIgnoreCase))
        {
            var canonicalBaseUrl = BaseUrlResolver.GetBaseUrl(context);
            var description = CanonicalProcessDescription with
            {
                Links = ImmutableArray.Create(
                    Link.Create($"{canonicalBaseUrl}{BasePath}/processes/{CanonicalProcessId}", RelationTypes.Self, MediaTypes.Json, "This document"),
                    Link.Create($"{canonicalBaseUrl}{BasePath}/processes/{CanonicalProcessId}/execution", "http://www.opengis.net/def/rel/ogc/1.0/execute", MediaTypes.Json, "Execute process"))
            };

            return Results.Json(description, OgcProcessesJsonContext.Default.OgcProcessDescription, MediaTypes.Json);
        }

        var definition = processCatalog.GetProcess(processId);
        if (definition == null || !IsPublishedOgcProcess(definition))
        {
            OgcProcessesLog.ProcessNotFound(logger, processId);
            return OgcProcessesResults.NoSuchProcess(processId);
        }

        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        if (OgcProcessesCiteEchoFixture.IsDefinition(definition))
        {
            return Results.Json(
                OgcProcessesCiteEchoFixture.CreateDescription(baseUrl),
                OgcProcessesJsonContext.Default.OgcProcessDescription,
                MediaTypes.Json);
        }

        return Results.Json(
            ToOgcProcessDescription(definition, baseUrl),
            OgcProcessesJsonContext.Default.OgcProcessDescription,
            MediaTypes.Json);
    }

    private static async Task<IResult> ExecuteProcess(
        string processId,
        HttpContext context,
        ILogger<OgcProcessesEndpointsLog> logger,
        IGeoprocessingJobService jobService,
        IGeoprocessingJobTerminalService terminalService,
        IOgcProcessesCatalog processCatalog,
        IHttpClientFactory httpClientFactory)
    {
        EnrichActivity("ExecuteProcess");
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);

        // OGC API Processes Part 1 defines respond-async. Omission selects
        // synchronous execution when the catalog says the process supports it.
        var preferAsync = HasPreference(context.Request.Headers["Prefer"], "respond-async");

        try
        {
            await jobService.EnsureCallerAuthorizedAsync(
                context.User,
                OperatorResourceType.Process,
                OperatorOperation.Execute,
                cancellationToken).ConfigureAwait(false);

            var definition = string.Equals(processId, CanonicalProcessId, StringComparison.OrdinalIgnoreCase)
                ? null
                : processCatalog.GetProcess(processId);
            if (definition != null && !IsPublishedOgcProcess(definition))
            {
                definition = null;
            }

            if (!string.Equals(processId, CanonicalProcessId, StringComparison.OrdinalIgnoreCase)
                && definition == null)
            {
                OgcProcessesLog.ProcessNotFound(logger, processId);
                return OgcProcessesResults.NoSuchProcess(processId);
            }

            // The canonical process accepts arbitrary multi-step plans whose inner
            // processes may be async-only. Keep that plan surface asynchronous;
            // synchronous execution is safe only for a concrete catalog definition
            // that explicitly advertises the capability.
            var supportsSync = definition != null
                && (definition.SupportedExecutionModes & ProcessExecutionModes.Sync) != 0;
            var executeSynchronously = supportsSync && !preferAsync;

            OgcExecuteRequest? request;
            try
            {
                var bodyRead = await RequestBodySizeGuard.ReadUtf8TextAsync(
                    context,
                    RequestBodySizeGuard.ResolveMaxBodyBytes(context),
                    cancellationToken)
                    .ConfigureAwait(false);
                if (bodyRead.TooLarge)
                {
                    return bodyRead.ErrorResult!;
                }

                request = JsonSerializer.Deserialize(
                    bodyRead.Body ?? string.Empty,
                    OgcProcessesJsonContext.Default.OgcExecuteRequest);
            }
            catch (JsonException)
            {
                OgcProcessesLog.ExecutionRequestInvalid(logger, processId);
                return OgcProcessesResults.Error(
                    StatusCodes.Status400BadRequest,
                    "Invalid execution request",
                    "Request body must be valid JSON.");
            }

            if (request == null)
            {
                OgcProcessesLog.ExecutionRequestInvalid(logger, processId);
                return OgcProcessesResults.Error(
                    StatusCodes.Status400BadRequest,
                    "Invalid execution request",
                    "Request body is required.");
            }

            var rawResponse = string.Equals(request.Response, "raw", StringComparison.OrdinalIgnoreCase);
            if (request.Response != null
                && !string.Equals(request.Response, "document", StringComparison.OrdinalIgnoreCase)
                && !rawResponse)
            {
                OgcProcessesLog.UnsupportedResponseMode(logger, processId, request.Response);
                return OgcProcessesResults.Error(
                    StatusCodes.Status501NotImplemented,
                    "Unsupported response mode",
                    $"Response mode '{request.Response}' is not supported.");
            }

            if (definition != null
                && OgcProcessesCiteEchoFixture.IsDefinition(definition)
                && !OgcProcessesCiteEchoFixture.TryValidateInputs(request.Inputs, out var inputError))
            {
                OgcProcessesLog.PlanStructureInvalid(
                    logger,
                    processId,
                    inputError ?? "Unknown CITE echo input validation error.");
                return OgcProcessesResults.Error(
                    StatusCodes.Status400BadRequest,
                    "Invalid process input",
                    inputError ?? "The CITE echo process input is invalid.");
            }

            if (definition == null && request.Outputs is { Count: > 0 })
            {
                return OgcProcessesResults.Error(
                    StatusCodes.Status400BadRequest,
                    "Invalid output selection",
                    $"Process '{processId}' does not support explicit output selection.");
            }

            if (definition == null && rawResponse)
            {
                return OgcProcessesResults.Error(
                    StatusCodes.Status400BadRequest,
                    "Invalid response mode",
                    "The canonical plan process has no declared value outputs and requires document mode. Use a catalog process for raw results.");
            }

            AnalysisPlan? referenceAuthorizationPlan = null;
            if (definition != null && !OgcProcessesCiteEchoFixture.IsDefinition(definition))
            {
                var normalized = await NormalizeInputReferencesAsync(
                    request,
                    definition,
                    httpClientFactory,
                    context.RequestServices.GetService<IOptions<GeoprocessingExecutorOptions>>()?.Value.MaxArtifactBytes
                        ?? 50L * 1024L * 1024L,
                    async authorizationPlan =>
                    {
                        var boundPlan = await GeoprocessingRasterSourceResolution.BindLayerIdsAsync(
                            authorizationPlan,
                            processCatalog,
                            context.RequestServices.GetService<IGeoprocessingRasterSourceResolver>(),
                            cancellationToken).ConfigureAwait(false);
                        return await jobService.EnsurePlanExecutionTierAuthorizedAsync(
                            boundPlan, context.User, cancellationToken).ConfigureAwait(false);
                    },
                    cancellationToken).ConfigureAwait(false);
                if (normalized.Request == null)
                {
                    return OgcProcessesResults.Error(
                        StatusCodes.Status400BadRequest,
                        "Invalid process input",
                        normalized.Error ?? "A referenced input could not be resolved.");
                }

                request = normalized.Request;
                referenceAuthorizationPlan = normalized.AuthorizedPlan;
            }

            var geometryService = context.RequestServices.GetRequiredService<IGeometryService>();
            if (!TryBuildAnalysisPlan(
                    processId,
                    request,
                    definition,
                    geometryService,
                    out var analysisPlan,
                    out var parseError))
            {
                OgcProcessesLog.PlanStructureInvalid(logger, processId, parseError ?? "Unknown plan parsing error.");
                return OgcProcessesResults.Error(
                    StatusCodes.Status400BadRequest,
                    "Invalid analysis plan",
                    parseError ?? "The analysis plan payload is invalid.");
            }

            if (referenceAuthorizationPlan != null)
            {
                analysisPlan = PreserveReferenceAuthorization(analysisPlan!, referenceAuthorizationPlan);
            }

            OgcProcessesLog.ExecutionRequested(logger, processId, !executeSynchronously);

            var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["submittedVia"] = "OGC-API-Processes",
                ["protocolProcessId"] = processId
            };
            if (definition != null)
            {
                metadata[OgcProcessesExecutionMetadata.ResponseMode] = rawResponse ? "raw" : "document";
            }
            if (definition != null)
            {
                if (OgcProcessesCiteEchoFixture.IsDefinition(definition))
                {
                    if (!OgcProcessesCiteEchoFixture.TryAddOutputBindings(
                            metadata,
                            request.Inputs,
                            request.Outputs,
                            out var outputError))
                    {
                        return OgcProcessesResults.Error(
                            StatusCodes.Status400BadRequest,
                            "Invalid output selection",
                            outputError ?? "The requested output selection is invalid.");
                    }
                }
                else
                {
                    if (!TryAddOutputBindings(
                            metadata,
                            definition,
                            request.Outputs,
                            out var outputError))
                    {
                        return OgcProcessesResults.Error(
                            StatusCodes.Status400BadRequest,
                            "Invalid output selection",
                            outputError ?? "The requested output selection is invalid.");
                    }
                }
            }

            if (!TryResolveIdempotencyKey(context, out var idempotencyKey, out var idempotencyKeyError))
            {
                return OgcProcessesResults.Error(
                    StatusCodes.Status400BadRequest,
                    "Invalid Idempotency-Key header",
                    idempotencyKeyError!);
            }

            if (definition != null && idempotencyKey != null)
            {
                analysisPlan = analysisPlan! with { PlanId = ProtocolPlanId.Create(OgcPlanIdPrefix(definition), idempotencyKey) };
            }

            var submissionCatalog = definition != null
                && OgcProcessesCiteEchoFixture.IsDefinition(definition)
                    ? processCatalog
                    : processCatalog.CanonicalCatalog;
            var jobRecord = await jobService
                .SubmitProtocolJobAsync(
                    analysisPlan!,
                    idempotencyKey,
                    context.User,
                    submissionCatalog,
                    metadata,
                    cancellationToken)
                .ConfigureAwait(false);

            OgcProcessesLog.JobCreated(logger, jobRecord.OperationId, processId);

            if (executeSynchronously)
            {
                var terminal = await terminalService.WaitForResultAsync(
                    jobRecord.OperationId,
                    context.User,
                    TimeSpan.FromSeconds(30),
                    cancellationToken).ConfigureAwait(false);
                if (terminal.Outcome is GeoprocessingTerminalResultOutcome.Timeout
                    or GeoprocessingTerminalResultOutcome.ClientDisconnected)
                {
                    terminalService.DispatchOrphanedCancellation(
                        jobRecord.OperationId,
                        context.User,
                        TimeSpan.FromSeconds(10));
                }

                return terminal.Outcome switch
                {
                    GeoprocessingTerminalResultOutcome.Succeeded => rawResponse
                        ? await JobEndpoints.BuildRawResultsResponseAsync(
                                terminal.Job ?? jobRecord, context, terminal.ResultPackage!)
                            .ConfigureAwait(false)
                        : await JobEndpoints.BuildSyncDocumentResultsResponseAsync(
                                terminal.Job ?? jobRecord, context, terminal.ResultPackage!)
                            .ConfigureAwait(false),
                    GeoprocessingTerminalResultOutcome.Failed => JobEndpoints.BuildJobFailedResult(
                        jobRecord.OperationId,
                        terminal.Job?.ErrorMessage),
                    GeoprocessingTerminalResultOutcome.Cancelled => JobEndpoints.BuildJobDismissedResult(
                        jobRecord.OperationId),
                    GeoprocessingTerminalResultOutcome.NotFound => OgcProcessesResults.NoSuchJob(jobRecord.OperationId),
                    GeoprocessingTerminalResultOutcome.Timeout => OgcProcessesResults.Error(
                        StatusCodes.Status408RequestTimeout,
                        "Process execution timed out",
                        "Synchronous execution did not complete within the bounded wait window. Use respond-async for long-running execution."),
                    GeoprocessingTerminalResultOutcome.ClientDisconnected => context.RequestAborted.IsCancellationRequested
                        ? Results.StatusCode(499)
                        : OgcProcessesResults.Error(
                            StatusCodes.Status408RequestTimeout,
                            "Process execution timed out",
                            "Synchronous execution exceeded the configured request timeout."),
                    _ => throw new InvalidOperationException($"Unexpected terminal result outcome '{terminal.Outcome}'.")
                };
            }

            var baseUrl = BaseUrlResolver.GetBaseUrl(context);
            var statusInfo = OgcProcessesConversionHelpers.ToOgcStatusInfo(jobRecord, processId, baseUrl);

            context.Response.Headers.Location = $"{baseUrl}{BasePath}/jobs/{jobRecord.OperationId}";

            // Acknowledge only a client preference that was actually honored.
            if (preferAsync)
            {
                context.Response.Headers["Preference-Applied"] = "respond-async";
            }

            return Results.Json(
                statusInfo,
                OgcProcessesJsonContext.Default.OgcStatusInfo,
                MediaTypes.Json,
                StatusCodes.Status201Created);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (GeoprocessingAuthorizationException authEx)
        {
            // Log the operation the denied check actually evaluated (e.g.
            // ExecuteMutatingProcess) so a mutating-tier 403 is distinguishable from a
            // baseline Execute denial rather than always reading as Execute.
            OgcProcessesLog.AuthorizationDenied(
                logger,
                (authEx.ResourceType ?? OperatorResourceType.Process).ToString(),
                (authEx.Operation ?? OperatorOperation.Execute).ToString());
            return FormatOgcAuthError(authEx.RequiresAuthentication);
        }
        catch (GeoprocessingApprovalRequiredException approvalEx)
        {
            OgcProcessesLog.ExecutionRejectedApprovalRequired(logger, approvalEx.PolicyRef);
            return FormatOgcApprovalError(approvalEx.PolicyRef, approvalEx.Message);
        }
        catch (GeoprocessingValidationException validationEx)
        {
            OgcProcessesLog.PlanStructureInvalid(logger, processId, validationEx.Message);
            return OgcProcessesResults.Error(
                StatusCodes.Status400BadRequest,
                "Invalid analysis plan",
                validationEx.Message);
        }
        catch (GeoprocessingStoreUnavailableException storeEx)
        {
            OgcProcessesLog.JobStoreUnavailable(logger);
            return OgcProcessesResults.StoreUnavailable(storeEx);
        }
        catch (GeoprocessingAdmissionException admissionEx)
        {
            context.Response.Headers["Retry-After"] =
                admissionEx.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            OgcProcessesLog.ExecutionRejectedByAdmission(
                logger,
                admissionEx.Outcome.ToString(),
                admissionEx.DenyingDimension.ToString(),
                admissionEx.PolicyRef);
            var isThrottled = admissionEx.Outcome == ExecutionAdmissionOutcome.Throttled;
            return OgcProcessesResults.Error(
                isThrottled ? StatusCodes.Status429TooManyRequests : StatusCodes.Status503ServiceUnavailable,
                isThrottled ? "Too many requests" : "Service unavailable",
                admissionEx.Message);
        }
        catch (GeoprocessingIdempotencyConflictException conflictEx)
        {
            return OgcProcessesResults.Error(
                StatusCodes.Status409Conflict,
                "Conflict",
                conflictEx.Message);
        }
        // Intentionally generic: this is the top-level process-execution endpoint
        // boundary; any unanticipated failure must map to a generic 500 rather than
        // crash the request or leak internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OgcProcessesResults.RecordException(ex);
            return OgcProcessesResults.Error(
                StatusCodes.Status500InternalServerError,
                "Internal server error",
                "An error occurred while executing the process.");
        }
    }


    private static void EnrichActivity(string operation)
    {
        var activity = Activity.Current;
        if (activity == null)
        {
            return;
        }

        activity.SetTag(HonuaTelemetry.Tags.Protocol, "OGC-API-Processes");
        activity.SetTag(HonuaTelemetry.Tags.Operation, operation);
    }
}

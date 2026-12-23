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
    private const string RouteBase = "/rest/services/{serviceId}/GPServer";
    private const string ProtocolName = "GPServer";
    private static readonly string[] SpatialReferenceParameterKeys = ["toSrid", "targetSrid", "outSr", "srid"];
    private static readonly HashSet<string> FormContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/x-www-form-urlencoded",
        "multipart/form-data"
    };

    public static IEndpointRouteBuilder MapGPServerEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGPServerSoapEndpoints();

        // Service info
        endpoints.MapGet(RouteBase,
                static (HttpContext context, CancellationToken ct) => HandleServiceInfo(context, ct))
            .WithDisplayName("GPServer Service Info")
            .WithName("GPServerServiceInfo")
            .WithSummary("Get GPServer service metadata")
            .WithDescription("Returns metadata about the GPServer service including available tasks")
            .WithTags("GPServer");

        // PUBLIC by design: GeoServices REST POST mirror of the GET
        // service-info read; returns the same metadata as the GET form. Marked
        // AllowAnonymous so the audit architecture guard records the
        // intentional decision.
        endpoints.MapPost(RouteBase,
                static (HttpContext context, CancellationToken ct) => HandleServiceInfo(context, ct))
            .WithDisplayName("GPServer Service Info (POST)")
            .WithName("GPServerServiceInfoPost")
            .WithSummary("Get GPServer service metadata")
            .WithDescription("Returns metadata about the GPServer service including available tasks")
            .WithTags("GPServer")
            .WithMetadata(HandlerAuthorizedEndpointMetadata.Instance)
            .AllowAnonymous();

        // Task info
        endpoints.MapGet($"{RouteBase}/{{taskName}}",
                static (HttpContext context, CancellationToken ct) => HandleTaskInfo(context, ct))
            .WithDisplayName("GPServer Task Info")
            .WithName("GPServerTaskInfo")
            .WithSummary("Get GP task metadata")
            .WithDescription("Returns metadata about a specific GP task including parameters")
            .WithTags("GPServer");

        // PUBLIC by design: GeoServices REST POST mirror of the GET
        // task-info read; returns the same metadata as the GET form. Marked
        // AllowAnonymous so the audit architecture guard records the
        // intentional decision.
        endpoints.MapPost($"{RouteBase}/{{taskName}}",
                static (HttpContext context, CancellationToken ct) => HandleTaskInfo(context, ct))
            .WithDisplayName("GPServer Task Info (POST)")
            .WithName("GPServerTaskInfoPost")
            .WithSummary("Get GP task metadata")
            .WithDescription("Returns metadata about a specific GP task including parameters")
            .WithTags("GPServer")
            .WithMetadata(HandlerAuthorizedEndpointMetadata.Instance)
            .AllowAnonymous();

        // Async submit job (POST + GET per GeoServices GP contract)
        // HANDLER-AUTHORIZED: the handler calls
        // IGeoprocessingJobService.EnsureCallerAuthorizedAsync before reading the
        // request body, so 401/403 are returned ahead of 400 for unauth
        // callers. Marked AllowAnonymous to record the explicit decision.
        endpoints.MapPost($"{RouteBase}/{{taskName}}/submitJob",
                static (HttpContext context, CancellationToken ct) => HandleSubmitJob(context, ct))
            .WithDisplayName("GPServer Submit Job")
            .WithName("GPServerSubmitJob")
            .WithSummary("Submit an asynchronous GP job")
            .WithDescription("Queues a GP task for background processing and returns a job ID")
            .WithTags("GPServer")
            .WithMetadata(HandlerAuthorizedEndpointMetadata.Instance)
            .AllowAnonymous();

        endpoints.MapGet($"{RouteBase}/{{taskName}}/submitJob",
                static (HttpContext context, CancellationToken ct) => HandleSubmitJob(context, ct))
            .WithDisplayName("GPServer Submit Job (GET)")
            .WithName("GPServerSubmitJobGet")
            .WithSummary("Submit an asynchronous GP job using GET")
            .WithDescription("Queues a GP task for background processing and returns a job ID")
            .WithMetadata(new HeadRequestRejectedEndpointMetadata([HttpMethods.Get, HttpMethods.Post]))
            .WithTags("GPServer");

        // Synchronous execute (POST + GET). Sync-eligible tasks
        // (GPServerExecutionPolicy.SyncEligibleProcessIds) run inline and return
        // the result envelope on the same request; async-only tasks get a 400 with
        // a capability message pointing at submitJob. HANDLER-AUTHORIZED: the
        // handler calls IGeoprocessingJobService.EnsureCallerAuthorizedAsync before
        // reading the body, mirroring the submitJob pattern, so 401/403 are
        // returned ahead of 400 for unauth callers. Marked AllowAnonymous so the
        // audit guard records the explicit decision.
        endpoints.MapPost($"{RouteBase}/{{taskName}}/execute",
                static (HttpContext context, CancellationToken ct) => HandleExecute(context, ct))
            .WithDisplayName("GPServer Execute")
            .WithName("GPServerExecute")
            .WithSummary("Execute a synchronous GP task")
            .WithDescription("Runs a sync-eligible GP task inline and returns its result envelope")
            .WithTags("GPServer")
            .WithMetadata(HandlerAuthorizedEndpointMetadata.Instance)
            .AllowAnonymous();

        endpoints.MapGet($"{RouteBase}/{{taskName}}/execute",
                static (HttpContext context, CancellationToken ct) => HandleExecute(context, ct))
            .WithDisplayName("GPServer Execute (GET)")
            .WithName("GPServerExecuteGet")
            .WithSummary("Execute a synchronous GP task using GET")
            .WithDescription("Runs a sync-eligible GP task inline and returns its result envelope")
            .WithMetadata(new HeadRequestRejectedEndpointMetadata([HttpMethods.Get, HttpMethods.Post]))
            .WithTags("GPServer");

        // Jobs listing / history for a task (submitted/running/completed/failed),
        // newest first, with opaque cursor paging. HANDLER-AUTHORIZED:
        // ListJobsAsync enforces Job/Read authorization and per-job ownership in the
        // shared service before any job is surfaced. Marked AllowAnonymous so the
        // audit guard records the explicit decision.
        endpoints.MapGet($"{RouteBase}/{{taskName}}/jobs",
                static (HttpContext context, CancellationToken ct) => HandleJobsList(context, ct))
            .WithDisplayName("GPServer Jobs List")
            .WithName("GPServerJobsList")
            .WithSummary("List GP jobs for a task")
            .WithDescription("Returns submitted, running, completed, and failed jobs for a task with paging")
            .WithTags("GPServer")
            .AllowAnonymous();

        // Job status
        endpoints.MapGet($"{RouteBase}/{{taskName}}/jobs/{{jobId}}",
                static (HttpContext context, CancellationToken ct) => HandleJobStatus(context, ct))
            .WithDisplayName("GPServer Job Status")
            .WithName("GPServerJobStatus")
            .WithSummary("Get the status of a GP job")
            .WithDescription("Returns the current status and progress of a GP job")
            .WithTags("GPServer");

        endpoints.MapGet($"{RouteBase}/{{taskName}}/jobs/{{jobId}}/messages",
                static (HttpContext context, CancellationToken ct) => HandleJobMessages(context, ct))
            .WithDisplayName("GPServer Job Messages")
            .WithName("GPServerJobMessages")
            .WithSummary("Get the diagnostic messages of a GP job")
            .WithDescription("Returns the messages array for an asynchronous GP job")
            .WithTags("GPServer");

        // Per-output result
        endpoints.MapGet($"{RouteBase}/{{taskName}}/jobs/{{jobId}}/results/{{paramName}}",
                static (HttpContext context, CancellationToken ct) => HandleJobResult(context, ct))
            .WithDisplayName("GPServer Job Result")
            .WithName("GPServerJobResult")
            .WithSummary("Get a specific output result from a completed GP job")
            .WithDescription("Returns the value of a named output parameter from a completed job")
            .WithTags("GPServer");

        // Cancel job (GET per GSR convention + POST for modern clients)
        endpoints.MapGet($"{RouteBase}/{{taskName}}/jobs/{{jobId}}/cancel",
                static (HttpContext context, CancellationToken ct) => HandleCancelJob(context, ct))
            .WithDisplayName("GPServer Cancel Job")
            .WithName("GPServerCancelJob")
            .WithSummary("Cancel a GP job")
            .WithDescription("Cancels an in-flight GP job")
            .WithMetadata(new HeadRequestRejectedEndpointMetadata([HttpMethods.Get, HttpMethods.Post]))
            .WithTags("GPServer");

        // HANDLER-AUTHORIZED: GetJobAsync/CancelJobAsync resolve
        // ownership against HttpContext.User; unauthenticated callers receive
        // GeoprocessingAuthorizationException → 401. Marked AllowAnonymous so
        // the audit guard records the intentional decision.
        endpoints.MapPost($"{RouteBase}/{{taskName}}/jobs/{{jobId}}/cancel",
                static (HttpContext context, CancellationToken ct) => HandleCancelJob(context, ct))
            .WithDisplayName("GPServer Cancel Job (POST)")
            .WithName("GPServerCancelJobPost")
            .WithSummary("Cancel a GP job")
            .WithDescription("Cancels an in-flight GP job")
            .WithTags("GPServer")
            .WithMetadata(HandlerAuthorizedEndpointMetadata.Instance)
            .AllowAnonymous();

        return endpoints;
    }

    // -----------------------------------------------------------------------
    // Handlers
    // -----------------------------------------------------------------------

    private static async Task<IResult> HandleServiceInfo(HttpContext context, CancellationToken ct)
    {
        ct = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var serviceId = context.Request.RouteValues["serviceId"]?.ToString() ?? "";
        EnrichActivity("ServiceInfo", serviceId);
        var logger = ResolveLogger(context);
        GPServerLog.ServiceInfoRequested(logger, serviceId);
        var formatError = await ValidateMetadataJsonFormatAsync(context, ct);
        if (formatError != null)
        {
            return formatError;
        }

        // Routing is the provider-level service also published by the portal's
        // helperServices. It has no feature-service catalog row; its GP root must
        // describe the same synchronous tools that already answer by name.
        if (IsRoutingUtilityService(serviceId) &&
            !await HasRoutingCatalogServiceAsync(context, ct).ConfigureAwait(false))
        {
            return await HandleRoutingUtilityServiceInfoAsync(context, ct).ConfigureAwait(false);
        }

        var serviceValidation = await ValidateServiceAsync(context, serviceId, logger, ct);
        if (!serviceValidation.IsValid)
        {
            return serviceValidation.ErrorResult!;
        }

        var processCatalog = context.RequestServices.GetRequiredService<IProcessCatalog>();

        var response = new GPServiceInfoResponse
        {
            ServiceDescription = $"Geoprocessing service for {serviceValidation.Service!.EffectivePublicName}",
            ExecutionType = "esriExecutionTypeAsynchronous",
            Capabilities = string.Empty,
            ResultMapServerName = string.Empty,
            // ADDITIVE (#gpserver-esri-task-name-aliases): every task is still published
            // under its existing internal process ID (ESTABLISHED contract), and tasks
            // with a documented GSR GP tool equivalent are ALSO published under that
            // GSR-conventional name, so an unmodified GSR client browsing the task
            // list can find the tool it's looking for either way.
            // The NetworkAnalysisUtilities tasks (GetTravelModes, GetToolInfo) resolve on
            // every GP service by name but are deliberately NOT listed here: the
            // listing is the callable-name set SOAP GetTaskNames must equal, and the
            // utility tasks have no SOAP or job form. Desktop GSR clients address them
            // directly on the "utilityUrl" GP service rather than discovering them.
            Tasks = [.. BuildPublishedTaskNames(processCatalog)]
        };

        return Results.Json(
            response, GPServerJsonContext.Default.GPServiceInfoResponse,
            contentType: "application/json");
    }

    internal static async Task<IResult> HandleTaskInfo(HttpContext context, CancellationToken ct)
    {
        ct = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var serviceId = context.Request.RouteValues["serviceId"]?.ToString() ?? "";
        var taskName = context.Request.RouteValues["taskName"]?.ToString() ?? "";
        EnrichActivity("TaskInfo", serviceId, taskName);
        var logger = ResolveLogger(context);
        GPServerLog.TaskInfoRequested(logger, serviceId, taskName);
        var formatError = await ValidateMetadataJsonFormatAsync(context, ct);
        if (formatError != null)
        {
            return formatError;
        }

        // The utility tasks answer for every service id, like the NAServer solves they
        // describe: a stand-alone routing binding names a utilityUrl whose service id
        // need not publish any catalog task of its own.
        if (NAServerMetadata.IsUtilityTask(taskName))
        {
            var routingError = await ValidateRoutingUtilityTaskAsync(context, taskName, ct).ConfigureAwait(false);
            if (routingError is not null)
            {
                return routingError;
            }
            return HandleNetworkAnalysisUtilityTaskInfo(context, taskName);
        }

        var serviceValidation = await ValidateServiceAsync(context, serviceId, logger, ct);
        if (!serviceValidation.IsValid)
        {
            return serviceValidation.ErrorResult!;
        }

        var processCatalog = context.RequestServices.GetRequiredService<IProcessCatalog>();
        var definition = ResolveTaskDefinition(processCatalog, taskName);
        // Keep metadata consistent with the service task list: GPServer is a JOB entry
        // point, so it describes exactly the operations that declare that entry point.
        // Execution routes retain their independent IsJobCallable guards.
        if (definition == null || !GPServerExecutionPolicy.IsJobCallable(definition))
        {
            GPServerLog.TaskResolutionUnavailable(logger, serviceId, taskName);
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateNotFound(
                    context,
                    $"Task '{taskName}' was not found for this service."),
                "Task not found");
        }

        return Results.Json(
            BuildTaskInfo(taskName, definition),
            GPServerJsonContext.Default.GPTaskInfoResponse,
            contentType: "application/json");
    }

    internal static IResult MapExceptionToResult(
        HttpContext context, ILogger logger, string operation, Exception ex)
    {
        HonuaTelemetry.RecordException(Activity.Current, ex);

        return ex switch
        {
            GeoprocessingAuthorizationException authEx =>
                authEx.RequiresAuthentication
                    ? StandardErrorHelpers.CreateUnauthorized(context, authEx.Message)
                    : StandardErrorHelpers.CreateForbidden(context, authEx.Message),

            GeoprocessingApprovalRequiredException approvalEx =>
                LogAndReturn(logger, operation, approvalEx.Message,
                    StandardErrorHelpers.CreateForbidden(context, approvalEx.Message)),

            GeoprocessingNotFoundException notFoundEx =>
                LogAndReturn(logger, operation, notFoundEx.Message,
                    StandardErrorHelpers.CreateNotFound(context, notFoundEx.Message)),

            GeoprocessingPreconditionFailedException preconditionEx =>
                LogAndReturn(logger, operation, preconditionEx.Message,
                    StandardErrorHelpers.CreatePreconditionFailed(context, preconditionEx.Message)),

            GeoprocessingValidationException validationEx =>
                LogAndReturn(logger, operation, validationEx.Message,
                    StandardErrorHelpers.CreateBadRequest(context, validationEx.Message)),

            GeoprocessingStoreUnavailableException storeEx =>
                LogAndReturn(logger, operation, storeEx.Message,
                    StandardErrorHelpers.CreateServiceUnavailable(
                        context,
                        storeEx.Message,
                        additionalDetails: BuildCapabilityUnavailableDetails(storeEx),
                        retryable: true)),

            GeoprocessingIdempotencyConflictException conflictEx =>
                LogAndReturn(logger, operation, conflictEx.Message,
                    StandardErrorHelpers.CreateConflict(context, conflictEx.Message)),

            GeoprocessingAdmissionException admissionEx when admissionEx.Outcome == ExecutionAdmissionOutcome.Throttled =>
                LogAndReturn(logger, operation, admissionEx.Message,
                    StandardErrorHelpers.CreateTooManyRequests(
                        context, admissionEx.Message, admissionEx.RetryAfterSeconds)),

            GeoprocessingAdmissionException admissionEx =>
                LogAndReturn(logger, operation, admissionEx.Message,
                    StandardErrorHelpers.CreateServiceUnavailable(
                        context, admissionEx.Message, admissionEx.RetryAfterSeconds)),

            TimeoutException timeoutEx =>
                LogAndReturn(logger, operation, timeoutEx.Message,
                    StandardErrorHelpers.CreateRequestTimeout(context, "The request timed out.")),

            OperationCanceledException canceledEx when context.RequestAborted.IsCancellationRequested =>
                LogAndReturn(logger, operation, canceledEx.Message,
                    Results.StatusCode(499)),

            OperationCanceledException canceledEx =>
                LogAndReturn(logger, operation, canceledEx.Message,
                    StandardErrorHelpers.CreateRequestTimeout(context, "The request timed out.")),

            _ => LogAndReturn(logger, operation, ex.Message,
                StandardErrorHelpers.CreateInternalServerError(context,
                    "An error occurred while processing the GP request."))
        };
    }

    private static IResult LogAndReturn(ILogger logger, string operation, string error, IResult result)
    {
        GPServerLog.RequestFailed(logger, operation, error);
        return result;
    }

    private static string[]? BuildCapabilityUnavailableDetails(
        GeoprocessingStoreUnavailableException exception)
    {
        if (!exception.HasDependencyReceipt)
        {
            return null;
        }

        var details = new List<string>(5) { $"code: {exception.ErrorCode}" };
        if (exception.MissingDependency is not null)
        {
            details.Add($"missingDependency: {exception.MissingDependency}");
        }

        details.Add($"capability: {exception.CapabilityId}");
        details.Add($"remediation: {exception.Remediation}");
        details.Add($"remediationRef: {exception.RemediationRef}");
        return [.. details];
    }

    private static IResult SetSpanErrorAndReturn(IResult result, string? message = null)
    {
        var activity = Activity.Current;
        if (activity != null)
        {
            activity.SetStatus(ActivityStatusCode.Error, message);
            activity.SetTag(HonuaTelemetry.Tags.Error, true);
        }

        return result;
    }

    private static void EnrichActivity(string operation, string? serviceId = null, string? taskName = null)
    {
        var activity = Activity.Current;
        if (activity == null)
        {
            return;
        }

        activity.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.GPServer);
        activity.SetTag(HonuaTelemetry.Tags.Operation, operation);
        if (!string.IsNullOrEmpty(serviceId))
        {
            activity.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);
        }

        if (!string.IsNullOrEmpty(taskName))
        {
            activity.SetTag(HonuaTelemetry.Tags.TaskName, taskName);
        }
    }

    private static ILogger ResolveLogger(HttpContext context)
        => context.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("Honua.Server.GPServerEndpoints");

    private readonly record struct SubmissionPlanResult(
        AnalysisPlan? Plan,
        string? CapabilityError,
        int? InputSpatialReference,
        string? FeatureSchema = null);

    private static SubmissionPlanResult BuildSubmissionPlan(
        ProcessDefinition definition,
        string serviceId,
        IReadOnlyDictionary<string, string> rawParameters,
        int? maxCurveVertices = null)
    {
        var inputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var parameterPrefix = GPServerParameterNames.GetEncodingPrefix(definition);
        foreach (var (key, value) in rawParameters)
        {
            if (IsProtocolControlParameter(key))
            {
                continue;
            }

            var canonicalName = GPServerParameterNames.Resolve(key, definition, parameterPrefix);
            if (inputs.TryGetValue(canonicalName, out var previous) && !string.Equals(previous, value, StringComparison.Ordinal))
            {
                return new SubmissionPlanResult(null, "Conflicting values were supplied for a GPServer input parameter.", null);
            }
            inputs[canonicalName] = value;
        }

        // Additive GSR-compatible input translation: rewrite esriGeometry JSON
        // and FeatureSets into the process-declared WKB or FeatureCollection shape.
        // Collection parameters retain every feature and its attribute row.
        var collectionParameters = definition.Parameters
            .Where(parameter => parameter.AcceptsGeoJsonDataUri)
            .Select(parameter => parameter.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var esriResult = GPServerEsriInputTranslation.Translate(
            inputs,
            collectionParameters,
            includeDerivedSrid: definition.Parameters.Any(parameter => parameter.Name.Equals("srid", StringComparison.OrdinalIgnoreCase)),
            maxCurveVertices: maxCurveVertices);
        if (esriResult.CapabilityMessage is not null)
        {
            return new SubmissionPlanResult(Plan: null, esriResult.CapabilityMessage, esriResult.InputSpatialReference);
        }

        string? featureSchema = null;
        string? mergeGeometryType = null;
        var derivedSrid = esriResult.InputSpatialReference;
        foreach (var (key, input) in esriResult.Inputs)
        {
            var canonical = input;
            if (definition.ProcessId == "source.geojson" && key.Equals("inline", StringComparison.OrdinalIgnoreCase))
            {
                canonical = "data:application/geo+json;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(input));
            }
            if (!canonical.StartsWith("data:application/geo+json;base64,", StringComparison.Ordinal))
            {
                continue;
            }
            try
            {
                var schema = GPServerEsriOutputTranslation.DescribeInput(canonical, inputs.GetValueOrDefault(key));
                var geometryType = schema.TryGetProperty("geometryType", out var shape) ? shape.GetString() : null;
                if (definition.ProcessId == "overlay.merge" && mergeGeometryType is not null &&
                    geometryType is not null && mergeGeometryType != geometryType)
                {
                    return new SubmissionPlanResult(null,
                        "GPServer Merge inputs must have compatible geometry types to produce an Esri FeatureSet.", derivedSrid);
                }
                mergeGeometryType ??= geometryType;
                derivedSrid ??= 4326;
                if (featureSchema is null || key.Equals("input", StringComparison.OrdinalIgnoreCase))
                {
                    featureSchema = schema.GetRawText();
                }
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or System.Text.Json.JsonException or Newtonsoft.Json.JsonException
                or InvalidOperationException or KeyNotFoundException or GeoprocessingValidationException)
            {
                return new SubmissionPlanResult(null,
                    "GPServer feature inputs must be valid homogeneous FeatureCollections with a supported geometry type.", derivedSrid);
            }
        }

        var translatedInputs = GPServerParameterTranslation.TranslateInbound(esriResult.Inputs, definition);
        var taskSlug = definition.ProcessId.Replace(".", "-", StringComparison.Ordinal);

        var plan = new AnalysisPlan
        {
            PlanId = ProtocolPlanId.Create($"gpserver-{serviceId}-{taskSlug}", ResolveIdempotencyKey(rawParameters)),
            IntentId = $"gpserver:{serviceId}:{definition.ProcessId}",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = $"gp-task-{taskSlug}",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = definition.ProcessId,
                    Inputs = translatedInputs
                }
            ],
            Outputs = definition.OutputArtifactKinds
        };

        return new SubmissionPlanResult(plan, CapabilityError: null, derivedSrid,
            RoutingProcessDefinitions.Handles(definition.ProcessId) ? null : featureSchema);
    }

    private sealed record OutputValue
    {
        public required ArtifactKind Kind { get; init; }
        public required string Text { get; init; }
        public required int Srid { get; init; }
        public required string? SchemaJson { get; init; }
    }

    private static string FormatJobStatus(ExecutionJobStatus status)
        => GPServerStatusMapping.ToEsriJobStatus(status);

    private static ExecutionJobStatus? ParseJobStatus(string rawStatus)
        => GPServerStatusMapping.TryParseEsriJobStatus(rawStatus, out var status) ? status : null;

    private static string FormatDataType(ArtifactKind kind)
        => GPServerParameterTranslation.ToEsriDataType(kind);

    private static string FormatDataType(ProcessParameterValueType valueType)
        => GPServerParameterTranslation.ToEsriDataType(valueType);

    private static string? GetTaskAlias(string processId)
        => GPServerEsriTaskAliases.GetAlias(processId);

    private static string? ResolveAliasProcessId(string taskName)
        => GPServerEsriTaskAliases.TryResolveProcessId(taskName, out var processId) ? processId : null;

    private static System.Text.Json.JsonElement TranslateOutputValue(OutputValue output)
        => GPServerEsriOutputTranslation.Translate(output.Kind, output.Text, output.Srid, output.SchemaJson);
}

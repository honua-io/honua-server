// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Server.Features.Admin.Deploy;
using Honua.Server.Features.Admin.Models;
using Honua.ControlPlane;
using Honua.ControlPlane.Executors;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Infrastructure.Health;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Monitoring;
using Honua.Infrastructure.MultiTenancy;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Server.Features.Operations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin;

internal static partial class DeployControlEndpoints
{
    private const string DeployControlUnavailableMessage = "Deploy control is temporarily unavailable.";
    private const string DeployConflictMessage = "The requested deploy action conflicts with the current operation state.";

    public static void MapDeployControlEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/deploy")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Deploy")
            .RequireAdminAuthorization();

        group.MapGet("/preflight", HandleGetDeployPreflight)
            .WithDisplayName("Get Deploy Preflight")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .Produces<DeployPreflightResponse>();

        group.MapPost("/plan", HandlePlanDeployOperation)
            .WithDisplayName("Plan Deploy Operation")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            .Produces<DeployPlanResponse>();

        group.MapGet("/operations", HandleListDeployOperations)
            .WithDisplayName("List Deploy Operations")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .Produces<DeployOperationListResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest);

        group.MapPost("/operations", HandleCreateDeployOperation)
            .WithDisplayName("Create Deploy Operation")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            .Produces<DeployOperationResponse>(StatusCodes.Status201Created);

        group.MapGet("/operations/{operationId}", HandleGetDeployOperation)
            .WithDisplayName("Get Deploy Operation")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .Produces<DeployOperationResponse>();

        group.MapGet("/operations/{operationId}/approval-review/{action}", HandleReviewDeployOperation)
            .RequireAdminApproveAuthorization()
            .WithMetadata(AdminHumanApprovalEndpointMetadata.Review)
            .ExcludeFromDescription();

        group.MapPost("/operations/{operationId}/submit", HandleSubmitDeployOperation)
            .WithDisplayName("Submit Deploy Operation")
            .RequireAdminApproveAuthorization()
            .WithMetadata(AdminHumanApprovalEndpointMetadata.Approve)
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            .Produces<DeployOperationResponse>();

        group.MapPost("/operations/{operationId}/promote", HandlePromoteDeployOperation)
            .WithDisplayName("Promote Deploy Operation")
            .RequireAdminApproveAuthorization()
            .WithMetadata(AdminHumanApprovalEndpointMetadata.Approve)
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            .Produces<DeployOperationResponse>()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/operations/{operationId}/release-cell", HandleReleaseRestoreCell)
            .WithDisplayName("Release Restore Cell")
            .RequireAdminApproveAuthorization()
            .WithMetadata(AdminHumanApprovalEndpointMetadata.Approve)
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            .Produces<DeployOperationResponse>()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/operations/{operationId}/rollback", HandleRollbackDeployOperation)
            .WithDisplayName("Rollback Deploy Operation")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            .Produces<DeployOperationResponse>()
            .ProducesProblem(StatusCodes.Status403Forbidden);

        var platformReleaseGroup = endpoints.MapGroup("/api/v{version:apiVersion}/admin/platform-release")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Deploy")
            .RequireAdminAuthorization();

        platformReleaseGroup.MapPost("/converge", HandleConvergePlatformRelease)
            .WithDisplayName("Converge Platform Release")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            .Produces<PlatformReleaseConvergeResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> HandleGetDeployPreflight(
        [FromServices] IDeployPreflightProbe deployPreflightProbe,
        [FromServices] IOptions<DeploymentOptions> deploymentOptions,
        [FromServices] IHostEnvironment hostEnvironment,
        [FromServices] IOptionsMonitor<ControlPlaneOptions> controlPlaneOptions,
        HttpContext context)
    {
        if (PlatformDeployAuthority.Deny(context) is { } platformDenied)
        {
            return platformDenied;
        }

        var snapshot = await deployPreflightProbe.ProbeAsync(context.RequestAborted).ConfigureAwait(false);
        var includeDiagnostics = ShouldIncludeDiagnostics(context);
        var observer = includeDiagnostics ? context.RequestServices.GetService<IManagedComposeObserver>() : null;
        var managedTargets = observer is null ? [] : await observer.ReadAsync(context.RequestAborted).ConfigureAwait(false);
        var generatedAt = (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();

        var response = new DeployPreflightResponse
        {
            Status = snapshot.Status,
            ReadyForCoordinatedDeploy = snapshot.ReadyForCoordinatedDeploy,
            Message = snapshot.ReadyForCoordinatedDeploy
                ? "Instance is ready for coordinated deployment."
                : "Instance is not ready for coordinated deployment.",
            ServerVersion = includeDiagnostics ? typeof(Program).Assembly.GetName().Version?.ToString() ?? "unknown" : null,
            Environment = includeDiagnostics ? hostEnvironment.EnvironmentName : null,
            DeploymentMode = includeDiagnostics ? deploymentOptions.Value.Mode.ToString() : null,
            InstanceName = includeDiagnostics ? Environment.MachineName : null,
            GeneratedAt = generatedAt,
            Readiness = includeDiagnostics
                ? new DeployPreflightReadiness
                {
                    IsReady = snapshot.Readiness.IsReady,
                    StatusCode = snapshot.Readiness.StatusCode,
                    Message = snapshot.Readiness.Message
                }
                : null,
            Migration = includeDiagnostics
                ? new DeployPreflightMigration
                {
                    LifecycleStatus = snapshot.Migration.LifecycleStatus,
                    Message = snapshot.Migration.Message,
                    PlanAvailable = snapshot.Migration.PlanAvailable,
                    UpgradeRequired = snapshot.Migration.UpgradeRequired,
                    PendingScripts = snapshot.Migration.PendingScripts,
                    ScriptBindings = snapshot.Migration.ScriptBindings,
                    ContractApprovalNonce = snapshot.Migration.ContractApprovalNonce,
                    PendingScriptClassifications = snapshot.Migration.PendingScriptClassifications
                        .Select(classification => new DeployPreflightMigrationClassification
                        {
                            ScriptName = classification.ScriptName,
                            Classification = classification.Classification.ToString(),
                            BreakingRules = classification.BreakingRules
                        })
                        .ToArray(),
                    ExecutedButNotDiscoveredScripts = snapshot.Migration.ExecutedButNotDiscoveredScripts,
                    PlanError = snapshot.Migration.PlanError,
                    BackupHook = snapshot.Migration.BackupHook
                }
                : null,
            DatabaseCompatibility = includeDiagnostics && snapshot.DatabaseCompatibility != null
                ? new DeployPreflightDatabaseCompatibility
                {
                    IsCompatible = snapshot.DatabaseCompatibility.IsCompatible,
                    EngineVersion = snapshot.DatabaseCompatibility.EngineVersion,
                    PostGisVersion = snapshot.DatabaseCompatibility.PostGisVersion,
                    PostGisRasterVersion = snapshot.DatabaseCompatibility.PostGisRasterVersion,
                    InstalledExtensions = snapshot.DatabaseCompatibility.InstalledExtensions,
                    Warnings = snapshot.DatabaseCompatibility.Warnings,
                    ErrorMessage = snapshot.DatabaseCompatibility.ErrorMessage
                }
                : null,
            DatabaseSessionSettings = includeDiagnostics && snapshot.DatabaseSessionSettings != null
                ? BuildSessionSettingsView(snapshot.DatabaseSessionSettings)
                : null,
            PlatformRelease = includeDiagnostics
                ? ManagedComposeObserver.ProjectRelease(controlPlaneOptions.CurrentValue, managedTargets, evaluatedAt: generatedAt)
                : null
        };

        return Results.Json(response, DeployControlJsonContext.Default.DeployPreflightResponse);
    }

    internal static DeployPreflightDatabaseSessionSettings BuildSessionSettingsView(DatabaseSessionSettingsSnapshot snapshot)
        => new()
        {
            Mode = DatabaseSessionSettingsOptions.ToConfigurationValue(snapshot.Mode),
            Verification = snapshot.Status switch
            {
                DatabaseSessionSettingsVerificationStatus.Pending => "pending",
                DatabaseSessionSettingsVerificationStatus.Verified => "verified",
                DatabaseSessionSettingsVerificationStatus.Mismatch => "mismatch",
                DatabaseSessionSettingsVerificationStatus.Unavailable => "unavailable",
                _ => "not-applicable",
            },
            Role = snapshot.Role,
            Remediation = snapshot.Drift.Select(drift => drift.Remediation).ToArray(),
            Message = snapshot.Message,
        };

    private static bool ShouldIncludeDiagnostics(HttpContext context)
        => context.Request.Query.TryGetValue("includeDiagnostics", out var values) &&
            bool.TryParse(values.ToString(), out var includeDiagnostics) &&
            includeDiagnostics;

    private static async Task<IResult> HandlePlanDeployOperation(
        [FromBody] DeployPlanRequest request,
        [FromServices] DeployWorkflowService deployWorkflowService,
        HttpContext context)
    {
        if (PlatformDeployAuthority.Deny(context) is { } platformDenied)
        {
            return platformDenied;
        }

        if (string.IsNullOrWhiteSpace(request.TargetId) || string.IsNullOrWhiteSpace(request.DesiredRevision))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                "Both targetId and desiredRevision are required.");
        }

        var result = await deployWorkflowService.PlanAsync(
                request.TargetId,
                request.DesiredRevision,
                request.CurrentRevision,
                request.Parameters,
                context.User,
                context.RequestAborted)
            .ConfigureAwait(false);

        if (result == null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status404NotFound,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status404NotFound),
                $"Deploy target '{request.TargetId}' was not found.");
        }

        return Results.Json(MapPlanResponse(result), DeployControlJsonContext.Default.DeployPlanResponse);
    }

    private static async Task<IResult> HandleCreateDeployOperation(
        [FromBody] CreateDeployOperationRequest request,
        [FromServices] DeployWorkflowService deployWorkflowService,
        HttpContext context)
    {
        if (PlatformDeployAuthority.Deny(context) is { } platformDenied)
        {
            return platformDenied;
        }

        // Approval gating is handled by DeployWorkflowService.CreateAsync which bridges
        // the canonical evaluator and persists AwaitingApproval status when required.
        // Do not gate creation here — the workflow must be allowed to persist the operation.

        if (string.IsNullOrWhiteSpace(request.TargetId) || string.IsNullOrWhiteSpace(request.DesiredRevision))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                "Both targetId and desiredRevision are required.");
        }

        if (!TryParsePriority(request.Priority, out var priority))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                $"Invalid priority '{request.Priority}'. Valid values: {string.Join(", ", Enum.GetNames<OperationPriority>())}.");
        }

        try
        {
            var operation = await deployWorkflowService.CreateAsync(
                    request.TargetId,
                    request.DesiredRevision,
                    request.CurrentRevision,
                    ResolveRequestedBy(context),
                    request.Reason,
                    request.IdempotencyKey,
                    request.CorrelationId,
                    priority,
                    request.SubmitImmediately ?? true,
                    request.Parameters,
                    context.User,
                    context.RequestAborted)
                .ConfigureAwait(false);

            if (operation == null)
            {
                return ProblemDetailsHelpers.CreateAdminProblem(
                    StatusCodes.Status404NotFound,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status404NotFound),
                    $"Deploy target '{request.TargetId}' was not found.");
            }

            return Results.Json(MapOperationResponse(operation), DeployControlJsonContext.Default.DeployOperationResponse, statusCode: StatusCodes.Status201Created);
        }
        catch (ResourceConflictException exception)
        {
            return DeployConflict(exception);
        }
        catch (InvalidOperationException)
        {
            return Results.Problem(
                title: ProblemDetailsHelpers.GetTitle(StatusCodes.Status503ServiceUnavailable),
                detail: DeployControlUnavailableMessage,
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> HandleListDeployOperations(
        HttpRequest request,
        [FromServices] DeployWorkflowService deployWorkflowService,
        CancellationToken cancellationToken)
    {
        if (PlatformDeployAuthority.Deny(request.HttpContext) is { } platformDenied)
        {
            return platformDenied;
        }

        var query = request.Query;
        var redactRecoveryGrantIdentity = ShouldRedactRecoveryGrantIdentity(request.HttpContext);

        WorkflowOperationKind? kind = null;
        var rawKind = QueryFilterParsers.GetString(query, "kind");
        if (!string.IsNullOrWhiteSpace(rawKind))
        {
            if (!QueryFilterParsers.TryParseDefinedEnum<WorkflowOperationKind>(rawKind, out var parsedKind))
            {
                return ProblemDetailsHelpers.CreateAdminProblem(
                    StatusCodes.Status400BadRequest,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                    $"'kind' contains unsupported value '{rawKind}'.");
            }

            kind = parsedKind;
        }

        WorkflowOperationStatus? status = null;
        var rawStatus = QueryFilterParsers.GetString(query, "status");
        if (!string.IsNullOrWhiteSpace(rawStatus))
        {
            if (!QueryFilterParsers.TryParseDefinedEnum<WorkflowOperationStatus>(rawStatus, out var parsedStatus))
            {
                return ProblemDetailsHelpers.CreateAdminProblem(
                    StatusCodes.Status400BadRequest,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                    $"'status' contains unsupported value '{rawStatus}'.");
            }

            status = parsedStatus;
        }

        if (!QueryFilterParsers.TryParseInt(query, "page", out var pageValue, out var parseError) ||
            !QueryFilterParsers.TryParseInt(query, "pageSize", out var pageSizeValue, out parseError))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                parseError);
        }

        var page = pageValue ?? 1;
        var pageSize = pageSizeValue ?? 50;
        if (page < 1 || pageSize < 1)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                "'page' and 'pageSize' must be greater than or equal to 1.");
        }

        try
        {
            var result = await deployWorkflowService
                .ListDeployOperationsAsync(status, kind, page, pageSize, cancellationToken)
                .ConfigureAwait(false);

            var response = new DeployOperationListResponse
            {
                Items = result.Items.Select(item => MapOperationResponse(item, redactRecoveryGrantIdentity)).ToArray(),
                Page = result.Page,
                PageSize = result.PageSize,
                TotalCount = result.TotalCount,
                HasMore = result.HasMore,
                EvidencePosture = BuildDeployOperationsPosture(result.Items.Select(item => item.UpdatedAt), result.Page, result.PageSize, result.HasMore, result.IsTruncated),
            };

            return Results.Json(response, DeployControlJsonContext.Default.DeployOperationListResponse);
        }
        catch (InvalidOperationException)
        {
            return Results.Problem(
                title: ProblemDetailsHelpers.GetTitle(StatusCodes.Status503ServiceUnavailable),
                detail: DeployControlUnavailableMessage,
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    internal static EvidencePosture BuildDeployOperationsPosture(
        IEnumerable<DateTimeOffset> observations, int page, int pageSize, bool hasMore, bool isTruncated = false)
    {
        var generatedAt = DateTimeOffset.UtcNow;
        var values = observations.ToArray();
        var observedAt = values.Length == 0 ? generatedAt : values.Max();
        return EvidencePostureFactory.Build(generatedAt,
            EvidencePostureFactory.Complete(EvidencePostureVocabulary.SourceIds.DeployOperations,
                EvidencePostureVocabulary.BackendKinds.DurableStore, "workflow-operation-store", observedAt,
                TimeSpan.FromMinutes(5), new EvidenceSourceCoverage
                {
                    Page = page,
                    PageSize = pageSize,
                    HasMore = hasMore,
                    Truncated = hasMore || isTruncated,
                    ReturnedFrom = values.Length == 0 ? null : values.Min(),
                    ReturnedTo = values.Length == 0 ? null : observedAt,
                }));
    }

    private static async Task<IResult> HandleGetDeployOperation(
        string operationId,
        [FromServices] DeployWorkflowService deployWorkflowService,
        HttpContext context,
        [FromServices] IWorkflowOperationReconciler? reconciler = null)
    {
        if (PlatformDeployAuthority.Deny(context) is { } platformDenied)
        {
            return platformDenied;
        }

        try
        {
            var operation = await deployWorkflowService.GetAsync(operationId, context.RequestAborted).ConfigureAwait(false);
            if (operation == null)
            {
                return ProblemDetailsHelpers.CreateAdminProblem(
                    StatusCodes.Status404NotFound,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status404NotFound),
                    $"Deploy operation '{operationId}' was not found.");
            }

            if (operation.Status is WorkflowOperationStatus.Submitted or WorkflowOperationStatus.Reconciling or WorkflowOperationStatus.RollbackRequested
                && reconciler != null)
            {
                await reconciler.ReconcileWorkflowOperationAsync(operationId, context.RequestAborted).ConfigureAwait(false);
                operation = await deployWorkflowService.GetAsync(operationId, context.RequestAborted).ConfigureAwait(false) ?? operation;
            }

            return Results.Json(
                MapOperationResponse(operation, ShouldRedactRecoveryGrantIdentity(context)),
                DeployControlJsonContext.Default.DeployOperationResponse);
        }
        catch (InvalidOperationException)
        {
            return Results.Problem(
                title: ProblemDetailsHelpers.GetTitle(StatusCodes.Status503ServiceUnavailable),
                detail: DeployControlUnavailableMessage,
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> HandleSubmitDeployOperation(
        string operationId,
        [FromBody] SubmitDeployOperationRequest? request,
        [FromServices] DeployWorkflowService deployWorkflowService,
        HttpContext context)
    {
        if (PlatformDeployAuthority.Deny(context) is { } platformDenied)
        {
            return platformDenied;
        }

        try
        {
            var operation = await deployWorkflowService.SubmitAsync(
                    operationId,
                    Honua.Infrastructure.Security.CanonicalSecurityActor.Resolve(context.User)?.ActorId,
                    request?.Reason,
                    context.RequestAborted)
                .ConfigureAwait(false);

            if (operation == null)
            {
                return ProblemDetailsHelpers.CreateAdminProblem(
                    StatusCodes.Status404NotFound,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status404NotFound),
                    $"Deploy operation '{operationId}' was not found.");
            }

            return Results.Json(MapOperationResponse(operation), DeployControlJsonContext.Default.DeployOperationResponse);
        }
        catch (HumanApprovalRequiredException exception)
        {
            return DeployHumanApprovalDenied(exception);
        }
        catch (ResourceConflictException exception)
        {
            return DeployConflict(exception);
        }
        catch (InvalidOperationException)
        {
            return Results.Problem(
                title: ProblemDetailsHelpers.GetTitle(StatusCodes.Status503ServiceUnavailable),
                detail: DeployControlUnavailableMessage,
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> HandlePromoteDeployOperation(
        string operationId,
        [FromBody] PromoteDeployOperationRequest? request,
        [FromServices] DeployWorkflowService deployWorkflowService,
        HttpContext context)
    {
        if (PlatformDeployAuthority.Deny(context) is { } platformDenied)
        {
            return platformDenied;
        }

        try
        {
            var result = await deployWorkflowService.PromoteAsync(
                    operationId,
                    Honua.Infrastructure.Security.CanonicalSecurityActor.Resolve(context.User)?.ActorId,
                    request?.Reason,
                    context.RequestAborted)
                .ConfigureAwait(false);

            switch (result.Outcome)
            {
                case DeployWorkflowService.DeployPromotionOutcome.NotFound:
                    return ProblemDetailsHelpers.CreateAdminProblem(
                        StatusCodes.Status404NotFound,
                        ProblemDetailsHelpers.GetTitle(StatusCodes.Status404NotFound),
                        $"Deploy operation '{operationId}' was not found.");
                case DeployWorkflowService.DeployPromotionOutcome.PreconditionFailed:
                    return ProblemDetailsHelpers.CreateAdminProblem(
                        StatusCodes.Status409Conflict,
                        ProblemDetailsHelpers.GetTitle(StatusCodes.Status409Conflict),
                        result.PreconditionDetail ?? DeployConflictMessage);
                default:
                    return Results.Json(
                        MapOperationResponse(result.Operation!),
                        DeployControlJsonContext.Default.DeployOperationResponse);
            }
        }
        catch (HumanApprovalRequiredException exception)
        {
            return DeployHumanApprovalDenied(exception);
        }
        catch (ResourceConflictException exception)
        {
            return DeployConflict(exception);
        }
        catch (InvalidOperationException)
        {
            return Results.Problem(
                title: ProblemDetailsHelpers.GetTitle(StatusCodes.Status503ServiceUnavailable),
                detail: DeployControlUnavailableMessage,
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> HandleRollbackDeployOperation(
        string operationId,
        [FromServices] DeployWorkflowService deployWorkflowService,
        [FromServices] IOperationInvoker operationInvoker,
        HttpContext context)
    {
        if (PlatformDeployAuthority.Deny(context) is { } platformDenied)
        {
            return platformDenied;
        }

        // The body is read here rather than model-bound so an unrecognized property is a refusal a
        // client can branch on, not a framework 400 with no code and not a silent drop.
        // RollbackDeployOperationRequest is marked JsonUnmappedMemberHandling.Disallow, so the
        // deserializer itself is what rejects it.
        RollbackDeployOperationRequest? request;
        try
        {
            var readResult = await ReadRollbackRequestAsync(context).ConfigureAwait(false);
            if (readResult.UnsupportedMediaType) return CreateUnsupportedRollbackContentTypeProblem();
            request = readResult.Request;
        }
        catch (JsonException exception)
        {
            return Results.Problem(
                title: ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                detail: DescribeRollbackBodyRejection(exception),
                statusCode: StatusCodes.Status400BadRequest,
                extensions: new Dictionary<string, object?> { ["code"] = RecoveryGrantFence.UnknownPropertyCode });
        }

        try
        {
            var existing = await deployWorkflowService.GetAsync(operationId, context.RequestAborted).ConfigureAwait(false);
            if (existing == null)
            {
                return ProblemDetailsHelpers.CreateAdminProblem(
                    StatusCodes.Status404NotFound,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status404NotFound),
                    $"Deploy operation '{operationId}' was not found.");
            }

            // Fence the compensation before anything durable happens. This runs ahead of
            // the approval gate and the invoker so a refused rollback leaves the operation exactly as it
            // was — the pinned candidate admitted a fully mismatched rollback and only failed later, in the
            // backend, after the operation had already transitioned.
            var tenantOptions = context.RequestServices.GetService<IOptions<TenantContextOptions>>()?.Value;
            var fenceRefusal = RecoveryGrantFence.Evaluate(
                existing,
                request,
                ResolveRequestedBy(context),
                PlatformDeployAuthority.ResolveTenantId(context.User, tenantOptions),
                DateTimeOffset.UtcNow);
            if (fenceRefusal != null)
            {
                return Results.Problem(
                    title: ProblemDetailsHelpers.GetTitle(fenceRefusal.StatusCode),
                    detail: fenceRefusal.Detail,
                    statusCode: fenceRefusal.StatusCode,
                    extensions: new Dictionary<string, object?> { ["code"] = fenceRefusal.Code });
            }

            var rollbackPlan = existing.MetadataRelease?.RollbackPlan;
            var isDestructive = rollbackPlan?.IsDataAffecting ?? true;
            var requiresExplicitApproval = rollbackPlan?.RequiresExplicitApproval == true;
            var gate = context.RequestServices.GetRequiredService<OperatorApprovalGate>();
            var approvalResult = gate.EvaluateApproval(
                context,
                OperatorResourceType.Deployment,
                OperatorOperation.Execute,
                resourceId: operationId,
                isDestructive: isDestructive,
                requiresExplicitApproval: requiresExplicitApproval,
                approvalPolicyRef: rollbackPlan?.ApprovalPolicyRef,
                approvalReasonCodes: ResolveMetadataRollbackApprovalReasonCodes(rollbackPlan));
            if (approvalResult != null) return approvalResult;

            var requestedBy = ResolveRequestedBy(context);
            var idempotencyKey = WorkflowRollbackOperations.ScopeIdempotencyKey(
                context.Request.Headers["Idempotency-Key"].FirstOrDefault(),
                operationId);
            var handle = await operationInvoker.SubmitAsync(
                    new OperationRequest
                    {
                        OperationId = WorkflowRollbackOperations.Deploy,
                        Parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
                        {
                            [WorkflowRollbackOperations.TargetOperationId] = operationId,
                            [WorkflowRollbackOperations.Reason] = request?.Reason,
                            [WorkflowRollbackOperations.ApprovedDataAffecting] = isDestructive.ToString(),
                            [WorkflowRollbackOperations.ApprovedRequiresApproval] =
                                (isDestructive || requiresExplicitApproval).ToString(),
                        },
                    },
                    BuildRollbackPolicyContext(context, requestedBy, idempotencyKey),
                    context.RequestAborted)
                .ConfigureAwait(false);

            if (!WorkflowRollbackOperations.ReachedWorkflow(handle))
            {
                return CreateRollbackHandleProblem(handle, operationId);
            }

            var operation = await deployWorkflowService.GetAsync(operationId, context.RequestAborted).ConfigureAwait(false);
            if (operation == null) return CreateRollbackHandleProblem(handle with { Status = OperationHandleStatus.Indeterminate }, operationId);

            return Results.Json(MapOperationResponse(operation), DeployControlJsonContext.Default.DeployOperationResponse);
        }
        catch (ResourceConflictException exception)
        {
            return DeployConflict(exception);
        }
        catch (InvalidOperationException)
        {
            return Results.Problem(
                title: ProblemDetailsHelpers.GetTitle(StatusCodes.Status503ServiceUnavailable),
                detail: DeployControlUnavailableMessage,
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    internal static OperationPolicyContext BuildRollbackPolicyContext(
        HttpContext context, string? requestedBy, string? idempotencyKey)
    {
        var tenantOptions = context.RequestServices.GetService<IOptions<TenantContextOptions>>()?.Value;
        return new OperationPolicyContext
        {
            PrincipalId = requestedBy,
            TenantId = PlatformDeployAuthority.ResolveTenantId(context.User, tenantOptions),
            CorrelationId = context.TraceIdentifier,
            IdempotencyKey = idempotencyKey,
            AuthorizationOutcome = "authorized",
            Roles = AgentPrincipal.EffectiveRoles(context),
            ScopeGoverned = OperatorScopeCatalog.IsScopeGoverned(context.User),
            RecognizedScopes = OperatorScopeCatalog.CollectRecognizedScopes(context.User)
                .Order(StringComparer.Ordinal)
                .ToArray(),
        };
    }

    private static IResult CreateRollbackHandleProblem(OperationHandle handle, string operationId)
    {
        var statusCode = handle.Status switch
        {
            _ when WorkflowRollbackOperations.IsNotFound(handle) => StatusCodes.Status404NotFound,
            _ when WorkflowRollbackOperations.IsConflict(handle) => StatusCodes.Status409Conflict,
            OperationHandleStatus.Indeterminate => StatusCodes.Status503ServiceUnavailable,
            OperationHandleStatus.Denied or OperationHandleStatus.Rejected => StatusCodes.Status403Forbidden,
            OperationHandleStatus.Failed => StatusCodes.Status502BadGateway,
            _ => StatusCodes.Status409Conflict,
        };
        var detail = handle.Reason
            ?? $"Rollback for deploy operation '{operationId}' returned canonical status '{handle.Status}' (instance '{handle.OperationInstanceId}').";
        return ProblemDetailsHelpers.CreateAdminProblem(
            statusCode,
            ProblemDetailsHelpers.GetTitle(statusCode),
            detail);
    }

    private const string PlatformReleaseWorkerNote =
        "Worker images are not deployed by converge; they converge at the next geoprocessing dispatch via PlatformReleaseProjection.ResolveWorkerArtifact.";

    private static async Task<IResult> HandleConvergePlatformRelease(
        [FromBody] PlatformReleaseConvergeRequest? request,
        [FromServices] IOptionsMonitor<ControlPlaneOptions> controlPlaneOptions,
        [FromServices] DeployWorkflowService deployWorkflowService,
        HttpContext context,
        [FromServices] IOperationGateway? gateway = null)
    {
        if (PlatformDeployAuthority.Deny(context) is { } platformDenied)
        {
            return platformDenied;
        }

        var options = controlPlaneOptions.CurrentValue;
        var release = options.PlatformRelease.ToDefinition();

        // Validate co-versioning FIRST: a release must bind both planes and declare a serving artifact
        // before the serving plane can be actuated.
        var failures = new List<string>();
        if (release is null)
        {
            failures.Add($"{ControlPlaneOptions.SectionName}:PlatformRelease is not declared; there is nothing to converge.");
        }
        else
        {
            PlatformReleaseValidation.Validate(release, $"{ControlPlaneOptions.SectionName}:PlatformRelease", failures);
        }

        if (failures.Count > 0)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                string.Join(" ", failures));
        }

        if (release is null)
        {
            // Unreachable: PlatformReleaseValidation always adds a failure when release is
            // null, and the check above already returned in that case. Guard explicitly
            // rather than null-forgiving so this stays correct if that invariant changes.
            return Results.Problem(
                title: ProblemDetailsHelpers.GetTitle(StatusCodes.Status500InternalServerError),
                detail: "Platform release validation state is inconsistent.",
                statusCode: StatusCodes.Status500InternalServerError);
        }

        // Co-versioning validation guarantees a serving artifact is declared.
        var declaredServing = release.ServingArtifactReference!;
        var declaredVersion = release.Version;

        // S3 / R13: an optional targetVersion must name the declared release. A different release is a
        // typed 409 rather than a convergence to whatever the server currently declares.
        var targetVersion = request?.TargetVersion?.Trim();
        if (!string.IsNullOrEmpty(targetVersion) && !PlatformReleaseVersion.Matches(declaredVersion, targetVersion))
        {
            return Results.Problem(
                title: PlatformReleaseVersionMismatch.Title,
                detail: PlatformReleaseVersionMismatch.Describe(targetVersion, declaredVersion),
                statusCode: StatusCodes.Status409Conflict,
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = PlatformReleaseVersionMismatch.Code,
                    ["declaredVersion"] = declaredVersion,
                    ["targetVersion"] = targetVersion,
                    ["servingArtifactReference"] = declaredServing,
                    ["isCoVersioned"] = PlatformReleaseSkewProjector.Build(options).IsCoVersioned,
                });
        }

        // Converge routes through the guardrail gateway like any Deploy (no direct-execute bypass). The
        // gateway is only registered when durable control-plane storage is configured.
        if (gateway is null)
        {
            return Results.Problem(
                title: ProblemDetailsHelpers.GetTitle(StatusCodes.Status503ServiceUnavailable),
                detail: DeployControlUnavailableMessage,
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var requestedBy = ResolveRequestedBy(context);
        var reason = string.IsNullOrWhiteSpace(request?.Reason)
            ? $"Converge serving targets to platform release {declaredVersion}."
            : request!.Reason!;

        var outcomes = new List<PlatformReleaseConvergeTargetOutcome>();
        var observer = context.RequestServices.GetService<IManagedComposeObserver>();
        var liveTargets = observer is null ? [] : await observer.ReadAsync(context.RequestAborted).ConfigureAwait(false);

        foreach (var target in options.DeployTargets.Where(candidate => !string.IsNullOrWhiteSpace(candidate.TargetId)))
        {
            // Config-pinned targets that pin a DIFFERENT artifact are skipped: config-derived skew
            // cannot be cleared at runtime. A target pinning the SAME artifact is still convergable.
            var explicitPin = target.ArtifactReference;
            if (!string.IsNullOrWhiteSpace(explicitPin) &&
                !string.Equals(explicitPin, declaredServing, StringComparison.Ordinal))
            {
                outcomes.Add(new PlatformReleaseConvergeTargetOutcome
                {
                    TargetId = target.TargetId,
                    Outcome = ConvergeOutcomes.SkippedPinned,
                    Message = "Target pins an explicit artifact that diverges from the release; config-derived skew cannot be cleared at runtime.",
                });
                continue;
            }

            // Divergence contract: last-applied revision = DesiredRevision of the most recent
            // terminal-Succeeded deploy operation for this target. The lookup tolerates the durable
            // store's lazy prune-on-read of demoted (rolled-back) operations — a pruned target simply
            // resolves to null and is treated as divergent below.
            var lastOp = await deployWorkflowService
                .GetMostRecentSucceededDeployAsync(target.TargetId, context.RequestAborted)
                .ConfigureAwait(false);
            var lastApplied = lastOp?.Deploy?.DesiredRevision;

            if (!string.IsNullOrWhiteSpace(lastApplied) &&
                string.Equals(lastApplied, declaredServing, StringComparison.Ordinal))
            {
                // declared == observed: converge is a no-op. NEVER actuate.
                outcomes.Add(new PlatformReleaseConvergeTargetOutcome
                {
                    TargetId = target.TargetId,
                    Outcome = ConvergeOutcomes.AlreadyConverged,
                    LastAppliedRevision = lastApplied,
                    Message = "Last-applied revision already matches the declared serving release.",
                });
                continue;
            }

            var liveTarget = liveTargets.SingleOrDefault(live => live.TargetId == target.TargetId);
            var idempotencyKey = await PlatformConvergenceKey.ResolveAsync(deployWorkflowService, declaredVersion,
                target.TargetId, target.TargetKind, liveTarget?.ServingIncarnation, lastOp, context.RequestAborted).ConfigureAwait(false);
            if (idempotencyKey is null)
            {
                outcomes.Add(new PlatformReleaseConvergeTargetOutcome
                {
                    TargetId = target.TargetId,
                    Outcome = ConvergeOutcomes.Blocked,
                    LastAppliedRevision = lastApplied,
                    Message = "The restore has not completed successfully."
                });
                continue;
            }
            var isUnknown = string.IsNullOrWhiteSpace(lastApplied);
            var outcome = await RouteConvergeDeployAsync(
                    gateway,
                    target.TargetId,
                    declaredServing,
                    idempotencyKey,
                    requestedBy,
                    reason,
                    request?.CorrelationId,
                    isUnknown,
                    lastApplied,
                    context.RequestAborted)
                .ConfigureAwait(false);
            outcomes.Add(outcome);
        }

        var response = new PlatformReleaseConvergeResponse
        {
            ReleaseVersion = declaredVersion,
            ServingArtifactReference = declaredServing,
            Converged = outcomes.All(outcome =>
                string.Equals(outcome.Outcome, ConvergeOutcomes.AlreadyConverged, StringComparison.Ordinal)),
            WorkersDeferred = true,
            WorkerConvergenceNote = PlatformReleaseWorkerNote,
            Targets = outcomes,
            GeneratedAt = DateTimeOffset.UtcNow,
        };

        return Results.Json(response, DeployControlJsonContext.Default.PlatformReleaseConvergeResponse);
    }

    private static async Task<PlatformReleaseConvergeTargetOutcome> RouteConvergeDeployAsync(
        IOperationGateway gateway,
        string targetId,
        string declaredServing,
        string idempotencyKey,
        string? requestedBy,
        string reason,
        string? correlationId,
        bool isUnknown,
        string? lastApplied,
        CancellationToken cancellationToken)
    {
        var payload = new DeployExecutionPayload
        {
            TargetId = targetId,
            DesiredRevision = declaredServing,
        }.Serialize();

        var gatewayRequest = new OperationGatewayRequest
        {
            Kind = OperationClass.Deploy,
            RequestedBy = requestedBy,
            Reason = reason,
            CorrelationId = correlationId,
            // Stable for retries, but changes after a completed restore.
            IdempotencyKey = idempotencyKey,
            ExecutionPayload = payload,
        };

        var result = await gateway.RouteAsync(gatewayRequest, cancellationToken).ConfigureAwait(false);

        var divergentOutcome = isUnknown
            ? ConvergeOutcomes.UnknownTreatedDivergent
            : ConvergeOutcomes.OperationCreated;

        return result.Outcome switch
        {
            OperationGatewayOutcome.Executed => new PlatformReleaseConvergeTargetOutcome
            {
                TargetId = targetId,
                Outcome = divergentOutcome,
                OperationId = result.ExecutionOperationId,
                LastAppliedRevision = lastApplied,
                Message = result.Message,
            },
            OperationGatewayOutcome.ProposalCreated => new PlatformReleaseConvergeTargetOutcome
            {
                TargetId = targetId,
                Outcome = divergentOutcome,
                ProposalId = result.ProposalId,
                LastAppliedRevision = lastApplied,
                Message = result.Message,
            },
            // Blocked / NotSupported: the guardrail gateway denied or cannot run the deploy. No
            // operation was created — report a defensive blocked outcome so callers see nothing ran.
            _ => new PlatformReleaseConvergeTargetOutcome
            {
                TargetId = targetId,
                Outcome = ConvergeOutcomes.Blocked,
                LastAppliedRevision = lastApplied,
                Message = result.Message,
            },
        };
    }

    private static class ConvergeOutcomes
    {
        public const string OperationCreated = "operation-created";
        public const string SkippedPinned = "skipped-pinned";
        public const string AlreadyConverged = "already-converged";
        public const string UnknownTreatedDivergent = "unknown-treated-divergent";
        public const string Blocked = "blocked";
    }

    internal static DeployPlanResponse MapPlanResponse(DeployWorkflowPlanResult result)
        => new()
        {
            Target = MapTargetResponse(result.Spec),
            ReadyToSubmit = result.Plan.IsReadyToSubmit,
            RequiresApproval = result.Plan.RequiresApproval,
            RequiresOutOfBandMigrations = result.Plan.RequiresOutOfBandMigrations,
            BackendRegistered = result.Capabilities != null,
            Capabilities = result.Capabilities == null
                ? null
                : new DeployBackendCapabilitiesResponse
                {
                    SupportsRollback = result.Capabilities.SupportsRollback,
                    SupportsCancellation = result.Capabilities.SupportsCancellation,
                    SupportsTrafficShifting = result.Capabilities.SupportsTrafficShifting,
                    RequiresOutOfBandMigrations = result.Capabilities.RequiresOutOfBandMigrations,
                    SupportsProgressPolling = result.Capabilities.SupportsProgressPolling,
                    SupportsRevisionPinning = result.Capabilities.SupportsRevisionPinning
                },
            Warnings = result.Plan.Warnings,
            BlockingReasons = result.Plan.BlockingReasons,
            GeneratedAt = DateTimeOffset.UtcNow
        };

    internal static DeployOperationResponse MapOperationResponse(WorkflowOperationRecord operation)
        => MapOperationResponse(operation, redactRecoveryGrantIdentity: false);

    // A principal without platform deploy authority must not receive a recovery grant's sealed identity, because that publishes another tenant's grant.
    internal static bool ShouldRedactRecoveryGrantIdentity(ClaimsPrincipal principal, TenantContextOptions? tenantOptions)
        => !PlatformDeployAuthority.IsAuthorized(principal, tenantOptions);

    private static bool ShouldRedactRecoveryGrantIdentity(HttpContext context)
        => ShouldRedactRecoveryGrantIdentity(
            context.User,
            context.RequestServices.GetService<IOptions<TenantContextOptions>>()?.Value);

    internal static DeployOperationResponse MapOperationResponse(WorkflowOperationRecord operation, bool redactRecoveryGrantIdentity)
        => new()
        {
            OperationId = operation.OperationId,
            Kind = operation.Kind.ToString(),
            Status = operation.Status.ToString(),
            Priority = operation.Priority.ToString(),
            Target = operation.Deploy == null ? null : MapTargetResponse(operation.Deploy),
            ProviderOperationId = operation.ProviderOperationId,
            CurrentPhase = operation.CurrentPhase,
            ObservedState = operation.ObservedState,
            ErrorMessage = operation.ErrorMessage,
            Warnings = operation.Warnings,
            BlockingReasons = operation.BlockingReasons,
            RequestedBy = operation.Audit.RequestedBy,
            Reason = operation.Audit.Reason,
            CorrelationId = operation.Audit.CorrelationId,
            RootProvisioningOperationId = operation.RootProvisioningOperationId,
            MetadataRelease = operation.MetadataRelease == null ? null : MapMetadataReleaseResponse(operation.MetadataRelease),
            CreatedAt = operation.CreatedAt,
            UpdatedAt = operation.UpdatedAt,
            CompletedAt = operation.CompletedAt,
            Protection = operation.Deploy?.Protection == null
                ? null
                : MapProtectionResponse(operation.Deploy.Protection, redactRecoveryGrantIdentity)
        };

    private static DeployProtectionResponse MapProtectionResponse(DeployProtectionState protection, bool redactRecoveryGrantIdentity)
        => new()
        {
            PreviousRevision = protection.PreviousRevision,
            CandidateRevision = protection.CandidateRevision,
            FirstExposureAt = protection.FirstExposureAt,
            ObservationDeadline = protection.ObservationDeadline,
            RecoveryDeadline = protection.RecoveryDeadline,
            PolicyDigest = protection.PolicyDigest,
            ApprovalScope = protection.ApprovalScope,
            GrantId = redactRecoveryGrantIdentity ? null : protection.GrantId,
            Actor = redactRecoveryGrantIdentity ? null : protection.Actor,
            TenantId = redactRecoveryGrantIdentity ? null : protection.TenantId,
            PermittedCompensation = protection.PermittedCompensation,
            Phase = protection.Phase switch
            {
                DeployProtectionPhase.Observing => "observing",
                DeployProtectionPhase.Protected => "protected",
                DeployProtectionPhase.Recovering => "recovering",
                DeployProtectionPhase.Expired => "expired",
                DeployProtectionPhase.Unavailable => "unavailable",
                _ => protection.Phase.ToString().ToLowerInvariant()
            },
            ReasonCode = protection.ReasonCode
        };

    private static MetadataReleaseContextResponse MapMetadataReleaseResponse(MetadataReleaseContext metadataRelease)
        => new()
        {
            PackageId = metadataRelease.PackageId,
            RootProvisioningOperationId = metadataRelease.RootProvisioningOperationId,
            GitOperationId = metadataRelease.GitOperationId,
            PrUrl = metadataRelease.PrUrl,
            CommitSha = metadataRelease.CommitSha,
            DesiredRevision = metadataRelease.DesiredRevision,
            TargetEnvironment = metadataRelease.TargetEnvironment,
            DeployOperationId = metadataRelease.DeployOperationId,
            JobIds = metadataRelease.JobIds,
            EvidenceRefs = metadataRelease.EvidenceRefs
                .Select(MapEvidenceRefResponse)
                .ToArray(),
            CurrentStage = metadataRelease.CurrentStage.ToString(),
            RollbackPlan = metadataRelease.RollbackPlan == null ? null : MapRollbackPlanResponse(metadataRelease.RollbackPlan),
            Blockers = metadataRelease.Blockers,
            Warnings = metadataRelease.Warnings
        };

    private static MetadataRollbackPlanResponse MapRollbackPlanResponse(MetadataRollbackPlan rollbackPlan)
        => new()
        {
            Class = rollbackPlan.Class.ToString(),
            IsDataAffecting = rollbackPlan.IsDataAffecting,
            RequiresExplicitApproval = rollbackPlan.RequiresExplicitApproval || rollbackPlan.IsDataAffecting,
            Steps = rollbackPlan.Steps,
            EvidenceRequired = rollbackPlan.EvidenceRequired,
            ApprovalPolicyRef = rollbackPlan.ApprovalPolicyRef
        };

    private static MetadataEvidenceRefResponse MapEvidenceRefResponse(MetadataEvidenceRef evidenceRef)
        => new()
        {
            Kind = evidenceRef.Kind,
            RefId = evidenceRef.RefId,
            Uri = evidenceRef.Uri,
            At = evidenceRef.At
        };

    private static string[] ResolveMetadataRollbackApprovalReasonCodes(MetadataRollbackPlan? rollbackPlan)
        => rollbackPlan?.RequiresExplicitApproval == true
            ? ["metadata-rollback-explicit-approval"]
            : Array.Empty<string>();

    private static DeployPlanTargetResponse MapTargetResponse(DeployOperationSpec spec)
        => new()
        {
            TargetId = spec.TargetId,
            TargetKind = spec.TargetKind.ToString(),
            Backend = spec.Backend,
            Environment = spec.Environment,
            TargetName = spec.TargetName,
            ArtifactReference = spec.ArtifactReference,
            RuntimeProfile = spec.RuntimeProfile,
            CurrentRevision = spec.CurrentRevision,
            DesiredRevision = spec.DesiredRevision,
            Parameters = spec.Parameters
        };

    private static bool TryParsePriority(string? rawPriority, out OperationPriority priority)
    {
        if (string.IsNullOrWhiteSpace(rawPriority))
        {
            priority = OperationPriority.Normal;
            return true;
        }

        return Enum.TryParse(rawPriority, ignoreCase: true, out priority)
            && Enum.IsDefined(priority);
    }

    private sealed class RollbackRequestReadResult
    {
        public RollbackDeployOperationRequest? Request { get; init; }

        public bool UnsupportedMediaType { get; init; }

        public static RollbackRequestReadResult Empty { get; } = new();

        public static RollbackRequestReadResult Unsupported { get; } = new() { UnsupportedMediaType = true };
    }

    private static IResult CreateUnsupportedRollbackContentTypeProblem()
        => Results.Problem(
            title: ProblemDetailsHelpers.GetTitle(StatusCodes.Status415UnsupportedMediaType),
            detail: "Rollback request bodies must use the 'application/json' content type.",
            statusCode: StatusCodes.Status415UnsupportedMediaType,
            extensions: new Dictionary<string, object?> { ["code"] = "unsupported-media-type" });

    private static async Task<RollbackRequestReadResult> ReadRollbackRequestAsync(HttpContext context)
    {
        if (context.Request.ContentLength == 0)
        {
            return RollbackRequestReadResult.Empty;
        }

        if (!context.Request.HasJsonContentType())
        {
            return await HasNonEmptyBodyAsync(context.Request, context.RequestAborted).ConfigureAwait(false)
                ? RollbackRequestReadResult.Unsupported
                : RollbackRequestReadResult.Empty;
        }

        var parsed = await context.Request
            .ReadFromJsonAsync(DeployControlJsonContext.Default.RollbackDeployOperationRequest, context.RequestAborted)
            .ConfigureAwait(false);
        return new RollbackRequestReadResult { Request = parsed };
    }

    private static async Task<bool> HasNonEmptyBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength is { } length)
        {
            return length > 0;
        }

        var probe = new byte[1];
        return await request.Body.ReadAsync(probe, cancellationToken).ConfigureAwait(false) > 0;
    }

    // The rejected rollback detail echoes the JSON path because that path is the property the server refused to drop.
    private static string DescribeRollbackBodyRejection(JsonException exception)
        => string.IsNullOrWhiteSpace(exception.Path)
            ? "The rollback request body could not be read. A recovery fence is never partially applied, " +
              "so a body this server cannot fully interpret is refused."
            : $"The rollback request body was refused at '{exception.Path}': the property is not part of the " +
              "recovery fence this server implements. A recovery fence is never partially applied, so an " +
              "unrecognized property is refused rather than dropped.";

    private static string? ResolveRequestedBy(HttpContext context)
    {
        if (!string.IsNullOrWhiteSpace(context.User.Identity?.Name))
        {
            return context.User.Identity!.Name;
        }

        // Shared admin API-key auth carries no Name claim; attribute the action to the
        // authenticated key (mirrors AdminApiKeyEndpoints.ResolveCreator). Do not fall back
        // to caller-supplied headers (e.g. X-Admin-Principal) — they are spoofable and would
        // let any credential holder fabricate the audit identity for deploy/rollback actions.
        var apiKeyId = context.User.FindFirst("api_key_id")?.Value;
        if (!string.IsNullOrWhiteSpace(apiKeyId))
        {
            return $"api-key:{apiKeyId}";
        }

        return null;
    }
}

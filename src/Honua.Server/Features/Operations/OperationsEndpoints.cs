// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Authorization.Domain;
using Honua.Infrastructure.MultiTenancy;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Geoprocessing;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Core.Features.Operations.Services;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin;
using Honua.Infrastructure.Security;

namespace Honua.Server.Features.Operations;

internal static class OperationsEndpoints
{
    private const string IdempotencyKeyHeader = "Idempotency-Key";
    private const int MaxIdempotencyKeyLength = 200;

    internal sealed class OperationsEndpointsLog;

    internal static int SubmissionStatusCode(OperationHandle handle)
        => handle.OperationId == ServicePublishOperation.OperationId
            && handle.Status is OperationHandleStatus.Queued or OperationHandleStatus.Running
            ? StatusCodes.Status202Accepted
            : StatusCodes.Status200OK;

    public static void MapOperationsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/operations")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Operations")
            .RequireAuthorization();

        group.MapGet("/", HandleListOperations)
            .WithName("ListOperations")
            .WithSummary("List the operation grounding catalog")
            .Produces<ApiResponse<OperationCatalogSnapshot>>();

        group.MapPost("/{id}/validate", HandleValidateOperation)
            .WithName("ValidateOperation")
            .WithSummary("Validate (plan) an operation without side effects")
            .Accepts<OperationInvokeRequest>("application/json")
            .Produces<ApiResponse<OperationValidation>>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapPost("/{id}/submit", HandleSubmitOperation)
            .WithName("SubmitOperation")
            .WithSummary("Submit an operation through the policy-gated dispatcher")
            .Accepts<OperationInvokeRequest>("application/json")
            .Produces<ApiResponse<OperationHandle>>()
            .Produces(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/handles/{handleId}", HandleGetHandleStatus)
            .WithName("GetOperationHandleStatus")
            .WithSummary("Get the status of a submitted operation handle")
            .Produces<ApiResponse<OperationStatus>>()
            .Produces(StatusCodes.Status404NotFound);

        // Redemption destroys the credential, so it must not sit behind a safe method: a
        // prefetch, retry or cross-site GET would consume the caller's only copy.
        group.MapPost("/handles/{handleId}/secrets/{referenceId}/consume", HandleConsumeOperationSecret)
            .WithName("ConsumeOperationSecret")
            .WithSummary("Consume one-time secret material from a completed operation")
            .Produces<ApiResponse<OperationSecretValueResponse>>()
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound);
        group.MapPost("/handles/{handleId}/compensate", ServiceMoveCompensation.PostAsync)
            .WithName("CompensateServiceMove")
            .WithSummary("Restore a completed service move to its recorded prior folder")
            .Produces<ApiResponse<OperationStatus>>()
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status412PreconditionFailed);
    }

    private static async Task<IResult> HandleListOperations(
        HttpContext context,
        IOperationCatalog catalog,
        IEnumerable<IOperationApprovalRequestMapper> requestMappers,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        if (!await OperationAdminAuthorization.IsAuthorizedAsync(
                context,
                context.User,
                OperationSideEffectClass.ReadOnly,
                cancellationToken).ConfigureAwait(false))
        {
            return Results.Forbid();
        }

        var snapshot = await catalog.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var mapperCounts = OperationDescriptorPublication.CountMappings(requestMappers);
        snapshot = snapshot with
        {
            Operations = snapshot.Operations
                .Where(descriptor => OperationDescriptorPublication.CanAdvertise(descriptor, mapperCounts))
                .ToArray(),
        };
        context.Response.Headers.ETag = $"\"{snapshot.CatalogVersion}\"";
        return Results.Json(
            ApiResponse<OperationCatalogSnapshot>.CreateSuccess(snapshot),
            OperationsJsonContext.Default.ApiResponseOperationCatalogSnapshot);
    }

    private static async Task<IResult> HandleValidateOperation(
        HttpContext context,
        string id,
        OperationInvokeRequest request,
        IOperationInvoker invoker,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        if (!await OperationAdminAuthorization.IsAuthorizedAsync(
                context,
                context.User,
                OperationSideEffectClass.ReadOnly,
                cancellationToken).ConfigureAwait(false))
        {
            return Results.Forbid();
        }

        try
        {
            var validation = await invoker
                .ValidateAsync(ToRequest(id, request), cancellationToken)
                .ConfigureAwait(false);
            return Results.Json(
                ApiResponse<OperationValidation>.CreateSuccess(validation),
                OperationsJsonContext.Default.ApiResponseOperationValidation);
        }
        catch (OperationNotFoundException)
        {
            return NotFound(context, $"Operation '{id}' was not found.");
        }
        catch (OperationUnavailableException ex)
        {
            return BadRequest(context, ex.Message);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(context, ex.Message);
        }
        catch (ResourceNotFoundException)
        {
            return NotFound(context, "The requested resource was not found.");
        }
    }

    private static async Task<IResult> HandleSubmitOperation(
        HttpContext context,
        string id,
        OperationInvokeRequest request,
        IOperationCatalog catalog,
        IOperationInvoker invoker,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);

        // Preserve the admin-only discovery boundary before resolving the descriptor.
        // The second check below applies the descriptor's semantic side-effect class.
        if (!await OperationAdminAuthorization.IsAuthorizedAsync(
                context,
                context.User,
                OperationSideEffectClass.ReadOnly,
                cancellationToken).ConfigureAwait(false))
        {
            return Results.Forbid();
        }

        var descriptor = await catalog.GetDescriptorAsync(id, cancellationToken).ConfigureAwait(false);
        if (descriptor is null)
        {
            return NotFound(context, $"Operation '{id}' was not found.");
        }

        var authorization = await OperationAdminAuthorization.EvaluateAsync(
                context,
                context.User,
                descriptor.Policy.SideEffectClass,
                cancellationToken).ConfigureAwait(false);
        if (!authorization.IsAuthorized)
        {
            return Results.Forbid();
        }

        // Only descriptors that explicitly select the HTTP operator gate enter this
        // approval lane. All operations still pass through the dispatcher policy point;
        // ApprovalModel.None means no operator gate, not a bypass of policy decisions.
        if (descriptor.OperationId == StylePresetOperation.OperationId)
        {
            // The shared operation exposes the same mutation as the hand-authored
            // MCP tool. Check its publish grant and OAuth ceiling before a proposal
            // can be created, so approved replay retains authorized caller intent.
            try
            {
                await context.RequestServices.GetRequiredService<IGeoprocessingJobService>()
                    .EnsureCallerAuthorizedAsync(context.User, OperatorResourceType.PublishedService,
                        OperatorOperation.Publish, cancellationToken).ConfigureAwait(false);
            }
            catch (GeoprocessingAuthorizationException exception)
            {
                return exception.RequiresAuthentication ? Results.Unauthorized() : Results.Forbid();
            }
        }

        if (descriptor.ApprovalModel == OperationApprovalModel.OperatorGate
            && OperatorGateRefusal(context, descriptor) is { } refusal)
        {
            return refusal;
        }

        if (!TryResolveIdempotencyKey(context, out var idempotencyKey, out var idempotencyError))
        {
            return BadRequest(context, idempotencyError!);
        }

        try
        {
            // Surface the caller's identity AND role(s) into the policy decision point so a
            // tier/role-aware engine (Phase 4) can decide per descriptor blast-radius. The
            // Community pass-through default ignores them. The running edition supplies
            // the same trusted tier used by MCP operation submissions.
            var operationRequest = ToRequest(id, request);
            var principalId = CanonicalSecurityActor.Resolve(context.User)?.ActorId;
            var tenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId;
            var policyContext = new OperationPolicyContext
            {
                PrincipalId = principalId,
                TenantId = tenantId,
                IdempotencyKey = idempotencyKey is null
                    ? null
                    : ScopeIdempotencyKey(idempotencyKey, tenantId, principalId),
                IdempotencyRequestHash = idempotencyKey is null
                    ? null
                    : ComputeRequestHash(operationRequest),
                Tier = context.RequestServices.GetService<ILicenseEntitlementService>()?
                    .GetSnapshot().Edition.ToString().ToLowerInvariant(),
                SchemaName = context.RequestServices.GetService<ISchemaContext>()?.CurrentSchema,
                AuthorizationOutcome = authorization.AuthorizationOutcome,
                Roles = AgentPrincipal.EffectiveRoles(context),
                ScopeGoverned = OperatorScopeCatalog.IsScopeGoverned(context.User),
                RecognizedScopes = OperatorScopeCatalog.CollectRecognizedScopes(context.User)
                    .OrderBy(scope => scope, StringComparer.Ordinal)
                    .ToArray(),
            };

            var handle = await invoker
                .SubmitAsync(operationRequest, policyContext, cancellationToken)
                .ConfigureAwait(false);
            return Results.Json(
                ApiResponse<OperationHandle>.CreateSuccess(handle),
                OperationsJsonContext.Default.ApiResponseOperationHandle,
                statusCode: SubmissionStatusCode(handle));
        }
        catch (CapabilityUnavailableException ex) when (string.Equals(
            ex.MissingDependency,
            LayerPublishRunnerDecision.RunnerDependency,
            StringComparison.Ordinal))
        {
            return LayerPublishRefusals.ToResult(context);
        }
        catch (OperationNotFoundException)
        {
            return NotFound(context, $"Operation '{id}' was not found.");
        }
        catch (OperationUnavailableException ex)
        {
            return BadRequest(context, ex.Message);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(context, ex.Message);
        }
        catch (ResourceNotFoundException)
        {
            return NotFound(context, "The requested resource was not found.");
        }
    }

    // Layer publishes queued as background jobs are read live: hosts without the background
    // reconciler would otherwise report the stored Queued handle after the job has finished.
    private static readonly HashSet<string> LiveJobStatusOperations = new(StringComparer.Ordinal)
    {
        ServicePublishOperation.OperationId,
        AdminApiOperationExecutor.LayerPublishOperationId,
    };

    private static async Task<IResult> HandleGetHandleStatus(
        HttpContext context,
        string handleId,
        IOperationInstanceStore instanceStore,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        if (!await OperationAdminAuthorization.IsAuthorizedAsync(
                context,
                context.User,
                OperationSideEffectClass.ReadOnly,
                cancellationToken).ConfigureAwait(false))
        {
            return Results.Forbid();
        }

        var handle = await instanceStore.GetAsync(handleId, cancellationToken).ConfigureAwait(false);
        if (handle is null || !OperationTenantAuthorization.CanAccess(context, handle.TenantId))
        {
            return NotFound(context, $"Operation handle '{handleId}' was not found.");
        }

        if (LiveJobStatusOperations.Contains(handle.OperationId)
            && handle.Status is OperationHandleStatus.Queued or OperationHandleStatus.Running
            && !string.IsNullOrWhiteSpace(handle.JobId))
        {
            var executor = context.RequestServices.GetServices<IOperationExecutor>()
                .FirstOrDefault(candidate => string.Equals(
                    candidate.OperationId, handle.OperationId, StringComparison.Ordinal));
            if (executor is not null)
            {
                var live = await executor.GetStatusAsync(handle, cancellationToken).ConfigureAwait(false);
                return Results.Json(
                    ApiResponse<OperationStatus>.CreateSuccess(live with
                    {
                        RootProvisioningOperationId = handle.RootProvisioningOperationId,
                    }),
                    OperationsJsonContext.Default.ApiResponseOperationStatus);
            }
        }

        var status = new OperationStatus
        {
            OperationInstanceId = handle.OperationInstanceId,
            OperationId = handle.OperationId,
            CorrelationId = handle.CorrelationId,
            AuditId = handle.AuditId,
            ProposalId = handle.ProposalId,
            CreatedAt = handle.CreatedAt,
            UpdatedAt = handle.UpdatedAt,
            AuthorizationOutcome = handle.AuthorizationOutcome,
            PolicyDecision = handle.PolicyDecision,
            Status = handle.Status,
            Result = handle.Result,
            JobId = handle.JobId,
            MetadataRevision = handle.MetadataRevision,
            ApprovalLane = handle.ApprovalLane,
            Reason = handle.Reason,
            ResourceIds = handle.ResourceIds,
            EvidenceRefs = handle.EvidenceRefs,
            RootProvisioningOperationId = handle.RootProvisioningOperationId,
        };

        return Results.Json(
            ApiResponse<OperationStatus>.CreateSuccess(status),
            OperationsJsonContext.Default.ApiResponseOperationStatus);
    }

    private static async Task<IResult> HandleConsumeOperationSecret(
        HttpContext context,
        string handleId,
        string referenceId,
        IOperationInstanceStore instanceStore,
        IOperationSecretStore secretStore,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        if (!await OperationAdminAuthorization.IsAuthorizedAsync(
                context,
                context.User,
                OperationSideEffectClass.MutatesMetadata,
                cancellationToken).ConfigureAwait(false))
        {
            return Results.Forbid();
        }

        var handle = await instanceStore.GetAsync(handleId, cancellationToken).ConfigureAwait(false);
        var reference = handle?.Result?.SecretReferences
            .SingleOrDefault(item => string.Equals(item.ReferenceId, referenceId, StringComparison.Ordinal));
        if (handle is null || reference is null)
        {
            return NotFound(context, "The requested operation secret was not found.");
        }

        var principalId = CanonicalSecurityActor.Resolve(context.User)?.ActorId;
        var tenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId;
        var value = secretStore.Consume(reference, new OperationSecretBinding(handle.OperationInstanceId, handle.OperationId, principalId, tenantId));
        if (value is null)
        {
            return NotFound(context, "The requested operation secret was not found or was already consumed.");
        }

        return Results.Json(
            ApiResponse<OperationSecretValueResponse>.CreateSuccess(new OperationSecretValueResponse
            {
                Name = reference.Name,
                Value = value,
            }),
            OperationsJsonContext.Default.ApiResponseOperationSecretValueResponse);
    }

    // A body that omits "fields" (or "parameters") binds that member as null. Normalize it at the
    // boundary: a null field list reached the admin approval payload and failed every destructive
    // Admin proposal submitted through this endpoint.
    private static OperationRequest ToRequest(string operationId, OperationInvokeRequest request)
    {
        var parameters = request.Parameters ?? new Dictionary<string, string?>(StringComparer.Ordinal);
        return new()
        {
            OperationId = operationId,
            Parameters = parameters,
            ConnectionId = TopLevelValue(request.ConnectionId, parameters, "connectionId"),
            ServiceName = TopLevelValue(request.ServiceName, parameters, "serviceName"),
            Fields = request.Fields ?? [],
            DryRun = request.DryRun
        };
    }

    internal static string ComputeRequestHash(OperationRequest request)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("operationId", request.OperationId);
            writer.WriteString("connectionId", request.ConnectionId);
            writer.WriteString("serviceName", request.ServiceName);
            writer.WriteBoolean("dryRun", request.DryRun);
            writer.WriteStartArray("fields");
            foreach (var field in request.Fields.OrderBy(static f => f, StringComparer.Ordinal))
            {
                writer.WriteStringValue(field);
            }
            writer.WriteEndArray();
            writer.WriteStartObject("parameters");
            foreach (var pair in request.Parameters.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                writer.WritePropertyName(pair.Key);
                if (pair.Value is null)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    writer.WriteStringValue(pair.Value);
                }
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    // The operation catalog lists connectionId and serviceName as ordinary inputs, so a caller that
    // follows the descriptor sends them inside "parameters". Accept either placement for the
    // top-level value; parameters stay as sent because some operations read serviceName from there.
    private static string? TopLevelValue(string? topLevel, IReadOnlyDictionary<string, string?> parameters, string name)
    {
        if (!parameters.TryGetValue(name, out var nested) || nested is null)
        {
            return topLevel;
        }

        if (string.IsNullOrWhiteSpace(topLevel))
        {
            return string.IsNullOrWhiteSpace(nested) ? topLevel : nested;
        }

        return string.Equals(topLevel, nested, StringComparison.Ordinal)
            ? topLevel
            : throw new ArgumentException($"'{name}' is given twice with different values; send it once.", name);
    }

    // An agent's change continues to the dispatcher, whose agent rule files a proposal for a person
    // to approve. Any other operator-gated operation is refused for an agent whatever the
    // OperatorApproval settings.
    private static IResult? OperatorGateRefusal(HttpContext context, OperationDescriptor descriptor)
    {
        var roles = AgentPrincipal.EffectiveRoles(context);
        if (AgentApprovalRule.Applies(descriptor, roles))
        {
            return null;
        }

        if (AgentApprovalFilter.MetadataApprovalRefusal(context, descriptor.OperationId) is { } metadataRefusal)
        {
            return metadataRefusal;
        }

        return AgentApprovalRule.IsAgent(roles)
            ? OperatorApprovalGate.AgentApprovalRequired(context, AgentApprovalFilter.OperationRef, AgentApprovalFilter.ConsoleGuidance)
            : context.RequestServices.GetRequiredService<OperatorApprovalGate>()
                .EvaluateApproval(context, OperatorResourceType.Catalog, OperatorOperation.Publish);
    }

    internal static bool TryResolveIdempotencyKey(HttpContext context, out string? key, out string? error)
    {
        key = null;
        error = null;
        if (!context.Request.Headers.TryGetValue(IdempotencyKeyHeader, out var values) || values.Count == 0)
        {
            return true;
        }

        var trimmed = values.Count == 1 ? values[0]?.Trim() : null;
        if (values.Count > 1)
        {
            error = $"{IdempotencyKeyHeader} header must be supplied once.";
        }
        else if (string.IsNullOrEmpty(trimmed))
        {
            error = $"{IdempotencyKeyHeader} header must not be empty.";
        }
        else if (trimmed.Length > MaxIdempotencyKeyLength)
        {
            error = $"{IdempotencyKeyHeader} header must be at most {MaxIdempotencyKeyLength} characters.";
        }
        else if (trimmed.Any(char.IsControl))
        {
            error = $"{IdempotencyKeyHeader} header must not contain control characters.";
        }
        else
        {
            key = trimmed;
        }

        return error is null;
    }

    // Bind the caller's key to its tenant and principal, so one caller's key can never resolve
    // another caller's durable invocation or sealed proposal.
    private static string ScopeIdempotencyKey(string key, string? tenantId, string? principalId)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{tenantId ?? "<default>"}:{principalId ?? "<anonymous>"}:{key}")));

    private static IResult BadRequest(HttpContext context, string detail)
        => ProblemDetailsHelpers.CreateAdminProblem(
            context,
            StatusCodes.Status400BadRequest,
            ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
            detail);

    private static IResult NotFound(HttpContext context, string detail)
        => ProblemDetailsHelpers.CreateAdminProblem(
            context,
            StatusCodes.Status404NotFound,
            ProblemDetailsHelpers.GetTitle(StatusCodes.Status404NotFound),
            detail);

    private static void SetNoStore(HttpContext context)
        => context.Response.Headers.CacheControl = "no-store";
}

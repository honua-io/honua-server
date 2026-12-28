// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Exceptions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Microsoft.Extensions.Options;
using OperatorAccessDecision = Honua.Core.Features.Security.Abstractions.AccessDecision;

namespace Honua.Server.Features.Admin;

internal static class FolderMutationService
{
    private const int MaxSaveAttempts = 5;

    internal const string UnscopedFolderForbiddenDetail =
        "Platform administrator authorization is required for unscoped folder operations.";

    private static readonly FolderMutationFailure UnscopedFolderForbidden =
        new(StatusCodes.Status403Forbidden, UnscopedFolderForbiddenDetail);

    internal static bool IsUnscopedFolderAuthorized(IServiceProvider services, ClaimsPrincipal principal)
    {
        var tenantOptions = services.GetService<IOptions<TenantContextOptions>>()?.Value;
        return PlatformAdminAuthorization.IsAuthorized(principal, tenantOptions);
    }

    internal static async Task<FolderExecutionResult> ExecuteAsync(
        FolderMutationExecution execution, CancellationToken cancellationToken = default)
    {
        var services = execution.Services;
        var tenant = services.GetService<ITenantContext>()?.TenantId;
        var folderTenant = execution.Namespace is null ? null : MetadataV2ServicePaths.NormalizeTenant(tenant);
        if (!LayerPublicationNamespace.IsValid(execution.Namespace) || (execution.Namespace is not null && folderTenant is null))
            return new(null, null, new FolderExecutionFailure.Mutation(new(400, "Invalid namespace or unresolved tenant.")));
        var principal = execution.Principal;
        FolderReplayAuthority? replay = null;
        if (execution.Replay is not null || execution.OperationReplay is not null ||
            principal.IsInRole(AdminApiKeyPermission.ApprovedOperationRole))
        {
            replay = await AuthorizeReplayAsync(execution, tenant, cancellationToken).ConfigureAwait(false);
            if (replay is null) return new(null, null, new FolderExecutionFailure.Replay());
        }
        var operatorPrincipal = replay?.OperatorPrincipal ?? principal;
        if (folderTenant is null && !IsUnscopedFolderAuthorized(services, operatorPrincipal))
            return new(null, null, new FolderExecutionFailure.Mutation(UnscopedFolderForbidden));
        var operatorFailure = await AuthorizeOperatorAsync(operatorPrincipal, services, cancellationToken).ConfigureAwait(false);
        if (operatorFailure is not null) return new(null, null, operatorFailure);
        if (string.IsNullOrWhiteSpace(execution.ExpectedEtag))
            return new(null, null, new FolderExecutionFailure.Mutation(FolderMutationFailure.MissingPrecondition));
        var store = services.GetService<IMetadataV2GraphStore>();
        if (store is null) return new(null, null, new FolderExecutionFailure.Mutation(FolderMutationFailure.ReadOnlyCatalog));
        try
        {
            return await ApplyAndSaveAsync(execution, replay, cancellationToken).ConfigureAwait(false);
        }
        catch (ServiceUnavailableException)
        {
            return new(null, null, new FolderExecutionFailure.Mutation(
                new(503, "Folder mutation dependencies are temporarily unavailable. Retry when service is restored.")));
        }
        catch (Exception exception) when (FolderMutationFailure.Handles(exception))
        {
            var refusal = FolderMutationFailure.From(exception);
            return new(null, null, new FolderExecutionFailure.Mutation(
                refusal == FolderMutationFailure.SnapshotChanged ? SnapshotChanged(replay) : refusal));
        }
    }

    private static bool IsEtagMismatch(Exception exception)
        => exception is MetadataV2GraphConcurrencyException ||
           (exception is InvalidOperationException && exception.Message.Contains("etag mismatch", StringComparison.OrdinalIgnoreCase));

    private static FolderMutationFailure SnapshotChanged(FolderReplayAuthority? replay)
        => replay is null ? FolderMutationFailure.SnapshotChanged : FolderMutationFailure.ApprovalSnapshotChanged;

    private static async Task<FolderExecutionFailure?> AuthorizeOperatorAsync(
        ClaimsPrincipal principal, IServiceProvider services, CancellationToken cancellationToken)
    {
        var gate = services.GetRequiredService<OperatorApprovalGate>();
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Catalog,
            Operation = OperatorOperation.Publish
        };
        var access = await gate.CheckAuthorizationAsync(principal, request, cancellationToken).ConfigureAwait(false);
        if (!access.IsAllowed) return new FolderExecutionFailure.Authorization(access);
        var approval = gate.CheckApproval(principal, request);
        return approval.IsRequired ? new FolderExecutionFailure.Approval(approval) : null;
    }

    private static async Task<FolderExecutionResult> ApplyAndSaveAsync(
        FolderMutationExecution execution, FolderReplayAuthority? replay, CancellationToken cancellationToken)
    {
        var services = execution.Services;
        var tenant = services.GetService<ITenantContext>()?.TenantId;
        var folderTenant = execution.Namespace is null ? null : MetadataV2ServicePaths.NormalizeTenant(tenant);
        var operatorPrincipal = replay?.OperatorPrincipal ?? execution.Principal;
        var store = services.GetRequiredService<IMetadataV2GraphStore>();
        var current = await ResolveRequesterAsync(execution, replay, cancellationToken).ConfigureAwait(false);
        if (current.Failure is not null) return new(null, null, new FolderExecutionFailure.Mutation(current.Failure));
        var requester = current.Requester!;
        if (folderTenant is null && (!IsUnscopedFolderAuthorized(services, operatorPrincipal) || !IsUnscopedFolderAuthorized(services, requester)))
            return new(null, null, new FolderExecutionFailure.Mutation(UnscopedFolderForbidden));
        for (var attempt = 1; ; attempt++)
        {
            var snapshot = await store.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            if (!FolderCatalogPrecondition.Matches(snapshot.Graph, execution.ExpectedEtag))
                return new(null, null, new FolderExecutionFailure.Mutation(SnapshotChanged(replay)));
            var attempted = await AuthorizeAndSaveAsync(new FolderSaveAttempt(execution, snapshot, requester)
            {
                OperatorPrincipal = operatorPrincipal,
                FolderTenant = folderTenant,
                IsReplay = replay is not null,
                SealedServiceIds = replay?.Proposal.Plan.FolderAuthorization?.ServiceIds
            }, attempt, cancellationToken).ConfigureAwait(false);
            if (attempted is not null) return attempted;
        }
    }

    private static async Task<FolderExecutionResult?> AuthorizeAndSaveAsync(
        FolderSaveAttempt save, int attempt, CancellationToken cancellationToken)
    {
        var (execution, snapshot, requester) = save;
        var services = execution.Services;
        var tenant = services.GetService<ITenantContext>()?.TenantId;
        var mutation = execution.Command.Apply(snapshot.Graph, save.FolderTenant);
        if (!AffectsOnlySealedServices(save, mutation))
            return new(null, null, new FolderExecutionFailure.Mutation(FolderMutationFailure.RequesterAuthorizationChanged));
        var authorization = await FolderServiceAuthorization.EvaluateAsync(new FolderAuthorizationContext
        {
            Original = snapshot.Graph,
            Mutation = mutation,
            Services = services,
            OperatorPrincipal = save.OperatorPrincipal,
            FolderTenant = save.FolderTenant,
            RequesterAccess = new ServiceAccessContext
            {
                Services = services,
                Principal = requester,
                TenantId = tenant,
                Operation = AuthorizationOperation.Admin,
                RequestCache = save.IsReplay ? null : execution.RequestCache
            }
        }, cancellationToken).ConfigureAwait(false);
        if (authorization.Failure is not null)
            return new(null, mutation, new FolderExecutionFailure.AffectedServices(authorization));
        MetadataV2GraphSnapshot saved;
        try
        {
            saved = await services.GetRequiredService<IMetadataV2GraphStore>()
                .SaveAsync(mutation.Graph, snapshot.Etag, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsEtagMismatch(exception) && attempt < MaxSaveAttempts)
        {
            return null;
        }
        AuditMutation(execution, saved);
        return new(saved, mutation, null) { Authorization = authorization, Namespace = execution.Namespace };
    }

    private static bool AffectsOnlySealedServices(FolderSaveAttempt save, FolderMutation mutation)
        => save.SealedServiceIds is not { } sealedServiceIds ||
            mutation.AffectedServices(save.Snapshot.Graph).Select(service => service.Metadata.Id).Order(StringComparer.Ordinal)
                .SequenceEqual(sealedServiceIds, StringComparer.Ordinal);

    internal static async Task<FolderExecutionFailure?> AuthorizeObservationAsync(
        FolderMutationExecution execution, MetadataV2Graph graph, CancellationToken cancellationToken = default)
    {
        var services = execution.Services;
        var tenant = services.GetService<ITenantContext>()?.TenantId;
        var folderTenant = execution.Namespace is null ? null : MetadataV2ServicePaths.NormalizeTenant(tenant);
        if (!LayerPublicationNamespace.IsValid(execution.Namespace) || (execution.Namespace is not null && folderTenant is null))
            return new FolderExecutionFailure.Mutation(new(400, "Invalid namespace or unresolved tenant."));
        if (folderTenant is null && !IsUnscopedFolderAuthorized(services, execution.Principal))
            return new FolderExecutionFailure.Mutation(UnscopedFolderForbidden);
        var operatorFailure = await AuthorizeOperatorAsync(execution.Principal, services, cancellationToken).ConfigureAwait(false);
        if (operatorFailure is not null) return operatorFailure;
        var scope = new ObservationScope(execution, graph, folderTenant);
        if (execution.Command is FolderMutationCommand.Restore restore)
        {
            return await AuthorizeRestoreObservationAsync(scope, restore, cancellationToken).ConfigureAwait(false);
        }
        FolderMutation mutation;
        try { mutation = execution.Command.Apply(graph, folderTenant); }
        catch (Exception exception) when (FolderMutationFailure.Handles(exception))
        {
            return new FolderExecutionFailure.Mutation(FolderMutationFailure.From(exception));
        }
        return await EvaluateObservationAuthorizationAsync(scope, mutation, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<FolderExecutionFailure?> AuthorizeRestoreObservationAsync(
        ObservationScope scope,
        FolderMutationCommand.Restore restore,
        CancellationToken cancellationToken)
    {
        if (restore.Assignments.Count == 0)
            return new FolderExecutionFailure.Mutation(new(400, "A service move restore requires the recorded prior assignments."));
        var assignmentIds = restore.Assignments.Select(item => item.ServiceId).ToHashSet(StringComparer.Ordinal);
        var matchedServices = scope.Graph.Services
            .Where(service => assignmentIds.Contains(service.Metadata.Id)
                || (string.Equals(service.Metadata.Name, restore.ServiceName, StringComparison.OrdinalIgnoreCase)
                    && MetadataV2ServicePaths.SameTenant(service.Metadata.Tenant, scope.FolderTenant)))
            .ToArray();
        if (matchedServices.Length > 0)
        {
            var mutation = new FolderMutation(scope.Graph, null)
            {
                ServiceIds = matchedServices.Select(service => service.Metadata.Id).ToArray(),
                MovedServiceName = restore.ServiceName
            };
            var denied = await EvaluateObservationAuthorizationAsync(scope, mutation, cancellationToken).ConfigureAwait(false);
            if (denied is not null) return denied;
        }
        if (!matchedServices.Any(service => string.Equals(service.Metadata.Name, restore.ServiceName, StringComparison.OrdinalIgnoreCase)))
        {
            var gate = scope.Execution.Services.GetRequiredService<OperatorApprovalGate>();
            var decision = await gate.CheckAuthorizationAsync(scope.Execution.Principal, new OperatorAuthorizationRequest
            {
                ResourceType = OperatorResourceType.PublishedService,
                Operation = OperatorOperation.Update,
                ResourceId = restore.ServiceName
            }, cancellationToken).ConfigureAwait(false);
            if (!decision.IsAllowed) return new FolderExecutionFailure.Authorization(decision);
        }
        return null;
    }

    private static async Task<FolderExecutionFailure?> EvaluateObservationAuthorizationAsync(
        ObservationScope scope,
        FolderMutation mutation,
        CancellationToken cancellationToken)
    {
        var authorization = await FolderServiceAuthorization.EvaluateAsync(new FolderAuthorizationContext
        {
            Original = scope.Graph,
            Mutation = mutation,
            Services = scope.Execution.Services,
            OperatorPrincipal = scope.Execution.Principal,
            FolderTenant = scope.FolderTenant,
            RequesterAccess = new ServiceAccessContext
            {
                Services = scope.Execution.Services,
                Principal = scope.Execution.Principal,
                TenantId = scope.Tenant,
                Operation = AuthorizationOperation.Admin,
                RequestCache = scope.Execution.RequestCache
            }
        }, cancellationToken).ConfigureAwait(false);
        return authorization.Failure is null ? null : new FolderExecutionFailure.AffectedServices(authorization);
    }

    private readonly record struct ObservationScope(
        FolderMutationExecution Execution,
        MetadataV2Graph Graph,
        string? FolderTenant)
    {
        public string? Tenant => Execution.Services.GetService<ITenantContext>()?.TenantId;
    }

    private static async Task<FolderRequesterCheck> ResolveRequesterAsync(
        FolderMutationExecution execution, FolderReplayAuthority? replay, CancellationToken cancellationToken)
        => replay is null
            ? new(execution.Principal, null)
            : await FolderApprovalAuthorization.ResolveCurrentRequesterAsync(replay.Proposal, execution.Services, cancellationToken).ConfigureAwait(false);

    private static void AuditMutation(FolderMutationExecution execution, MetadataV2GraphSnapshot saved)
    {
        var logger = execution.Services.GetService<ILoggerFactory>()?.CreateLogger("FolderMutations")
            ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        FolderAuditLog.Mutated(logger, execution.Command.OperationId, saved.Graph.Revision);
    }

    private static async Task<FolderReplayAuthority?> AuthorizeReplayAsync(
        FolderMutationExecution execution, string? tenant, CancellationToken cancellationToken)
    {
        FolderReplayAuthority? replay;
        if (execution.OperationReplay is { } operation)
        {
            if (execution.Replay is not null || operation.Request.DryRun ||
                operation.Request.OperationId != execution.Command.OperationId ||
                !MetadataV2ServicePaths.SameTenant(operation.Context.TenantId, tenant) ||
                operation.Context.SchemaName != execution.Services.GetService<ISchemaContext>()?.CurrentSchema)
                return null;
            replay = await FolderReplayAuthority.AuthorizeOperationAsync(operation, execution.Services, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            if (execution.Replay is not { } admission || !ReferenceEquals(execution.Principal, admission.Principal) ||
                admission.OperationId != execution.Command.OperationId || !MetadataV2ServicePaths.SameTenant(admission.TenantId, tenant))
                return null;
            replay = await FolderReplayAuthority.AuthorizeAsync(admission, execution.Services, cancellationToken).ConfigureAwait(false);
        }
        return replay is not null && replay.MatchesExecution(new FolderReplayExecution
        {
            Command = execution.Command,
            ExpectedEtag = execution.ExpectedEtag ?? string.Empty,
            Namespace = execution.Namespace,
            SchemaName = execution.Services.GetService<ISchemaContext>()?.CurrentSchema
        }) ? replay : null;
    }

}

internal sealed record FolderMutationExecution
{
    public required IServiceProvider Services { get; init; }
    public required ClaimsPrincipal Principal { get; init; }
    public required FolderMutationCommand Command { get; init; }
    public string? ExpectedEtag { get; init; }
    public string? Namespace { get; init; }
    public FolderReplayAdmission? Replay { get; init; }
    public FolderOperationReplayAdmission? OperationReplay { get; init; }
    public IDictionary<object, object?>? RequestCache { get; init; }
}

internal sealed record FolderSaveAttempt(
    FolderMutationExecution Execution, MetadataV2GraphSnapshot Snapshot, ClaimsPrincipal Requester)
{
    public required ClaimsPrincipal OperatorPrincipal { get; init; }
    public string? FolderTenant { get; init; }
    public IReadOnlyList<string>? SealedServiceIds { get; init; }
    public bool IsReplay { get; init; }
}

internal sealed record FolderExecutionResult(MetadataV2GraphSnapshot? Saved, FolderMutation? Mutation,
    FolderExecutionFailure? Failure)
{
    internal FolderAuthorizationResult? Authorization { get; init; }
    internal string? Namespace { get; init; }
}

internal abstract record FolderExecutionFailure
{
    internal sealed record Replay : FolderExecutionFailure;
    internal sealed record Authorization(OperatorAccessDecision Decision) : FolderExecutionFailure;
    internal sealed record Approval(ApprovalRequirement Requirement) : FolderExecutionFailure;
    internal sealed record Mutation(FolderMutationFailure Refusal) : FolderExecutionFailure;
    internal sealed record AffectedServices(FolderAuthorizationResult Result) : FolderExecutionFailure;
}

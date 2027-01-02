// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.ControlPlane;
using Honua.ControlPlane.Executors;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.ControlPlane.Restore;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Services;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Operations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Http;

namespace Honua.Infrastructure.Monitoring;

internal sealed class McpPlatformOpsReader(
    IOptionsMonitor<ControlPlaneOptions> controlPlaneOptions,
    DeployWorkflowService deployWorkflowService,
    IAuthorizationService authorization,
    IOperatorScopeAuthorizer scopeAuthorizer,
    IServiceProvider services) : IMcpPlatformOpsReader
{
    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 200;
    private const string AgentActorPrefix = "agent:";

    private readonly IOptionsMonitor<ControlPlaneOptions> _controlPlaneOptions = controlPlaneOptions;
    private readonly DeployWorkflowService _deployWorkflowService = deployWorkflowService;
    private readonly IAuthorizationService _authorization = authorization;
    private readonly IOperatorScopeAuthorizer _scopeAuthorizer = scopeAuthorizer;
    private readonly IServiceProvider _services = services;

    public async Task<JsonElement> GetPlatformReleaseStatusAsync(
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        await EnsureOpsReadAsync(principal, cancellationToken).ConfigureAwait(false);

        var observer = _services.GetService<IManagedComposeObserver>();
        var targets = observer is null ? [] : await observer.ReadAsync(cancellationToken).ConfigureAwait(false);
        var response = ManagedComposeObserver.ProjectRelease(_controlPlaneOptions.CurrentValue, targets,
            evaluatedAt: (_services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow());

        return Serialize(response, DeployControlJsonContext.Default.DeployPreflightPlatformRelease);
    }

    public async Task<JsonElement> GetDeployOperationsAsync(
        ClaimsPrincipal principal,
        McpDeployOperationsArgument argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(argument);
        await EnsureOpsReadAsync(principal, cancellationToken).ConfigureAwait(false);

        // Same redaction as the REST reads.
        var redactRecoveryGrantIdentity = DeployControlEndpoints.ShouldRedactRecoveryGrantIdentity(
            principal, _services.GetService<IOptions<TenantContextOptions>>()?.Value);

        var operationId = Clean(argument.OperationId);
        if (operationId is not null)
        {
            var operation = await _deployWorkflowService.GetAsync(operationId, cancellationToken).ConfigureAwait(false)
                ?? throw new GeoprocessingNotFoundException($"Deploy operation '{operationId}' was not found.");

            var response = new DeployOperationListResponse
            {
                Items = [DeployControlEndpoints.MapOperationResponse(operation, redactRecoveryGrantIdentity)],
                Page = 1,
                PageSize = 1,
                TotalCount = 1,
                HasMore = false,
                EvidencePosture = DeployControlEndpoints.BuildDeployOperationsPosture([operation.UpdatedAt], 1, 1, false),
            };

            return Serialize(response, DeployControlJsonContext.Default.DeployOperationListResponse);
        }

        var status = McpOpsReaderHelpers.ParseOptionalEnum<WorkflowOperationStatus>(argument.Status, "status");
        var kind = McpOpsReaderHelpers.ParseOptionalEnum<WorkflowOperationKind>(argument.Kind, "kind");
        var page = Math.Max(1, argument.Page ?? 1);
        var pageSize = ClampPageSize(argument.PageSize);

        var result = await _deployWorkflowService
            .ListDeployOperationsAsync(status, kind, page, pageSize, cancellationToken)
            .ConfigureAwait(false);

        var list = new DeployOperationListResponse
        {
            Items = result.Items.Select(item => DeployControlEndpoints.MapOperationResponse(item, redactRecoveryGrantIdentity)).ToArray(),
            Page = result.Page,
            PageSize = result.PageSize,
            TotalCount = result.TotalCount,
            HasMore = result.HasMore,
            EvidencePosture = DeployControlEndpoints.BuildDeployOperationsPosture(result.Items.Select(item => item.UpdatedAt), result.Page, result.PageSize, result.HasMore, result.IsTruncated),
        };

        return Serialize(list, DeployControlJsonContext.Default.DeployOperationListResponse);
    }

    public async Task<McpSupportedOperationKindsOutput> GetSupportedOperationKindsAsync(
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        await EnsureOpsReadAsync(principal, cancellationToken).ConfigureAwait(false);

        var catalog = _services.GetService<IOperationExecutorCatalog>();
        return new McpSupportedOperationKindsOutput
        {
            SupportedKinds = catalog?.SupportedKinds
                .Select(kind => kind.ToString())
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray() ?? []
        };
    }

    public async Task<McpProposeOperationOutput> ProposeRollbackAsync(
        ClaimsPrincipal principal,
        McpProposeRollbackArgument argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(argument);

        await EnsureMutationAuthorizedAsync(principal, OperatorResourceType.Deployment, OperatorOperation.Rollback, cancellationToken).ConfigureAwait(false);
        EnsurePlatformDeployAuthority(principal, OperatorOperation.Rollback);

        var targetId = Clean(argument.TargetId);
        if (targetId is null)
        {
            throw new GeoprocessingValidationException("'targetId' is required.");
        }

        var selection = await ResolveRollbackRevisionAsync(
                targetId,
                Clean(argument.ToRevision),
                cancellationToken)
            .ConfigureAwait(false);

        var backupId = Clean(argument.BackupId);
        var isLocal = _controlPlaneOptions.CurrentValue.DeployTargets.Any(target =>
            target.TargetKind == DeployTargetKind.LocalCompose && string.Equals(target.TargetId, targetId, StringComparison.Ordinal));
        if (isLocal && backupId is null)
        {
            var compose = _services.GetService<IComposeExecutorClient>();
            var preview = compose is null ? null : await compose.ExecuteAsync(new ComposeExecutorRequest
            {
                Op = "plan-rollback",
                Image = selection.DesiredRevision,
                RequestId = "rollback-proposal"
            }, cancellationToken).ConfigureAwait(false);
            if (preview is not { Ok: true, ReadbackComplete: true } || string.IsNullOrWhiteSpace(preview.BackupId))
                return new McpProposeOperationOutput
                {
                    Outcome = "Blocked",
                    SupportedKinds = ResolveSupportedKinds(),
                    Message = preview?.Code ?? PreMigrationRestoreCodes.TransportUnavailable
                };
            backupId = preview.BackupId;
        }

        var payload = new DeployExecutionPayload
        {
            TargetId = targetId,
            DesiredRevision = selection.DesiredRevision,
            CurrentRevision = selection.CurrentRevision,
            ParameterOverrides = argument.ParameterOverrides,
            Rollback = true,
            BackupId = backupId,
        }.Serialize();

        return await SealProposalAsync(principal, OperationClass.Deploy, payload,
            string.IsNullOrWhiteSpace(argument.Reason) ? $"Propose rollback of deploy target '{targetId}' to prior revision '{selection.DesiredRevision}'." : argument.Reason,
            Clean(argument.IdempotencyKey) ?? $"rollback:{targetId}:{selection.DesiredRevision}", cancellationToken,
            actionDiscriminator: "deploy.rollback").ConfigureAwait(false);
    }

    public async Task<McpProposeOperationOutput> ProposeFindingAsync(ClaimsPrincipal principal, McpProposeFindingArgument argument, CancellationToken cancellationToken)
    {
        await EnsureMutationAuthorizedAsync(principal, OperatorResourceType.Deployment, OperatorOperation.Publish, cancellationToken).ConfigureAwait(false);
        EnsurePlatformDeployAuthority(principal, OperatorOperation.Publish);
        var findingId = Clean(argument.FindingId) ?? throw new GeoprocessingValidationException("'findingId' is required.");
        var evaluation = await _services.GetRequiredService<IOpsFindingsEvidenceSource>()
            .EvaluateWithEvidenceAsync(cancellationToken).ConfigureAwait(false);
        var finding = evaluation.Findings
            .FirstOrDefault(candidate => string.Equals(candidate.Id, findingId, StringComparison.Ordinal));
        var action = finding?.RecommendedAction ?? throw new GeoprocessingNotFoundException($"Finding '{findingId}' was not found or has no recommended action.");
        ValidateCandidate(finding, Clean(argument.CandidateId));
        if (!OpsFindingEvidenceMap.TryGetActionableRequiredSources(evaluation, finding, out var requiredSources))
            throw new GeoprocessingPreconditionFailedException(EvidenceNotActionableMessage(evaluation, finding));
        return await SealProposalAsync(principal, action.Kind, action.ExecutionPayload, action.Reason, findingId,
            cancellationToken, action.ActionDiscriminator, new OperationGatewayAutonomyContext
            {
                FindingId = finding.Id,
                Rule = finding.Rule,
                ActionDiscriminator = action.ActionDiscriminator,
                ActionMarkedAutoSafe = action.AutoSafe,
                BlastRadius = Math.Max(1, action.BlastRadius),
                EvidenceRefs = finding.EvidenceRefs.Concat(requiredSources
                    .OrderBy(source => source.SourceId, StringComparer.Ordinal)
                    .Select(source => $"evidence:{source.SourceId}:{source.ObservedAt:O}:{source.Completeness}")).ToArray(),
            }).ConfigureAwait(false);
    }

    internal static string EvidenceNotActionableMessage(OpsFindingsEvaluation evaluation, OpsFinding finding)
    {
        var missing = OpsFindingEvidenceMap.RequiredSourceIds(finding)
            .Where(sourceId => !evaluation.Posture.Sources.Any(source =>
                string.Equals(source.SourceId, sourceId, StringComparison.Ordinal) && EvidencePostureFactory.IsActionable(source)))
            .OrderBy(sourceId => sourceId, StringComparer.Ordinal);
        return $"No proposal was filed: the evidence this finding depends on is missing, stale or incomplete ({string.Join(", ", missing)}). "
            + $"Call {OpsFindingsTool.ToolName} again after the next complete observation of that evidence, then propose the finding.";
    }

    // The caller names the target it read, so a finding that has moved to another target is not proposed by mistake.
    internal static void ValidateCandidate(OpsFinding finding, string? candidateId)
    {
        if (finding.Subject.TargetId is not { } targetId)
        {
            if (candidateId is not null)
                throw new GeoprocessingValidationException($"Finding '{finding.Id}' has no subject.targetId. Send 'findingId' without 'candidateId'.");
            return;
        }

        if (!string.Equals(targetId, candidateId, StringComparison.Ordinal))
            throw new GeoprocessingValidationException($"'candidateId' must be '{targetId}', the subject.targetId of finding '{finding.Id}'.");
        if (BoundActionTarget(finding.RecommendedAction!) is { IsBound: true } bound && !string.Equals(bound.TargetId, targetId, StringComparison.Ordinal))
            throw new GeoprocessingValidationException($"The recommended action of finding '{finding.Id}' acts on another target. Call {OpsFindingsTool.ToolName} again.");
    }

    private static (bool IsBound, string? TargetId) BoundActionTarget(OpsFindingRecommendedAction action)
    {
        if (action.Kind == OperationClass.Deploy)
        {
            return (true, DeployExecutionPayload.Parse(action.ExecutionPayload)?.TargetId);
        }

        return action.Kind == OperationClass.AdminConfigChange
            && OpsActionRequest.Parse(action.ExecutionPayload) is { Name: OpsActionNames.ComposeRestartService } restart
            ? (true, restart.Target)
            : default;
    }

    public async Task<McpProposeOperationOutput> ProposeDeployPlanAsync(ClaimsPrincipal principal, McpDeployPlanArgument argument, CancellationToken cancellationToken)
    {
        await EnsureMutationAuthorizedAsync(principal, OperatorResourceType.Deployment, OperatorOperation.Publish, cancellationToken).ConfigureAwait(false);
        EnsurePlatformDeployAuthority(principal, OperatorOperation.Publish);
        var targetId = Clean(argument.TargetId) ?? throw new GeoprocessingValidationException("'targetId' is required.");
        var desiredRevision = Clean(argument.DesiredRevision) ?? throw new GeoprocessingValidationException("'desiredRevision' is required.");
        var plan = await _deployWorkflowService.PlanAsync(targetId, desiredRevision, Clean(argument.CurrentRevision), null, principal, cancellationToken).ConfigureAwait(false)
            ?? throw new GeoprocessingNotFoundException($"Deploy target '{targetId}' was not found.");
        return new McpProposeOperationOutput
        {
            Outcome = "planned",
            RequiresApproval = false,
            Result = Serialize(DeployControlEndpoints.MapPlanResponse(plan), DeployControlJsonContext.Default.DeployPlanResponse),
        };
    }

    public async Task<McpProposeOperationOutput> ProposeDeployOperationAsync(ClaimsPrincipal principal, McpDeployMutationArgument argument, CancellationToken cancellationToken)
        => await ProposeDeployAsync(principal, argument, "deploy-operation", cancellationToken).ConfigureAwait(false);

    public async Task<McpProposeOperationOutput> ProposeMetadataReleaseAsync(ClaimsPrincipal principal, McpMetadataReleaseMutationArgument argument, CancellationToken cancellationToken)
    {
        await EnsureMutationAuthorizedAsync(principal, OperatorResourceType.Deployment, OperatorOperation.Publish, cancellationToken).ConfigureAwait(false);
        EnsurePlatformDeployAuthority(principal, OperatorOperation.Publish);
        var newFieldName = Clean(argument.NewFieldName) ?? throw new GeoprocessingValidationException("'newFieldName' is required.");
        var dataPopulateWorkloadId = Clean(argument.DataPopulateWorkloadId);
        var payload = new MetadataReleaseExecutionPayload
        {
            PackageId = Clean(argument.PackageId) ?? throw new GeoprocessingValidationException("'packageId' is required."),
            TargetEnvironment = Clean(argument.TargetEnvironment) ?? throw new GeoprocessingValidationException("'targetEnvironment' is required."),
            ResourceSemanticId = Clean(argument.ResourceSemanticId) ?? throw new GeoprocessingValidationException("'resourceSemanticId' is required."),
            NewFieldName = newFieldName,
            NewFieldType = Clean(argument.NewFieldType),
            DataPopulateWorkloadId = dataPopulateWorkloadId,
            // The tool's contract limits the workload to the new field, the only one a release may populate.
            DataPopulateFields = dataPopulateWorkloadId is null ? [] : [newFieldName],
            ScriptId = Clean(argument.ScriptId),
        };
        var serialized = JsonSerializer.Serialize(payload, MetadataReleaseExecutionPayloadJsonContext.Default.MetadataReleaseExecutionPayload);
        return await SealProposalAsync(principal, OperationClass.MetadataRelease, serialized,
            Clean(argument.Reason) ?? $"Propose metadata release '{payload.PackageId}'.",
            Clean(argument.IdempotencyKey) ?? $"metadata-release:{payload.PackageId}:{payload.TargetEnvironment}", cancellationToken).ConfigureAwait(false);
    }

    public async Task<McpProposeOperationOutput> ProposePlatformReleaseConvergenceAsync(ClaimsPrincipal principal, McpPlatformReleaseConvergenceArgument argument, CancellationToken cancellationToken)
    {
        await EnsureMutationAuthorizedAsync(principal, OperatorResourceType.Deployment, OperatorOperation.Publish, cancellationToken).ConfigureAwait(false);
        EnsurePlatformDeployAuthority(principal, OperatorOperation.Publish);
        var options = _controlPlaneOptions.CurrentValue;
        var release = options.PlatformRelease.ToDefinition() ?? throw new GeoprocessingPreconditionFailedException("A platform release is not declared.");
        var desiredRevision = Clean(release.ServingArtifactReference) ?? throw new GeoprocessingPreconditionFailedException("The platform release has no serving artifact.");
        var targetVersion = Clean(argument.TargetVersion);
        if (targetVersion is not null && !PlatformReleaseVersion.Matches(release.Version, targetVersion))
        {
            // R13 "minimum honest" update path: the server converges only to the release declared in
            // ControlPlane:PlatformRelease (written from the signed release lock by the provisioning
            // executor). A different requested release is a typed rejection, never a sealed proposal.
            return new McpProposeOperationOutput
            {
                Outcome = "rejected",
                Code = PlatformReleaseVersionMismatch.Code,
                DeclaredVersion = release.Version,
                TargetVersion = targetVersion,
                ServingArtifactReference = desiredRevision,
                IsCoVersioned = PlatformReleaseSkewProjector.Build(options).IsCoVersioned,
                SupportedKinds = ResolveSupportedKinds(),
                Message = PlatformReleaseVersionMismatch.Describe(targetVersion, release.Version),
            };
        }

        var targets = options.DeployTargets.Where(candidate => !string.IsNullOrWhiteSpace(candidate.TargetId)).ToArray();
        if (targets.Length == 0) throw new GeoprocessingPreconditionFailedException("No serving deploy target is configured.");
        var contractApproval = ContractApprovalParameters(argument.ContractApproval);
        var observer = _services.GetService<IManagedComposeObserver>();
        var liveTargets = observer is null ? [] : await observer.ReadAsync(cancellationToken).ConfigureAwait(false);
        var outcomes = new List<McpConvergenceTargetOutput>();
        foreach (var target in targets)
        {
            if (!string.IsNullOrWhiteSpace(target.ArtifactReference) && !string.Equals(target.ArtifactReference, desiredRevision, StringComparison.Ordinal))
            {
                outcomes.Add(new() { TargetId = target.TargetId, Outcome = PlatformConvergenceOutcome.SkippedPinned, Message = "Target pins an explicit artifact that diverges from the release." });
                continue;
            }
            if (contractApproval is not null && target.TargetKind != DeployTargetKind.LocalCompose)
            {
                outcomes.Add(new() { TargetId = target.TargetId, Outcome = "blocked", Message = "A contract migration approval applies only to Compose targets." });
                continue;
            }
            var liveTarget = liveTargets.SingleOrDefault(live => live.TargetId == target.TargetId);
            WorkflowOperationRecord? lastDeployment = null;
            if (target.TargetKind != DeployTargetKind.LocalCompose)
                lastDeployment = await _deployWorkflowService.GetMostRecentSucceededDeployAsync(target.TargetId, cancellationToken).ConfigureAwait(false);
            var lastApplied = target.TargetKind == DeployTargetKind.LocalCompose
                ? liveTarget?.RunningImage
                : lastDeployment?.Deploy?.DesiredRevision;
            if (string.Equals(lastApplied, desiredRevision, StringComparison.Ordinal))
            {
                outcomes.Add(new() { TargetId = target.TargetId, Outcome = PlatformConvergenceOutcome.AlreadyConverged });
                continue;
            }
            var payload = new DeployExecutionPayload { TargetId = target.TargetId, DesiredRevision = desiredRevision, ParameterOverrides = contractApproval }.Serialize();
            var requestedKey = Clean(argument.IdempotencyKey);
            string? defaultKey = null;
            if (requestedKey is null)
            {
                if (target.TargetKind == DeployTargetKind.LocalCompose)
                    lastDeployment = await _deployWorkflowService.GetMostRecentSucceededDeployAsync(target.TargetId, cancellationToken).ConfigureAwait(false);
                defaultKey = await PlatformConvergenceKey.ResolveAsync(_deployWorkflowService, release.Version, target.TargetId,
                    target.TargetKind, liveTarget?.ServingIncarnation, lastDeployment, cancellationToken).ConfigureAwait(false);
                if (defaultKey is null)
                {
                    outcomes.Add(new() { TargetId = target.TargetId, Outcome = "blocked", Message = "The restore has not completed successfully." });
                    continue;
                }
            }
            var proposal = await SealProposalAsync(principal, OperationClass.Deploy, payload,
                Clean(argument.Reason) ?? $"Converge serving targets to platform release {release.Version}.",
                ConvergenceIdempotencyKey(requestedKey is null ? defaultKey! : $"{requestedKey}:{target.TargetId}", contractApproval),
                cancellationToken).ConfigureAwait(false);
            outcomes.Add(new() { TargetId = target.TargetId, Outcome = proposal.Outcome, ProposalId = proposal.ProposalId, Message = proposal.Message });
        }
        var (outcome, message) = PlatformConvergenceOutcome.Of(outcomes);
        return new McpProposeOperationOutput
        {
            Outcome = outcome,
            Message = message,
            RequiresApproval = outcomes.Any(item => item.ProposalId is not null),
            Targets = outcomes.ToArray(),
            SupportedKinds = ResolveSupportedKinds()
        };
    }

    // The listed scripts and nonce become deploy parameters the sealed proposal shows its approver;
    // the Compose executor applies them only if they are exactly the candidate's pending contract plan.
    private static Dictionary<string, string>? ContractApprovalParameters(McpContractApprovalArgument? approval)
    {
        if (approval is null) return null;
        var scripts = (approval.Scripts ?? []).Select(script => script?.Trim() ?? string.Empty).ToArray();
        var nonce = approval.Nonce?.Trim();
        if (!ComposeContractApproval.IsWellFormedNonce(nonce) || !ComposeContractApproval.AreWellFormedScripts(scripts))
            throw new GeoprocessingValidationException(
                "'contractApproval' needs the refused contract scripts and their approval nonce, exactly as the contract-approval-required refusal reported them.");
        return ComposeContractApproval.ToParameters(nonce!, scripts);
    }

    // A proposal for a contract plan is a different request from the convergence it follows, and a
    // different script list or nonce is a different plan that needs its own approval.
    private static string ConvergenceIdempotencyKey(string key, Dictionary<string, string>? contractApproval)
    {
        if (contractApproval is null) return key;
        var scripts = contractApproval[ComposeContractApproval.ScriptsParameterKey].Split(',').Order(StringComparer.Ordinal);
        var plan = contractApproval[ComposeContractApproval.NonceParameterKey].ToLowerInvariant() + "\n" + string.Join('\n', scripts);
        return $"{key}:contract:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plan)))[..32].ToLowerInvariant()}";
    }

    private async Task<McpProposeOperationOutput> ProposeDeployAsync(ClaimsPrincipal principal, McpDeployMutationArgument argument, string idempotencyPrefix, CancellationToken cancellationToken)
    {
        await EnsureMutationAuthorizedAsync(principal, OperatorResourceType.Deployment, OperatorOperation.Publish, cancellationToken).ConfigureAwait(false);
        EnsurePlatformDeployAuthority(principal, OperatorOperation.Publish);
        var targetId = Clean(argument.TargetId) ?? throw new GeoprocessingValidationException("'targetId' is required.");
        var desiredRevision = Clean(argument.DesiredRevision) ?? throw new GeoprocessingValidationException("'desiredRevision' is required.");
        var payload = new DeployExecutionPayload { TargetId = targetId, DesiredRevision = desiredRevision, CurrentRevision = Clean(argument.CurrentRevision) }.Serialize();
        return await SealProposalAsync(principal, OperationClass.Deploy, payload,
            Clean(argument.Reason) ?? $"Propose deploy of target '{targetId}' to '{desiredRevision}'.",
            Clean(argument.IdempotencyKey) ?? $"{idempotencyPrefix}:{targetId}:{desiredRevision}", cancellationToken).ConfigureAwait(false);
    }

    private async Task<McpProposeOperationOutput> SealProposalAsync(ClaimsPrincipal principal, OperationClass kind, string? payload, string? reason, string idempotencyKey, CancellationToken cancellationToken, string? actionDiscriminator = null, OperationGatewayAutonomyContext? autonomyContext = null)
    {
        var gateway = _services.GetService<IOperationGateway>();
        var envelopeFactory = _services.GetService<IOperationEnvelopeFactory>();
        if (gateway is null || envelopeFactory is null)
            return new McpProposeOperationOutput { Outcome = "unavailable", SupportedKinds = ResolveSupportedKinds(), Message = "The governed operation proposal runtime is unavailable." };

        var actor = McpAuthorizationHelper.ResolveActorId(principal);
        var scopeGoverned = OperatorScopeCatalog.IsScopeGoverned(principal);
        var scopes = OperatorScopeCatalog.CollectRecognizedScopes(principal).OrderBy(scope => scope, StringComparer.Ordinal).ToArray();
        var authorizationOutcome = scopeGoverned ? "admin-policy-and-oauth-scope-authorized" : "admin-policy-authorized";
        var context = new OperationPolicyContext
        {
            PrincipalId = actor,
            Roles = principal.FindAll(ClaimTypes.Role).Select(claim => claim.Value)
                .Append("agent").Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            IdempotencyKey = idempotencyKey,
            IdempotencyRequestHash = ComputeProposalRequestHash(new ProposalHashInput
            {
                Actor = actor,
                Kind = kind,
                Payload = payload,
                Reason = reason,
                ActionDiscriminator = actionDiscriminator,
            }),
            AuthorizationOutcome = authorizationOutcome,
            ScopeGoverned = scopeGoverned,
            RecognizedScopes = scopes,
        };
        EnsureScopesCoverReplay(context, new OperationGatewayRequest
        {
            Kind = kind,
            ActionDiscriminator = actionDiscriminator,
            ExecutionPayload = payload,
        });
        var accepted = autonomyContext is null
            ? await envelopeFactory.CreateAcceptedAsync(LegacyOperationIds.For(kind), context, cancellationToken).ConfigureAwait(false)
            : await new FindingInvocation(envelopeFactory).AcceptAsync(kind, context, cancellationToken).ConfigureAwait(false);
        if (accepted.Status == OperationHandleStatus.Failed || string.IsNullOrWhiteSpace(accepted.AuditId))
            return new McpProposeOperationOutput { Outcome = "Failed", SupportedKinds = ResolveSupportedKinds(), Message = accepted.Reason ?? "The proposal could not be durably accepted and audited." };

        var result = await gateway.CreateApprovalProposalAsync(accepted.OperationInstanceId, new OperationGatewayRequest
        {
            OperationInstanceId = accepted.OperationInstanceId,
            CorrelationId = accepted.CorrelationId,
            OperationId = LegacyOperationIds.For(kind),
            Kind = kind,
            ActionDiscriminator = actionDiscriminator,
            AutonomyContext = autonomyContext,
            RequestedBy = actor,
            RequestedByAgent = string.IsNullOrWhiteSpace(actor) ? $"{AgentActorPrefix}mcp" : $"{AgentActorPrefix}{actor}",
            Reason = reason,
            IdempotencyKey = idempotencyKey,
            ExecutionPayload = payload,
            ScopeGoverned = scopeGoverned,
            RecognizedScopes = scopes,
        }, cancellationToken).ConfigureAwait(false);
        return new McpProposeOperationOutput
        {
            Outcome = result.Outcome.ToString(),
            RequiresApproval = result.Outcome == OperationGatewayOutcome.ProposalCreated,
            ProposalId = result.ProposalId,
            ResourceUri = result.ProposalId is null ? null : McpResourceUris.ProposalUri(result.ProposalId),
            ExecutionOperationId = result.ExecutionOperationId,
            SupportedKinds = ResolveSupportedKinds(),
            Message = result.Message,
            BlockingReasons = result.BlockingReasons.Count == 0 ? null : result.BlockingReasons.ToArray(),
        };
    }

    // The approved replay is held to the caller's scopes, so a call they do not cover is refused before anyone is asked.
    private static void EnsureScopesCoverReplay(OperationPolicyContext context, OperationGatewayRequest gatewayRequest)
    {
        var replay = new OperationRequest { OperationId = LegacyOperationIds.For(gatewayRequest.Kind), GatewayRequest = gatewayRequest };
        if (OperationScopeMapping.ExceedsScopeAuthority(replay, context))
        {
            throw new GeoprocessingAuthorizationException(
                requiresAuthentication: false,
                "No proposal was filed: this change is outside the OAuth scopes the caller was granted.");
        }
    }

    private sealed record ProposalHashInput
    {
        public string? Actor { get; init; }
        public required OperationClass Kind { get; init; }
        public string? Payload { get; init; }
        public string? Reason { get; init; }
        public string? ActionDiscriminator { get; init; }
    }

    private static string ComputeProposalRequestHash(ProposalHashInput input)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("actor", input.Actor);
            writer.WriteString("kind", input.Kind.ToString());
            writer.WriteString("payload", input.Payload);
            writer.WriteString("reason", input.Reason);
            writer.WriteString("actionDiscriminator", input.ActionDiscriminator);
            writer.WriteEndObject();
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    private async Task<RollbackRevisionSelection> ResolveRollbackRevisionAsync(
        string targetId,
        string? explicitRevision,
        CancellationToken cancellationToken)
    {
        var targetDeploys = await ListRecentSucceededDeploysForTargetAsync(
                targetId,
                explicitRevision is null ? 2 : 1,
                cancellationToken)
            .ConfigureAwait(false);

        if (explicitRevision is not null)
        {
            return new RollbackRevisionSelection(
                explicitRevision,
                targetDeploys.Count == 0 ? null : targetDeploys[0].Deploy?.DesiredRevision);
        }

        if (targetDeploys.Count < 2)
        {
            throw new GeoprocessingPreconditionFailedException(
                $"Deploy target '{targetId}' does not have a prior succeeded deploy revision to roll back to.");
        }

        return new RollbackRevisionSelection(
            targetDeploys[1].Deploy!.DesiredRevision,
            targetDeploys[0].Deploy?.DesiredRevision);
    }

    private async Task<IReadOnlyList<WorkflowOperationRecord>> ListRecentSucceededDeploysForTargetAsync(
        string targetId,
        int requiredCount,
        CancellationToken cancellationToken)
    {
        var matches = new List<WorkflowOperationRecord>(Math.Max(1, requiredCount));

        for (var page = 1; matches.Count < requiredCount; page++)
        {
            var result = await _deployWorkflowService
                .ListDeployOperationsAsync(
                    WorkflowOperationStatus.Succeeded,
                    WorkflowOperationKind.Deploy,
                    page,
                    MaxPageSize,
                    cancellationToken)
                .ConfigureAwait(false);

            foreach (var operation in result.Items)
            {
                if (operation.Deploy is not null &&
                    string.Equals(operation.Deploy.TargetId, targetId, StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(operation.Deploy.DesiredRevision) &&
                    !matches.Any(match => string.Equals(match.Deploy!.DesiredRevision, operation.Deploy.DesiredRevision, StringComparison.Ordinal)))
                    matches.Add(operation);
            }

            if (!result.HasMore || result.Items.Count == 0)
            {
                break;
            }
        }

        return matches;
    }

    private async Task EnsureOpsReadAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        var resource = new DefaultHttpContext
        {
            User = principal,
            RequestAborted = cancellationToken
        };
        resource.Request.Method = HttpMethods.Get;

        var result = await _authorization
            .AuthorizeAsync(principal, resource, AuthenticationExtensions.OpsReadPolicy)
            .ConfigureAwait(false);

        if (!result.Succeeded)
        {
            throw new GeoprocessingAuthorizationException(
                requiresAuthentication: false,
                message: "Caller is not authorized to read platform operations.");
        }

        EnsurePlatformDeployAuthority(principal, OperatorOperation.Read);
    }

    private async Task EnsureMutationAuthorizedAsync(
        ClaimsPrincipal principal,
        OperatorResourceType resourceType,
        OperatorOperation operation,
        CancellationToken cancellationToken)
    {
        var resource = new DefaultHttpContext { User = principal, RequestAborted = cancellationToken };
        resource.Request.Method = HttpMethods.Post;
        var grant = await _authorization.AuthorizeAsync(principal, resource, AuthenticationExtensions.AdminPolicy).ConfigureAwait(false);
        var hasScopedOpsPropose = !grant.Succeeded
            && principal.Identity?.IsAuthenticated == true
            && AdminApiKeyPermission.HasOpsProposeGrant(principal);
        if (!grant.Succeeded && !hasScopedOpsPropose)
            throw new GeoprocessingAuthorizationException(false, "Caller is not authorized to propose platform mutations.");

        var scope = _scopeAuthorizer.Evaluate(principal, resourceType, operation);
        if (!scope.IsAllowed)
            throw new GeoprocessingAuthorizationException(false, scope.Reason ?? "The access token scope does not authorize this mutation.");
    }

    // Deployment targets are platform resources with no owning tenant.
    private void EnsurePlatformDeployAuthority(ClaimsPrincipal principal, OperatorOperation operation)
    {
        if (!PlatformDeployAuthority.IsAuthorized(principal, _services.GetService<IOptions<TenantContextOptions>>()?.Value))
            throw new GeoprocessingAuthorizationException(false, PlatformDeployAuthority.DenialMessage,
                OperatorResourceType.Deployment, operation, policyCode: PlatformDeployAuthority.DenialCode);
    }

    private string[]? ResolveSupportedKinds()
    {
        var catalog = _services.GetService<IOperationExecutorCatalog>();
        return catalog?.SupportedKinds
            .Select(kind => kind.ToString())
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
    }

    private static int ClampPageSize(int? pageSize) =>
        Math.Min(MaxPageSize, Math.Max(1, pageSize ?? DefaultPageSize));

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static JsonElement Serialize<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        var json = JsonSerializer.Serialize(value, typeInfo);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private sealed record RollbackRevisionSelection(string DesiredRevision, string? CurrentRevision);
}

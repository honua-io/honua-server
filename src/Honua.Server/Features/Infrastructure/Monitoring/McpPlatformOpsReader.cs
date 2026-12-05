// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Ai.StudioAiProxy;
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
        var candidateId = Clean(argument.CandidateId) ?? throw new GeoprocessingValidationException("'candidateId' is required.");
        ValidateFindingCandidateBinding(action.Kind, action.ExecutionPayload, candidateId);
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

    // The refusal names the field to read and does not echo the candidate value.
    internal const string FindingCandidateMismatchMessage =
        "Finding action target does not match the certified candidate: for this finding, candidateId must be the finding's subject.targetId (the deploy target its recommended action acts on).";

    internal static void ValidateFindingCandidateBinding(
        OperationClass kind,
        string executionPayload,
        string candidateId)
    {
        if (kind == OperationClass.AdminConfigChange)
        {
            var action = OpsActionRequest.Parse(executionPayload);
            if (action.Name == OpsActionNames.ComposeRestartService && action.Target != candidateId)
                throw new GeoprocessingValidationException(FindingCandidateMismatchMessage);
            return;
        }
        if (kind != OperationClass.Deploy)
        {
            return;
        }

        var payload = DeployExecutionPayload.Parse(executionPayload);
        if (payload is null || !string.Equals(payload.TargetId, candidateId, StringComparison.Ordinal))
        {
            throw new GeoprocessingValidationException(FindingCandidateMismatchMessage);
        }
    }

    public async Task<McpProposeOperationOutput> ProposeDeployPlanAsync(ClaimsPrincipal principal, McpDeployMutationArgument argument, CancellationToken cancellationToken)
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
        var payload = new MetadataReleaseExecutionPayload
        {
            PackageId = Clean(argument.PackageId) ?? throw new GeoprocessingValidationException("'packageId' is required."),
            TargetEnvironment = Clean(argument.TargetEnvironment) ?? throw new GeoprocessingValidationException("'targetEnvironment' is required."),
            ResourceSemanticId = Clean(argument.ResourceSemanticId) ?? throw new GeoprocessingValidationException("'resourceSemanticId' is required."),
            NewFieldName = Clean(argument.NewFieldName) ?? throw new GeoprocessingValidationException("'newFieldName' is required."),
            NewFieldType = Clean(argument.NewFieldType),
            DataPopulateWorkloadId = Clean(argument.DataPopulateWorkloadId),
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
                outcomes.Add(new() { TargetId = target.TargetId, Outcome = "skipped-pinned", Message = "Target pins an explicit artifact that diverges from the release." });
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
                outcomes.Add(new() { TargetId = target.TargetId, Outcome = "already-converged" });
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
        return new McpProposeOperationOutput { Outcome = "completed", RequiresApproval = outcomes.Any(item => item.ProposalId is not null), Targets = outcomes.ToArray(), SupportedKinds = ResolveSupportedKinds() };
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
        var httpContext = _services.GetService<IHttpContextAccessor>()?.HttpContext;
        var evidence = httpContext?.Items[ProposalEvidenceVerifier.HttpContextItemKey] as OperationProposalEvidence;
        if (evidence is not null)
        {
            var invokingTool = httpContext!.Items[ProposalEvidenceVerifier.InvokingToolItemKey] as string;
            if (!string.Equals(evidence.ToolName, invokingTool, StringComparison.Ordinal))
            {
                throw new GeoprocessingValidationException(
                    "The verified proposal evidence does not match the invoking tool.");
            }

            if (evidence.OperationId != LegacyOperationIds.For(kind))
            {
                throw new GeoprocessingValidationException(
                    "The verified proposal evidence does not match the routed operation descriptor.");
            }

            if (string.IsNullOrWhiteSpace(payload))
            {
                throw new GeoprocessingValidationException(
                    "An evidence-bound proposal requires an execution payload.");
            }

            if (!PayloadTargetMatches(kind, payload, evidence.TargetId))
            {
                throw new GeoprocessingValidationException(
                    "The verified proposal evidence does not match the proposal target.");
            }

            await EnsureEvidenceProposerCanBeRevalidatedAsync(principal, actor!, cancellationToken)
                .ConfigureAwait(false);

            byte[] canonicalPayload;
            try
            {
                canonicalPayload = StudioAiTranscriptSigner.Canonicalize(
                    Encoding.UTF8.GetBytes(payload));
            }
            catch (JsonException)
            {
                throw new GeoprocessingValidationException(
                    "The evidence-bound execution payload is not valid canonicalizable JSON.");
            }

            evidence = evidence with
            {
                AuthorizationDecision = authorizationOutcome,
                PayloadDigest = Convert.ToHexStringLower(SHA256.HashData(canonicalPayload)),
                CanonicalPayload = Convert.ToBase64String(canonicalPayload),
            };
        }
        var accepted = await envelopeFactory.CreateAcceptedAsync($"control-plane.{kind.ToString().ToLowerInvariant()}", new OperationPolicyContext
        {
            PrincipalId = actor,
            Roles = principal.FindAll(ClaimTypes.Role).Select(claim => claim.Value)
                .Append("agent").Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            IdempotencyKey = idempotencyKey,
            AuthorizationOutcome = authorizationOutcome,
            ScopeGoverned = scopeGoverned,
            RecognizedScopes = scopes,
        }, cancellationToken).ConfigureAwait(false);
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
            Evidence = evidence,
        }, cancellationToken).ConfigureAwait(false);
        return new McpProposeOperationOutput
        {
            Outcome = result.Outcome.ToString(),
            RequiresApproval = result.Outcome == OperationGatewayOutcome.ProposalCreated,
            ProposalId = result.ProposalId,
            ResourceUri = result.ProposalId is null ? null : McpResourceUris.ProposalUri(result.ProposalId),
            ExecutionOperationId = result.ExecutionOperationId,
            SupportedKinds = ResolveSupportedKinds(),
            Message = result.Message
        };
    }

    private static bool PayloadTargetMatches(OperationClass kind, string payload, string evidenceTargetId)
    {
        var target = kind switch
        {
            OperationClass.Deploy => DeployExecutionPayload.Parse(payload)?.TargetId,
            OperationClass.AdminConfigChange => OpsActionRequest.Parse(payload).Target,
            OperationClass.MetadataRelease => MetadataReleaseExecutionPayload.ParseAndValidate(payload).Payload?.TargetEnvironment,
            _ => null,
        };

        return !string.IsNullOrWhiteSpace(target)
            && string.Equals(target, evidenceTargetId, StringComparison.Ordinal);
    }

    private async Task EnsureEvidenceProposerCanBeRevalidatedAsync(
        ClaimsPrincipal principal,
        string actor,
        CancellationToken cancellationToken)
    {
        if (OperationProposerApiKeyAuthority.IsSupportOrOAuthActor(actor)
            && principal.Identity?.IsAuthenticated == true
            && !OperationProposerApiKeyAuthority.IsApiKeyActor(actor))
        {
            return;
        }

        if (!OperationProposerApiKeyAuthority.TryGetKeyId(actor, out var apiKeyId))
        {
            throw new GeoprocessingValidationException(
                "Evidence-bound proposals require a stored API-key proposer or an authenticated support/OAuth workload actor.");
        }

        var apiKeys = _services.GetService<IAdminApiKeyStore>();
        var record = apiKeys is null ? null : await apiKeys.GetAsync(apiKeyId, cancellationToken).ConfigureAwait(false);
        if (record is null || record.RevokedAt is not null)
        {
            throw new GeoprocessingValidationException(
                "Evidence-bound proposals require a stored non-revoked API-key proposer that can be revalidated at approval time.");
        }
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

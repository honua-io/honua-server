// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Studio.Abstractions;

namespace Honua.Core.Features.Operations.Policy;

// An agent principal's state-changing operations need one human approval whether or not
// Operations:Policy is enabled, unless the operation is explicitly approved for agents. The rule
// runs before operator and built-in rules, so neither an operator allow nor the administrator
// exemption can let an agent execute a change directly. Read-only operations follow normal policy.
public static class AgentApprovalRule
{
    public const string AgentRole = "agent";

    public const string ApprovalLane = "control-plane";

    public const string Reason =
        "built-in: an agent's change needs one human approval. " +
        "A proposal was submitted; a person approves it in Console Approvals.";

    // Changes an agent may make without a person. Add an id only with a recorded product decision.
    private static readonly HashSet<string> AgentDirectOperationIds = new(StringComparer.Ordinal);

    // Operations whose MCP tool always files a proposal, for every caller (see PublishedOperationTool).
    private static readonly HashSet<string> GatedOperationIds = new(StringComparer.Ordinal)
    {
        "admin.services.access-policy.set",
        "admin.metadata.layer-discovery.set",
        "admin.metadata.service-discovery.set",
        "admin.layer.publish",
        "admin.connections.create",
        "admin.connections.update",
        "admin.connections.delete",
        "admin.connections.tables.delete",
        "admin.exports.create",
        "admin.exports.delete",
        "admin.import.upload-object",
        "service.publish",
        "dataset.stage.import",
        "dataset.stage.discard",
        StudioDraftMutationContext.PublicationOperationId,
        "studio.content.rollback",
        "agent.tool-call",
    };

    // Authoring inside an unpublished Studio draft. These change no access, publication or live content,
    // so an agent may run them on its own drafts under the default draft guardrail (the canonical policy
    // checks ownership). Publication requests, rollback, reopening a version and draft deletion keep
    // the human approval.
    private static readonly HashSet<string> AgentDraftAuthoringOperationIds = new(StringComparer.Ordinal)
    {
        StudioDraftMutationContext.CreateOperationId,
        StudioDraftMutationContext.UpdateOperationId,
        StudioDraftMutationContext.RestoreRevisionOperationId,
        StudioDraftMutationContext.ValidateOperationId,
        StudioDraftMutationContext.PreviewPlanOperationId,
        StudioDraftMutationContext.SaveVersionOperationId,
    };

    public static bool IsGated(string operationId) => GatedOperationIds.Contains(operationId);

    public static bool IsAgentDraftAuthoring(string operationId) => AgentDraftAuthoringOperationIds.Contains(operationId);

    public static bool IsAgent(IReadOnlyList<string> roles)
    {
        ArgumentNullException.ThrowIfNull(roles);
        for (var i = 0; i < roles.Count; i++)
        {
            if (string.Equals(roles[i], AgentRole, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool RequiresApproval(IOperationDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return IsGated(descriptor.OperationId)
            || (descriptor.Policy.SideEffectClass != OperationSideEffectClass.ReadOnly
                && !AgentDirectOperationIds.Contains(descriptor.OperationId));
    }

    public static bool Applies(IOperationDescriptor descriptor, IReadOnlyList<string> roles)
        => IsAgent(roles) && RequiresApproval(descriptor);

    private static readonly PolicyDecision BuiltInDecision = new()
    {
        Kind = PolicyDecisionKind.RequireApproval,
        Reason = Reason,
        ApprovalLane = ApprovalLane,
    };

    // The one approval of an agent's proposal satisfies this rule's own decision instance and no other
    // approval, even one with the same wording.
    public static bool IsDecision(PolicyDecision decision) => ReferenceEquals(decision, BuiltInDecision);

    // A policy component that passes this decision on must return this instance unchanged; a copy or a rebuilt
    // decision is treated as a separate approval, which an approved agent proposal does not satisfy.
    public static PolicyDecision Decision => BuiltInDecision;
}

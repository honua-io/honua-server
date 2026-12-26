// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Infrastructure.Middleware;

namespace Honua.ControlPlane;

internal enum OperationApprovalDenialReason
{
    HumanSessionRequired,
    EvidenceInvalid,
    CurrentAuthority,
    SecondApproverRequired,
    ActorIdentityMissing,
    TenantMismatch,
    NotAwaitingApproval,
    NotShownInFull
}

internal enum OperationApprovalDecision
{
    Approve,
    Reject
}

// What was refused: an agent proposal, or a deploy or coordinated-release workflow approved directly.
internal sealed record OperationApprovalDenialSubject
{
    public required string ResourceType { get; init; }
    public required string ResourceId { get; init; }
    public required string Kind { get; init; }
    public required string CorrelationId { get; init; }

    public static OperationApprovalDenialSubject For(OperationProposal proposal) => new()
    {
        ResourceType = "operation_proposal",
        ResourceId = proposal.ProposalId,
        Kind = Enum.IsDefined(proposal.Kind) ? proposal.Kind.ToString() : "Unknown",
        CorrelationId = proposal.Audit.CorrelationId ?? proposal.ProposalId,
    };

    public static OperationApprovalDenialSubject For(WorkflowOperationRecord workflow) => new()
    {
        ResourceType = "workflow_operation",
        ResourceId = workflow.OperationId,
        Kind = Enum.IsDefined(workflow.Kind) ? workflow.Kind.ToString() : "Unknown",
        CorrelationId = workflow.Audit.CorrelationId ?? workflow.OperationId,
    };
}

internal readonly record struct OperationApprovalDenial
{
    public required OperationApprovalDenialSubject Subject { get; init; }
    public required string Actor { get; init; }
    public required OperationApprovalDenialReason Reason { get; init; }
    public required OperationApprovalDecision Decision { get; init; }
}

internal static class OperationApprovalDenialRecorder
{
    internal const string UnavailableMessage = "The approval decision audit is unavailable.";

    public static OperationApprovalDenialReason HumanApprovalReason(Exception exception) => exception switch
    {
        SecondApproverRequiredException => OperationApprovalDenialReason.SecondApproverRequired,
        HumanApprovalRefusedException refused => refused.Reason,
        ProposalNotShownInFullException => OperationApprovalDenialReason.NotShownInFull,
        _ => OperationApprovalDenialReason.HumanSessionRequired,
    };

    public static async Task RecordAsync(
        IServiceScopeFactory scopeFactory,
        OperationApprovalDenial denial,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (subject, actor, reason, decision) = (denial.Subject, denial.Actor, denial.Reason, denial.Decision);
        var reasonCode = reason switch
        {
            OperationApprovalDenialReason.HumanSessionRequired => "human_session_required",
            OperationApprovalDenialReason.SecondApproverRequired => "second_approver_required",
            OperationApprovalDenialReason.EvidenceInvalid => "evidence_invalid",
            OperationApprovalDenialReason.CurrentAuthority => "current_authority",
            OperationApprovalDenialReason.ActorIdentityMissing => "actor_identity_missing",
            OperationApprovalDenialReason.TenantMismatch => "tenant_mismatch",
            OperationApprovalDenialReason.NotAwaitingApproval => "not_awaiting_approval",
            OperationApprovalDenialReason.NotShownInFull => "not_shown_in_full",
            _ => throw new ArgumentOutOfRangeException(nameof(denial), reason, "Unknown approval denial reason.")
        };
        var decisionCode = decision switch
        {
            OperationApprovalDecision.Approve => "approve",
            OperationApprovalDecision.Reject => "reject",
            _ => throw new ArgumentOutOfRangeException(nameof(denial), decision, "Unknown approval decision.")
        };
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var audit = scope.ServiceProvider.GetRequiredService<IAuditLog>();
            var context = scope.ServiceProvider.GetService<IHttpContextAccessor>()?.HttpContext;
            if (!audit.IsPersisted) throw new ServiceUnavailableException(UnavailableMessage);
            var receipt = await audit.RecordAsync(new AuditEvent
            {
                Timestamp = DateTimeOffset.UtcNow,
                EventType = AuditEventType.AdminAction,
                Actor = actor,
                ActorType = actor == AuditEvent.AnonymousActor ? AuditActorType.Anonymous : AuditActorType.UserId,
                ActorAgent = context is null ? null : AuditContextResolver.ResolveAgent(context),
                ResourceType = subject.ResourceType,
                ResourceId = subject.ResourceId,
                Action = "operation.approval_denied",
                Outcome = AuditOutcome.Denied,
                CorrelationId = subject.CorrelationId,
                Details = "{\"kind\":\"" + subject.Kind + "\",\"reason\":\"" + reasonCode
                    + "\",\"decision\":\"" + decisionCode + "\"}"
            }, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(receipt)) throw new ServiceUnavailableException(UnavailableMessage);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The global exception boundary logs the exception. Never retain a sink error as an inner exception.
            throw new ServiceUnavailableException(UnavailableMessage);
        }
    }
}

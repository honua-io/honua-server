// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class OpsFindingAbsenceTests
{
    private const string ExternalEventsSourceId = "external-events";

    private static readonly DateTimeOffset Now = new(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);

    [UnitTheory]
    [InlineData(OpsFindingsService.RuleGpQueueDepth, EvidencePostureVocabulary.SourceIds.FindingsGpQueue)]
    [InlineData(OpsFindingsService.RulePlatformReleaseRuntimeDivergence, ManagedComposeObserver.SourceId)]
    [InlineData(OpsFindingsService.RuleCdnPurgeBudget, EvidencePostureVocabulary.SourceIds.FindingsCacheObservability)]
    [InlineData(OpsSelfChecks.CollectionRule, "honua_ops_findings.self-check.object-storage")]
    [InlineData("cloudwatch-alarm", ExternalEventsSourceId)]
    public void IsConfirmed_SourceThatObservesTheRuleWasNotRead_IsFalse(string rule, string sourceId)
    {
        var findingId = OpsFindingId.Create(rule, "subject");

        Assert.False(OpsFindingAbsence.IsConfirmed(findingId, EvaluationWithout(sourceId), Now));
        Assert.False(OpsFindingAbsence.IsConfirmed($"{findingId}:incarnation", EvaluationWithout(sourceId), Now));
    }

    [UnitTest]
    public void IsConfirmed_UnrecognizedFindingId_FailsClosedWhenAnySourceIsUnread()
    {
        Assert.False(OpsFindingAbsence.IsConfirmed("not-a-finding-id", EvaluationWithout(ExternalEventsSourceId), Now));
        Assert.True(OpsFindingAbsence.IsConfirmed("not-a-finding-id", EvaluationAllRead(), Now));
    }

    private static OpsFindingsEvaluation EvaluationAllRead() => new()
    {
        EvaluatedAt = Now,
        Findings = [],
        Posture = EvidencePostureFactory.Build(Now, [
            Read(EvidencePostureVocabulary.SourceIds.FindingsControlPlane),
            Read(EvidencePostureVocabulary.SourceIds.FindingsWorkflowOperations),
            Read(EvidencePostureVocabulary.SourceIds.FindingsGpQueue),
            Read(ExternalEventsSourceId)]),
    };

    [UnitTest]
    public void IsConfirmed_SelfCheckWasNotRead_IsFalseForItsOwnRuleOnly()
    {
        var evaluation = EvaluationWithout(OpsSelfChecks.SourceIdByRule[OpsSelfChecks.ObjectStorageRule]);

        Assert.False(OpsFindingAbsence.IsConfirmed(OpsFindingId.Create(OpsSelfChecks.ObjectStorageRule, "subject"), evaluation, Now));
        Assert.True(OpsFindingAbsence.IsConfirmed(OpsFindingId.Create(OpsFindingsService.RuleGpQueueDepth, "subject"), evaluation, Now));
    }

    [UnitTest]
    public void IsConfirmed_IncarnationOfAFindingWhoseSourceWasRead_IsTrue()
        => Assert.True(OpsFindingAbsence.IsConfirmed(
            $"{OpsFindingId.Create(OpsFindingsService.RuleGpQueueDepth, "subject")}:incarnation",
            EvaluationWithout(ExternalEventsSourceId),
            Now));

    private static OpsFindingsEvaluation EvaluationWithout(string unreadSourceId) => new()
    {
        EvaluatedAt = Now,
        Findings = [],
        Posture = EvidencePostureFactory.Build(Now, [
            Read(EvidencePostureVocabulary.SourceIds.FindingsControlPlane),
            Read(EvidencePostureVocabulary.SourceIds.FindingsWorkflowOperations),
            .. unreadSourceId == EvidencePostureVocabulary.SourceIds.FindingsGpQueue
                ? Array.Empty<EvidenceSourceEnvelope>()
                : [Read(EvidencePostureVocabulary.SourceIds.FindingsGpQueue)],
            EvidencePostureFactory.Unavailable(unreadSourceId, EvidencePostureVocabulary.BackendKinds.DurableStore,
                "unread", EvidencePostureVocabulary.ReasonCodes.SourceUnavailable, maximumAge: TimeSpan.FromMinutes(5))]),
    };

    private static EvidenceSourceEnvelope Read(string sourceId)
        => EvidencePostureFactory.Complete(sourceId, EvidencePostureVocabulary.BackendKinds.DurableStore, "read", Now, TimeSpan.FromMinutes(5));
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Alerts;
using Honua.Alerts.Ops;
using Honua.ControlPlane;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class OpsNotificationReminderRunnerTests
{
    [IntegrationTheory]
    [InlineData(OpsFindingsService.RuleGpQueueDepth)]
    [InlineData(OpsSelfChecks.ObjectStorageRule)]
    [InlineData("cloudwatch-alarm")]
    public async Task PartialLayerScan_AcknowledgedProblemOfAnotherSourceReturns_SendsANewNotice(string rule)
    {
        await using var harness = await ControlPlaneStateHarness.CreateAsync(database, nameof(OpsNotificationReminderRunnerTests));
        var clock = new ReminderClock(DateTimeOffset.UtcNow);
        var store = harness.CreateNotificationStore();
        var problem = FindingOf(rule, "subject", clock.Now);
        OpsFinding[] current = [problem];
        var source = Substitute.For<IOpsFindingsEvidenceSource>();
        source.EvaluateWithEvidenceAsync(Arg.Any<CancellationToken>())
            .Returns(_ => PartialLayerScan(clock.Now, current));
        var outbox = Substitute.For<IAlertOutboxWriter>();
        var runner = new OpsNotificationReminderRunner(store, source, harness.CreateProposalStore(),
            CreateNotifications(outbox, new AlertOptions
            {
                Enabled = true,
                Ops = new AlertOpsOptions { Enabled = true, Channels = ["webhook"] }
            }), clock, Substitute.For<IAlertDispatchHealth>());

        await runner.RunAsync(CancellationToken.None);
        (await store.AcknowledgeFindingAsync(new(problem.Id, "admin", clock.Now))).Should().BeTrue();
        current = [];
        clock.Now += PostgresOpsNotificationStore.FindingAbsenceGrace;
        await runner.RunAsync(CancellationToken.None);
        current = [problem];
        clock.Now += TimeSpan.FromHours(25);
        outbox.ClearReceivedCalls();
        await runner.RunAsync(CancellationToken.None);

        await outbox.Received(1).CommitEvaluationAsync(Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Is<IReadOnlyList<AlertOutboxEntry>>(entries => entries.Count == 1 &&
                entries[0].AlertEvent.DedupeKey.Contains(problem.Id)), Arg.Any<CancellationToken>());
    }

    [IntegrationTest]
    public async Task PartialLayerScan_ClosesOnlyTheDriftOfLayersItChecked()
    {
        await using var harness = await ControlPlaneStateHarness.CreateAsync(database, nameof(OpsNotificationReminderRunnerTests));
        var clock = new ReminderClock(DateTimeOffset.UtcNow);
        var store = harness.CreateNotificationStore();
        var checkedLayer = FindingOf(OpsFindingsService.RuleLayerSourceDrift, "layer:1", clock.Now);
        var uncheckedLayer = FindingOf(OpsFindingsService.RuleLayerSourceDrift, "layer:2", clock.Now);
        await store.ObserveAsync(new("finding", checkedLayer.Id, checkedLayer.Severity), clock.Now);
        await store.ObserveAsync(new("finding", uncheckedLayer.Id, uncheckedLayer.Severity), clock.Now);
        var source = Substitute.For<IOpsFindingsEvidenceSource>();
        source.EvaluateWithEvidenceAsync(Arg.Any<CancellationToken>())
            .Returns(_ => PartialLayerScan(clock.Now, []) with { UncheckedFindingIds = new HashSet<string> { uncheckedLayer.Id } });
        var runner = new OpsNotificationReminderRunner(store, source, harness.CreateProposalStore(),
            CreateNotifications(Substitute.For<IAlertOutboxWriter>(), new AlertOptions()), clock, Substitute.For<IAlertDispatchHealth>());

        clock.Now += PostgresOpsNotificationStore.FindingAbsenceGrace;
        await runner.RunAsync(CancellationToken.None);

        (await store.ReadOpenFindingEpisodesAsync([checkedLayer.Id, uncheckedLayer.Id])).Keys
            .Should().Equal(uncheckedLayer.Id);
    }

    private static OpsFinding FindingOf(string rule, string subjectKey, DateTimeOffset now)
        => Finding(now, OpsFindingSeverity.Critical) with { Id = OpsFindingId.Create(rule, subjectKey), Rule = rule };

    private static OpsFindingsEvaluation PartialLayerScan(DateTimeOffset now, IReadOnlyList<OpsFinding> findings) => new()
    {
        EvaluatedAt = now,
        Findings = findings,
        Posture = EvidencePostureFactory.Build(now, [
            EvidencePostureFactory.Complete(EvidencePostureVocabulary.SourceIds.FindingsGpQueue,
                EvidencePostureVocabulary.BackendKinds.DurableStore, "job-store", now, TimeSpan.FromMinutes(5)),
            EvidencePostureFactory.Partial(EvidencePostureVocabulary.SourceIds.FindingsLayerSourceDrift,
                EvidencePostureVocabulary.BackendKinds.DurableStore, "layer-scan", now, TimeSpan.FromMinutes(5),
                EvidencePostureVocabulary.ReasonCodes.Truncated)]),
    };
}

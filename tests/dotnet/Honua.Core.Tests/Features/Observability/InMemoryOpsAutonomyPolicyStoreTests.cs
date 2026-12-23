// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Observability.Domain;
using Honua.Core.Features.Observability.Services;
using Honua.TestKit.Infrastructure;

namespace Honua.Core.Tests.Features.Observability;

public sealed class InMemoryOpsAutonomyPolicyStoreTests
{
    private const string Rule = "alert-dispatch-backlog";

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task RecordAutoActionOutcome_IndeterminateAndCanceled_CountAsFailedNotAutoApplied()
    {
        var store = new InMemoryOpsAutonomyPolicyStore();
        await store.SetPolicyAsync(
            new OpsAutonomyPolicy
            {
                Rule = Rule,
                Mode = OpsAutonomyMode.AutoApply,
                MaxAutoActionsPerWindow = 2,
                Window = TimeSpan.FromHours(1),
            },
            changedBy: "test");
        var indeterminate = await store.TryReserveAutoActionAsync(Reservation("finding-indeterminate"));
        var canceled = await store.TryReserveAutoActionAsync(Reservation("finding-canceled"));

        await store.RecordAutoActionOutcomeAsync(
            indeterminate.ReservationId!,
            OpsAutonomyActionOutcome.Indeterminate,
            operationId: "op-indeterminate");
        await store.RecordAutoActionOutcomeAsync(
            canceled.ReservationId!,
            OpsAutonomyActionOutcome.Canceled,
            operationId: "op-canceled");

        var snapshot = (await store.ListPoliciesAsync()).Should().ContainSingle().Subject;
        snapshot.TrackRecord.AutoApplied.Should().Be(0);
        snapshot.TrackRecord.RolledBack.Should().Be(0);
        snapshot.TrackRecord.Failed.Should().Be(2,
            "neither unknown convergence nor cancellation may improve the autonomy success record");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TryReserveAutoAction_DifferentRulesShareAction_EnforcesOneBudget()
    {
        var store = new InMemoryOpsAutonomyPolicyStore();
        var reservations = await Task.WhenAll(Enumerable.Range(0, 8).Select(index =>
            store.TryReserveAutoActionAsync(Reservation($"finding-{index}") with
            {
                Rule = $"rule-{index}",
                MaxAutoActionsPerWindow = 1,
            })));
        reservations.Count(result => result.Reserved).Should().Be(1);
        reservations.Count(result => result.Reason == "rate-limit-exceeded").Should().Be(7);
    }

    private static OpsAutonomyReservationRequest Reservation(string findingId)
        => new()
        {
            Rule = Rule,
            FindingId = findingId,
            OperationClass = OperationClass.AdminConfigChange,
            ActionDiscriminator = "alerts.redrive_dead_letters",
            MaxAutoActionsPerWindow = 2,
            Window = TimeSpan.FromHours(1),
        };
}

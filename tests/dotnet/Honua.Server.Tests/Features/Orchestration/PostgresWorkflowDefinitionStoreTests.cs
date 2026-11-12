// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Orchestration.Domain;
using Honua.Server.Features.Orchestration;
using Honua.Server.Tests.Features.Infrastructure.ControlPlane;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Orchestration;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.TestInfrastructure)]
public sealed class PostgresWorkflowDefinitionStoreTests(DatabaseFixtureAdapter database) : IClassFixture<DatabaseFixtureAdapter>
{
    private static readonly DateTimeOffset FireTime = new(2026, 11, 12, 10, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan ClaimRetention = TimeSpan.FromHours(1);

    [IntegrationTest]
    public async Task AdvanceScheduleCursorAsync_OlderFireTime_IsIgnored()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateWorkflowDefinitionStore();
        var workflowId = WorkflowId();

        await store.AdvanceScheduleCursorAsync(workflowId, FireTime);
        await harness.CreateWorkflowDefinitionStore().AdvanceScheduleCursorAsync(workflowId, FireTime.AddHours(-1));

        (await store.GetScheduleCursorAsync(workflowId)).Should().Be(FireTime);
        await store.AdvanceScheduleCursorAsync(workflowId, FireTime.AddMinutes(1));
        (await store.GetScheduleCursorAsync(workflowId)).Should().Be(FireTime.AddMinutes(1));
    }

    [IntegrationTest]
    public async Task GetScheduleCursorAsync_PendingAheadOfCursor_ReturnsThePending()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateWorkflowDefinitionStore();
        var workflowId = WorkflowId();

        (await store.GetScheduleCursorAsync(workflowId)).Should().BeNull();
        await store.AdvanceScheduleCursorAsync(workflowId, FireTime);
        await store.SetPendingScheduleCursorAsync(workflowId, FireTime.AddHours(1));

        (await store.GetScheduleCursorAsync(workflowId)).Should().Be(FireTime.AddHours(1));
    }

    [IntegrationTest]
    public async Task TryClaimScheduleFireAsync_EightNodes_ExactlyOneClaims()
    {
        await using var harness = await CreateHarnessAsync();
        var workflowId = WorkflowId();

        var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            harness.CreateWorkflowDefinitionStore().TryClaimScheduleFireAsync(workflowId, FireTime, ClaimRetention)));

        claims.Count(claimed => claimed).Should().Be(1);
        (await harness.CreateWorkflowDefinitionStore()
            .TryClaimScheduleFireAsync(workflowId, FireTime.AddSeconds(20), ClaimRetention))
            .Should().BeFalse("the claim covers the occurrence minute");
    }

    [IntegrationTest]
    public async Task ReleaseScheduleClaimAsync_ByTheClaimant_LetsAnotherNodeClaim()
    {
        await using var harness = await CreateHarnessAsync();
        var claimant = harness.CreateWorkflowDefinitionStore();
        var other = harness.CreateWorkflowDefinitionStore();
        var workflowId = WorkflowId();
        await claimant.TryClaimScheduleFireAsync(workflowId, FireTime, ClaimRetention);

        await other.ReleaseScheduleClaimAsync(workflowId, FireTime);
        (await other.TryClaimScheduleFireAsync(workflowId, FireTime, ClaimRetention)).Should().BeFalse();

        await claimant.ReleaseScheduleClaimAsync(workflowId, FireTime);
        (await other.TryClaimScheduleFireAsync(workflowId, FireTime, ClaimRetention)).Should().BeTrue();
    }

    [IntegrationTest]
    public async Task TriggerCursorAndClaim_AreForwardOnlyAndClaimedOnce()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateWorkflowDefinitionStore();
        var workflowId = WorkflowId();
        const string kind = PostgresWorkflowDefinitionStore.ObjectStoreCursorKind;
        var marker = "2026-11-12T10:00:00.0000000+00:00|" + new string('k', 2000);

        await store.SetTriggerCursorAsync(workflowId, kind, "0002");
        await store.SetTriggerCursorAsync(workflowId, kind, "0001");
        (await store.GetTriggerCursorAsync(workflowId, kind)).Should().Be("0002");

        (await store.TryClaimTriggerFireAsync(workflowId, kind, marker, ClaimRetention)).Should().BeTrue();
        (await harness.CreateWorkflowDefinitionStore().TryClaimTriggerFireAsync(workflowId, kind, marker, ClaimRetention))
            .Should().BeFalse();
    }

    [IntegrationTest]
    public async Task TryCreateAsync_Twice_SecondIsRefusedAndListIsOrderedByName()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateWorkflowDefinitionStore();
        var beta = Definition("beta");
        var alpha = Definition("alpha");

        (await store.TryCreateAsync(beta)).Should().BeTrue();
        (await harness.CreateWorkflowDefinitionStore().TryCreateAsync(beta with { Name = "other" })).Should().BeFalse();
        await store.SetAsync(alpha);

        (await store.ListAsync()).Select(definition => definition.Name).Should().ContainInOrder("alpha", "beta");
        (await store.GetAsync(beta.WorkflowId))!.Name.Should().Be("beta");
    }

    [IntegrationTest]
    public async Task DeleteAsync_RemovesTheDefinitionAndItsCursors()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateWorkflowDefinitionStore();
        var definition = Definition("deleted");
        await store.TryCreateAsync(definition);
        await store.AdvanceScheduleCursorAsync(definition.WorkflowId, FireTime);
        await store.SetTriggerCursorAsync(definition.WorkflowId, PostgresWorkflowDefinitionStore.ChangeFeedCursorKind, "0009");

        (await store.DeleteAsync(definition.WorkflowId)).Should().BeTrue();

        (await store.GetAsync(definition.WorkflowId)).Should().BeNull();
        (await store.GetScheduleCursorAsync(definition.WorkflowId)).Should().BeNull();
        (await store.GetTriggerCursorAsync(definition.WorkflowId, PostgresWorkflowDefinitionStore.ChangeFeedCursorKind))
            .Should().BeNull();
        (await store.DeleteAsync(definition.WorkflowId)).Should().BeFalse();
    }

    private Task<ControlPlaneStateHarness> CreateHarnessAsync()
        => ControlPlaneStateHarness.CreateAsync(database, nameof(PostgresWorkflowDefinitionStoreTests));

    private static string WorkflowId() => $"wf-{Guid.NewGuid():N}";

    private static WorkflowDefinition Definition(string name) => new()
    {
        WorkflowId = WorkflowId(),
        Name = name,
        Steps = [],
        CreatedAt = FireTime,
        UpdatedAt = FireTime
    };
}

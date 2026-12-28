// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Alerts;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Alerts;

// Each step uses a fresh evaluator and only the persisted state snapshot, as a restarted task would.
public sealed partial class DefaultAlertEvaluatorTests
{
    private static readonly Feature AboveThreshold =
        Feature.Create(100, null, ImmutableDictionary<string, object?>.Empty.Add("value", 60L));

    private static readonly Feature BelowThreshold =
        Feature.Create(100, null, ImmutableDictionary<string, object?>.Empty.Add("value", 10L));

    private readonly AdjustableAlertClock _clock = new();

    [UnitTest]
    public async Task ThresholdCooldown_AfterClockMovesBack_EndsOneCooldownAfterTheJump()
    {
        var rule = CreateRule(AlertTriggerType.Threshold, """{"field":"value","operator":">","value":50}""", cooldownSeconds: 300);
        var started = await EvaluateAtAsync(rule, AboveThreshold, null);
        started.Events.Should().ContainSingle();

        _clock.Advance(TimeSpan.FromMinutes(2));
        var suppressed = await EvaluateAtAsync(rule, BelowThreshold, started.UpdatedState);
        suppressed.Events.Should().BeEmpty("the resolve edge falls inside the cooldown");

        _clock.Advance(TimeSpan.FromMinutes(-10));
        var afterJump = await EvaluateAtAsync(rule, BelowThreshold, suppressed.UpdatedState);
        afterJump.Events.Should().BeEmpty("the jump does not end the cooldown early");
        afterJump.UpdatedState!.LastAlertAt.Should().Be(_clock.Now, "a last alert in the future restarts the cooldown at the jump");

        _clock.Advance(TimeSpan.FromMinutes(4));
        (await EvaluateAtAsync(rule, BelowThreshold, afterJump.UpdatedState)).Events.Should().BeEmpty();

        _clock.Advance(TimeSpan.FromMinutes(1));
        var resolved = await EvaluateAtAsync(rule, BelowThreshold, afterJump.UpdatedState);
        resolved.Events.Should().ContainSingle("suppression lasts one cooldown after the jump, not the cooldown plus the jump");
        resolved.Events[0].IncidentStatus.Should().Be(AlertIncidentStatus.Ended);
        resolved.Events[0].IncidentDurationMs.Should().BeGreaterThanOrEqualTo(0);
    }

    [UnitTest]
    public async Task Dwell_AcrossBackwardJumpAndRestart_EmitsOnceAfterFiveMinutesInside()
    {
        var rule = CreateRule(AlertTriggerType.Dwell, """{"dwellSeconds":300}""", cooldownSeconds: 3600);
        var inside = CreateFeature(100);
        var entered = await EvaluateAtAsync(rule, inside, null);
        entered.Events.Should().BeEmpty();

        _clock.Advance(TimeSpan.FromMinutes(2));
        var state = (await EvaluateAtAsync(rule, inside, entered.UpdatedState)).UpdatedState;
        _clock.Advance(TimeSpan.FromMinutes(-10));
        state = (await EvaluateAtAsync(rule, inside, state)).UpdatedState;
        state!.EnteredAt.Should().Be(_clock.Now, "an entry stamped in the future restarts the dwell timer at the jump");

        var emitted = new List<AlertEventEnvelope>();
        for (var minute = 1; minute <= 7; minute++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            var result = await EvaluateAtAsync(rule, inside, state);
            emitted.AddRange(result.Events);
            state = result.UpdatedState;
        }

        emitted.Should().ContainSingle("the dwell emits once and the cooldown holds the rest");
        emitted[0].IncidentDurationMs.Should().Be(300_000);
        emitted[0].OccurredAt.Offset.Should().Be(TimeSpan.Zero);
    }

    [UnitTest]
    public async Task ReplayedGeneration_AfterRestartAndClockJump_KeepsDedupeIdentity()
    {
        var rule = CreateRule(AlertTriggerType.Threshold, """{"field":"value","operator":">","value":50}""", cooldownSeconds: 300);
        var change = CreateChange(rule, 100, _clock.Now, generation: 4);
        var first = await new DefaultAlertEvaluator().EvaluateAsync(change, AboveThreshold, rule, null, null, _clock.Now);

        _clock.Advance(TimeSpan.FromHours(1));
        var replay = await new DefaultAlertEvaluator().EvaluateAsync(change, AboveThreshold, rule, null, null, _clock.Now);
        var afterCommit = await new DefaultAlertEvaluator().EvaluateAsync(change, AboveThreshold, rule, null, first.UpdatedState, _clock.Now);

        replay.Events.Should().ContainSingle().Which.DedupeKey.Should().Be(first.Events[0].DedupeKey,
            "a replay before the state commit is deduplicated by the outbox, whatever the wall clock says");
        replay.Events[0].OccurredAt.Should().Be(first.Events[0].OccurredAt, "occurred_at follows the source change, not the evaluation");
        afterCommit.Events.Should().BeEmpty("a replay after the commit is not a new edge");
    }

    [UnitTest]
    public async Task EvaluateAsync_NonFiniteFloatAndDoubleAttributes_EmitsValidJsonWithoutThrowing()
    {
        var rule = CreateRule(AlertTriggerType.Threshold, """{"field":"value","operator":">","value":50}""", cooldownSeconds: 60);
        var attributes = ImmutableDictionary<string, object?>.Empty
            .Add("value", 65.0)
            .Add("nan_metric", double.NaN)
            .Add("pos_inf", double.PositiveInfinity)
            .Add("neg_inf_f", float.NegativeInfinity)
            .Add("exact_dec", 12.345m);
        var feature = Feature.Create(100, null, attributes);

        var result = await EvaluateAtAsync(rule, feature, null);

        var emitted = result.Events.Should().ContainSingle().Subject;
        var parsed = JsonNode.Parse(emitted.PayloadJson)!.AsObject();
        var props = parsed["attributes"]!.AsObject();
        props["nan_metric"].Should().BeNull();
        props["pos_inf"].Should().BeNull();
        props["neg_inf_f"].Should().BeNull();
        props["exact_dec"]!.GetValue<decimal>().Should().Be(12.345m);
    }

    private Task<AlertEvaluationResult> EvaluateAtAsync(AlertRuleDefinition rule, Feature feature, AlertStateSnapshot? state)
        => new DefaultAlertEvaluator().EvaluateAsync(
            CreateChange(rule, 100, _clock.Now, (state?.LastGeneration ?? 0) + 1),
            feature,
            rule,
            CreateZone(),
            state,
            _clock.Now);
}

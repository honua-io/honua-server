// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Db.Postgres.Features.Alerts;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Alerts;

public sealed partial class AlertChangeGenerationEvaluationTests
{
    private const int ClockLayerId = 386412;

    [IntegrationTest(Timeout = 180000)]
    public async Task GetDwellCandidatesAsync_AfterClockMovesBack_SweepsTimersStampedInTheFuture()
    {
        var now = new DateTimeOffset(2026, 12, 13, 8, 0, 0, TimeSpan.Zero);
        await SeedClockRegressionStatesAsync(now);
        try
        {
            var states = new PostgresAlertStateStore(new TestConnectionProvider(database.DataSource), NullLogger<PostgresAlertStateStore>.Instance);

            var candidates = await states.GetDwellCandidatesAsync(new AlertDwellCandidateQuery(now, AlertEvaluationScopes.EveryRule, 1000));

            candidates.Where(static state => state.LayerId == ClockLayerId).Select(static state => state.ObjectId)
                .Should().BeEquivalentTo([1L, 2L], "future timers are re-evaluated at once; object 3 is still inside its cooldown");
        }
        finally
        {
            await database.ExecuteAsync($"DELETE FROM honua.alert_rules WHERE layer_id = {ClockLayerId}");
        }
    }

    private async Task SeedClockRegressionStatesAsync(DateTimeOffset now)
    {
        await using var command = database.DataSource.CreateCommand("""
            DELETE FROM honua.alert_rules WHERE layer_id = @layer;
            INSERT INTO honua.alert_rules
                (rule_id, service_id, layer_id, rule_name, trigger_type, conditions, severity, edition_required, channels, is_active, cooldown_seconds)
            VALUES (38641201, 'clock-jump', @layer, 'dwell', 3, '{"dwellSeconds":300}'::jsonb, 'warning', 2, ARRAY['webhook'], true, 0),
                   (38641202, 'clock-jump', @layer, 'cooldown', 4, '{}'::jsonb, 'warning', 2, ARRAY['webhook'], true, 300);
            INSERT INTO honua.alert_state (rule_id, layer_id, objectid, inside, entered_at, last_generation, threshold_state)
            VALUES (38641201, @layer, 1, true, @now + interval '10 minutes', 1, '{}'::jsonb),
                   (38641202, @layer, 2, false, NULL, 1, jsonb_build_object('pendingDueAt', @now + interval '15 minutes')),
                   (38641202, @layer, 3, false, NULL, 1, jsonb_build_object('pendingDueAt', @now + interval '4 minutes'));
            """);
        command.Parameters.AddWithValue("layer", ClockLayerId);
        command.Parameters.AddWithValue("now", now);
        await command.ExecuteNonQueryAsync();
    }
}

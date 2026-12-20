// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Db.Postgres.Features.Alerts;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Alerts;

public sealed partial class AlertChangeGenerationEvaluationTests
{
    private const int DwellSweepLayerId = 386414;
    private const long CooldownDwellRuleId = 38641401;
    private const long RepeatingDwellRuleId = 38641402;

    [IntegrationTest(Timeout = 180000)]
    public async Task GetDwellCandidatesAsync_ManyFeaturesInside_ReturnsOnlyDueRowsEarliestFirst()
    {
        var now = new DateTimeOffset(2026, 12, 13, 8, 0, 0, TimeSpan.Zero);
        await SeedDwellSweepStatesAsync(now);
        try
        {
            var states = new PostgresAlertStateStore(new TestConnectionProvider(database.DataSource), NullLogger<PostgresAlertStateStore>.Instance);

            var due = await states.GetDwellCandidatesAsync(now, 1000);
            var firstDue = await states.GetDwellCandidatesAsync(now, 1);

            due.Where(static state => state.LayerId == DwellSweepLayerId)
                .Select(static state => (state.RuleId, state.ObjectId))
                .Should().BeEquivalentTo(
                    [(CooldownDwellRuleId, 3L), (CooldownDwellRuleId, 4L), (RepeatingDwellRuleId, 5L), (RepeatingDwellRuleId, 6L)],
                    "rows still in their cooldown or short of the dwell time are not due");
            firstDue.Select(static state => (state.RuleId, state.ObjectId))
                .Should().ContainSingle().Which.Should().Be((RepeatingDwellRuleId, 6L), "a feature that has never alerted goes before one that alerted on the last sweep");
        }
        finally
        {
            await database.ExecuteAsync($"DELETE FROM honua.alert_rules WHERE layer_id = {DwellSweepLayerId}");
        }
    }

    private async Task SeedDwellSweepStatesAsync(DateTimeOffset now)
    {
        await using var command = database.DataSource.CreateCommand("""
            DELETE FROM honua.alert_rules WHERE layer_id = @layer;
            INSERT INTO honua.alert_rules
                (rule_id, service_id, layer_id, rule_name, trigger_type, conditions, severity, edition_required, channels, is_active, cooldown_seconds)
            VALUES (@cooldown_rule, 'dwell-sweep', @layer, 'cooldown dwell', 3, '{"dwellSeconds":300}'::jsonb, 'warning', 2, ARRAY['webhook'], true, 600),
                   (@repeating_rule, 'dwell-sweep', @layer, 'repeating dwell', 3, '{"dwellSeconds":"60"}'::jsonb, 'warning', 2, ARRAY['webhook'], true, 0);
            INSERT INTO honua.alert_state (rule_id, layer_id, objectid, inside, entered_at, last_alert_at, last_generation, threshold_state)
            VALUES (@cooldown_rule, @layer, 1, true, @now - interval '3 hours', @now - interval '1 minute', 1, '{}'::jsonb),
                   (@cooldown_rule, @layer, 2, true, @now - interval '2 minutes', NULL, 1, '{}'::jsonb),
                   (@cooldown_rule, @layer, 3, true, @now - interval '10 minutes', NULL, 1, '{}'::jsonb),
                   (@cooldown_rule, @layer, 4, true, @now - interval '2 hours', @now - interval '20 minutes', 1, '{}'::jsonb),
                   (@repeating_rule, @layer, 5, true, @now - interval '4 hours', @now - interval '30 seconds', 1, '{}'::jsonb),
                   (@repeating_rule, @layer, 6, true, @now - interval '50 minutes', NULL, 1, '{}'::jsonb);
            """);
        command.Parameters.AddWithValue("layer", DwellSweepLayerId);
        command.Parameters.AddWithValue("cooldown_rule", CooldownDwellRuleId);
        command.Parameters.AddWithValue("repeating_rule", RepeatingDwellRuleId);
        command.Parameters.AddWithValue("now", now);
        await command.ExecuteNonQueryAsync();
    }
}

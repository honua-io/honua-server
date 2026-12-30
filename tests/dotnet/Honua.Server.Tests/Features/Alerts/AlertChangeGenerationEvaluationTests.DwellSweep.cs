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
    private const int DwellSweepLayerId = 386414;
    private const long CooldownDwellRuleId = 38641401;
    private const long RepeatingDwellRuleId = 38641402;
    private const int ScopedSweepLayerId = 386415;
    private const long EnterpriseDwellRuleId = 38641501;
    private const long PendingThresholdRuleId = 38641502;
    private const long LongDwellRuleId = 38641503;
    private const long DueDwellRuleId = 38641504;
    private const int InactiveZoneSweepLayerId = 386416;
    private const long InactiveZoneDwellRuleId = 38641601;
    private const long ActiveZoneDwellRuleId = 38641602;

    [IntegrationTest(Timeout = 180000)]
    public async Task GetDwellCandidatesAsync_ManyFeaturesInside_ReturnsOnlyDueRowsEarliestFirst()
    {
        var now = new DateTimeOffset(2026, 12, 13, 8, 0, 0, TimeSpan.Zero);
        await SeedDwellSweepStatesAsync(now);
        try
        {
            var states = new PostgresAlertStateStore(new TestConnectionProvider(database.DataSource), NullLogger<PostgresAlertStateStore>.Instance);

            var due = await states.GetDwellCandidatesAsync(new AlertDwellCandidateQuery(now, AlertEvaluationScopes.EveryRule, 1000));
            var firstDue = await states.GetDwellCandidatesAsync(new AlertDwellCandidateQuery(now, AlertEvaluationScopes.EveryRule, 1));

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

    [IntegrationTest(Timeout = 180000)]
    public async Task GetDwellCandidatesAsync_RulesOutsideScopeAndUnmetLongDwell_AreNotReturned()
    {
        var now = new DateTimeOffset(2026, 12, 13, 8, 0, 0, TimeSpan.Zero);
        await SeedScopedSweepStatesAsync(now);
        try
        {
            var states = new PostgresAlertStateStore(new TestConnectionProvider(database.DataSource), NullLogger<PostgresAlertStateStore>.Instance);
            var proGeofenceScope = new AlertEvaluationScope(
                new HashSet<AlertTriggerType> { AlertTriggerType.Enter, AlertTriggerType.Exit, AlertTriggerType.Dwell },
                AlertEdition.Pro);

            var due = await states.GetDwellCandidatesAsync(new AlertDwellCandidateQuery(now, proGeofenceScope, 1000));

            due.Where(static state => state.LayerId == ScopedSweepLayerId)
                .Select(static state => state.RuleId)
                .Should().ContainSingle().Which.Should().Be(
                    DueDwellRuleId,
                    "rows the sweep would skip, and a dwell time written with leading zeros that has not elapsed, must not be candidates");
        }
        finally
        {
            await database.ExecuteAsync($"DELETE FROM honua.alert_rules WHERE layer_id = {ScopedSweepLayerId}");
        }
    }

    [IntegrationTest(Timeout = 180000)]
    public async Task GetDwellCandidatesAsync_InactiveZone_ExcludesDwellCandidate()
    {
        var now = new DateTimeOffset(2026, 12, 13, 8, 0, 0, TimeSpan.Zero);
        await SeedInactiveZoneSweepStatesAsync(now);
        try
        {
            var states = new PostgresAlertStateStore(new TestConnectionProvider(database.DataSource), NullLogger<PostgresAlertStateStore>.Instance);

            var due = await states.GetDwellCandidatesAsync(new AlertDwellCandidateQuery(now, AlertEvaluationScopes.EveryRule, 1000));

            due.Where(static state => state.LayerId == InactiveZoneSweepLayerId)
                .Select(static state => state.RuleId)
                .Should().ContainSingle().Which.Should().Be(
                    ActiveZoneDwellRuleId,
                    "a dwell rule targeting a deactivated zone must not be selected as a dwell candidate");
        }
        finally
        {
            await database.ExecuteAsync($"""
                DELETE FROM honua.alert_rules WHERE layer_id = {InactiveZoneSweepLayerId};
                DELETE FROM honua.alert_zones WHERE service_id = 'inactive-zone-sweep';
                """);
        }
    }

    private async Task SeedInactiveZoneSweepStatesAsync(DateTimeOffset now)
    {
        await using var command = database.DataSource.CreateCommand("""
            DELETE FROM honua.alert_rules WHERE layer_id = @layer;
            DELETE FROM honua.alert_zones WHERE service_id = 'inactive-zone-sweep';
            WITH inserted_zones AS (
                INSERT INTO honua.alert_zones (service_id, zone_name, geometry, is_active)
                VALUES ('inactive-zone-sweep', 'deactivated', ST_Multi(ST_GeomFromText('POLYGON((-157.88 21.29, -157.88 21.31, -157.85 21.31, -157.85 21.29, -157.88 21.29))', 4326)), false),
                       ('inactive-zone-sweep', 'active', ST_Multi(ST_GeomFromText('POLYGON((-157.88 21.29, -157.88 21.31, -157.85 21.31, -157.85 21.29, -157.88 21.29))', 4326)), true)
                RETURNING zone_id, is_active
            )
            INSERT INTO honua.alert_rules
                (rule_id, service_id, layer_id, zone_id, rule_name, trigger_type, conditions, severity, edition_required, channels, is_active, cooldown_seconds)
            SELECT CASE WHEN is_active THEN @active_rule ELSE @inactive_rule END,
                   'inactive-zone-sweep',
                   @layer,
                   zone_id,
                   CASE WHEN is_active THEN 'active zone dwell' ELSE 'inactive zone dwell' END,
                   3,
                   '{"dwellSeconds":60}'::jsonb,
                   'warning',
                   1,
                   ARRAY['webhook'],
                   true,
                   0
            FROM inserted_zones;
            INSERT INTO honua.alert_state (rule_id, layer_id, objectid, inside, entered_at, last_alert_at, last_generation, threshold_state)
            VALUES (@inactive_rule, @layer, 1, true, @now - interval '10 minutes', NULL, 1, '{}'::jsonb),
                   (@active_rule, @layer, 2, true, @now - interval '10 minutes', NULL, 1, '{}'::jsonb);
            """);
        command.Parameters.AddWithValue("layer", InactiveZoneSweepLayerId);
        command.Parameters.AddWithValue("inactive_rule", InactiveZoneDwellRuleId);
        command.Parameters.AddWithValue("active_rule", ActiveZoneDwellRuleId);
        command.Parameters.AddWithValue("now", now);
        await command.ExecuteNonQueryAsync();
    }

    private async Task SeedScopedSweepStatesAsync(DateTimeOffset now)
    {
        await using var command = database.DataSource.CreateCommand("""
            DELETE FROM honua.alert_rules WHERE layer_id = @layer;
            INSERT INTO honua.alert_rules
                (rule_id, service_id, layer_id, rule_name, trigger_type, conditions, severity, edition_required, channels, is_active, cooldown_seconds)
            VALUES (@enterprise_rule, 'scoped-sweep', @layer, 'enterprise dwell', 3, '{"dwellSeconds":60}'::jsonb, 'warning', 2, ARRAY['webhook'], true, 0),
                   (@threshold_rule, 'scoped-sweep', @layer, 'pending threshold', 4, '{}'::jsonb, 'warning', 1, ARRAY['webhook'], true, 60),
                   (@long_rule, 'scoped-sweep', @layer, 'long dwell', 3, '{"dwellSeconds":"0000000003600"}'::jsonb, 'warning', 1, ARRAY['webhook'], true, 0),
                   (@due_rule, 'scoped-sweep', @layer, 'due dwell', 3, '{"dwellSeconds":60}'::jsonb, 'warning', 1, ARRAY['webhook'], true, 0);
            INSERT INTO honua.alert_state (rule_id, layer_id, objectid, inside, entered_at, last_alert_at, last_generation, threshold_state)
            VALUES (@enterprise_rule, @layer, 1, true, @now - interval '3 hours', NULL, 1, '{}'::jsonb),
                   (@threshold_rule, @layer, 2, false, NULL, @now - interval '3 hours', 1,
                    jsonb_build_object('pendingEdge', 'start', 'pendingDueAt', @now - interval '2 hours')),
                   (@long_rule, @layer, 3, true, @now - interval '30 minutes', NULL, 1, '{}'::jsonb),
                   (@due_rule, @layer, 4, true, @now - interval '10 minutes', NULL, 1, '{}'::jsonb);
            """);
        command.Parameters.AddWithValue("layer", ScopedSweepLayerId);
        command.Parameters.AddWithValue("enterprise_rule", EnterpriseDwellRuleId);
        command.Parameters.AddWithValue("threshold_rule", PendingThresholdRuleId);
        command.Parameters.AddWithValue("long_rule", LongDwellRuleId);
        command.Parameters.AddWithValue("due_rule", DueDwellRuleId);
        command.Parameters.AddWithValue("now", now);
        await command.ExecuteNonQueryAsync();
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

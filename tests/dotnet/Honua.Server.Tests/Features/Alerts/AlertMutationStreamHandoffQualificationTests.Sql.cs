// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Alerts.Domain;
using Npgsql;

namespace Honua.Server.Tests.Features.Alerts;

public sealed partial class AlertMutationStreamHandoffQualificationTests
{
    private static async Task InsertThresholdRuleAsync(NpgsqlDataSource dataSource, long ruleId, RuleTarget target)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO honua.alert_rules
                (rule_id, service_id, layer_id, zone_id, rule_name, trigger_type, conditions,
                 cooldown_seconds, severity, edition_required, channels, is_active)
            VALUES
                (@rule_id, @service_id, @layer_id, NULL, 'handoff threshold', 4,
                 '{"field":"value","operator":">","value":50}'::jsonb, 0, 'warning', 1, ARRAY['webhook'], TRUE)
            """, conn);
        cmd.Parameters.AddWithValue("rule_id", ruleId);
        cmd.Parameters.AddWithValue("service_id", target.ServiceId);
        cmd.Parameters.AddWithValue("layer_id", target.LayerId);
        _ = await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> InsertZoneAsync(NpgsqlDataSource dataSource, string serviceId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO honua.alert_zones (service_id, zone_name, geometry)
            VALUES (@service_id, 'handoff zone', ST_Multi(ST_SetSRID(ST_MakeEnvelope(-1, -1, 1, 1), 4326)))
            RETURNING zone_id
            """, conn);
        cmd.Parameters.AddWithValue("service_id", serviceId);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task InsertGeofenceEnterRuleAsync(NpgsqlDataSource dataSource, long ruleId, GeofenceTarget target)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO honua.alert_rules
                (rule_id, service_id, layer_id, zone_id, rule_name, trigger_type, conditions,
                 cooldown_seconds, severity, edition_required, channels, is_active)
            VALUES
                (@rule_id, @service_id, @layer_id, @zone_id, 'handoff enter', 1,
                 '{}'::jsonb, 0, 'warning', 1, ARRAY['webhook'], TRUE)
            """, conn);
        cmd.Parameters.AddWithValue("rule_id", ruleId);
        cmd.Parameters.AddWithValue("service_id", target.ServiceId);
        cmd.Parameters.AddWithValue("layer_id", target.LayerId);
        cmd.Parameters.AddWithValue("zone_id", target.ZoneId);
        _ = await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> InsertFeatureAndReadGenerationAsync(NpgsqlDataSource dataSource, int layerId, FeaturePoint point)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
            VALUES (@object_id, @layer_id, ST_SetSRID(ST_MakePoint(1, 2), 4326), @attributes::jsonb)
            """, conn);
        cmd.Parameters.AddWithValue("object_id", point.ObjectId);
        cmd.Parameters.AddWithValue("layer_id", layerId);
        cmd.Parameters.AddWithValue("attributes", JsonSerializer.Serialize(new Dictionary<string, long> { ["value"] = point.Value }));
        _ = await cmd.ExecuteNonQueryAsync();
        return await ReadLatestGenerationForObjectAsync(dataSource, layerId, point.ObjectId);
    }

    private static async Task<long> MaxFeatureChangeGenerationAsync(NpgsqlDataSource dataSource)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT COALESCE(MAX(generation), 0) FROM honua.feature_changes", conn);
        return (long)(await cmd.ExecuteScalarAsync() ?? 0L);
    }

    private static async Task<int> ReadLatestLayerIdForObjectAsync(NpgsqlDataSource dataSource, long objectId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT layer_id FROM honua.feature_changes WHERE objectid = @object_id ORDER BY generation DESC LIMIT 1", conn);
        cmd.Parameters.AddWithValue("object_id", objectId);
        return (int)(await cmd.ExecuteScalarAsync() ?? throw new InvalidOperationException($"No feature_changes row for object {objectId}."));
    }

    private static async Task<long> ReadLatestGenerationForObjectAsync(NpgsqlDataSource dataSource, int layerId, long objectId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT generation FROM honua.feature_changes
            WHERE layer_id = @layer_id AND objectid = @object_id AND version_id IS NULL
            ORDER BY generation DESC LIMIT 1
            """, conn);
        cmd.Parameters.AddWithValue("layer_id", layerId);
        cmd.Parameters.AddWithValue("object_id", objectId);
        return (long)(await cmd.ExecuteScalarAsync() ?? throw new InvalidOperationException($"No feature_changes row for layer {layerId}, object {objectId}."));
    }

    private static async Task<List<long>> ReadEventGenerationsAsync(NpgsqlDataSource dataSource, long ruleId)
        => (await ReadEventsForRuleAsync(dataSource, ruleId)).Select(static e => e.Generation).ToList();

    private static async Task<List<AlertEventRow>> ReadEventsForRuleAsync(NpgsqlDataSource dataSource, long ruleId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT event_id, generation, objectid FROM honua.alert_events WHERE rule_id = @rule_id ORDER BY generation, event_id", conn);
        cmd.Parameters.AddWithValue("rule_id", ruleId);
        var rows = new List<AlertEventRow>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new AlertEventRow(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)));
        }

        return rows;
    }

    private static async Task<List<long>> ReadEventsForObjectAsync(NpgsqlDataSource dataSource, long ruleId, long objectId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT event_id FROM honua.alert_events WHERE rule_id = @rule_id AND objectid = @object_id ORDER BY event_id", conn);
        cmd.Parameters.AddWithValue("rule_id", ruleId);
        cmd.Parameters.AddWithValue("object_id", objectId);
        var ids = new List<long>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids;
    }

    private static async Task<int> CountDispatchesForRuleAsync(NpgsqlDataSource dataSource, long ruleId)
        => (await ReadDispatchesForRuleAsync(dataSource, ruleId)).Count;

    private static async Task<List<DispatchRow>> ReadDispatchesForRuleAsync(NpgsqlDataSource dataSource, long ruleId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT d.dispatch_id, d.event_id, d.status, d.attempts, d.last_error, d.delivered_at
            FROM honua.alert_dispatch d INNER JOIN honua.alert_events e ON e.event_id = d.event_id
            WHERE e.rule_id = @rule_id ORDER BY d.dispatch_id
            """, conn);
        cmd.Parameters.AddWithValue("rule_id", ruleId);
        var rows = new List<DispatchRow>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new DispatchRow
            {
                DispatchId = reader.GetInt64(0),
                EventId = reader.GetInt64(1),
                Status = (AlertDispatchStatus)reader.GetInt16(2),
                Attempts = reader.GetInt32(3),
                LastError = reader.IsDBNull(4) ? null : reader.GetString(4),
                DeliveredAt = reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
            });
        }

        return rows;
    }

    private static async Task<long> ReadStateGenerationAsync(NpgsqlDataSource dataSource, StateKey key)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT COALESCE(MAX(last_generation), 0) FROM honua.alert_state
            WHERE rule_id = @rule_id AND layer_id = @layer_id AND objectid = @object_id
            """, conn);
        cmd.Parameters.AddWithValue("rule_id", key.RuleId);
        cmd.Parameters.AddWithValue("layer_id", key.LayerId);
        cmd.Parameters.AddWithValue("object_id", key.ObjectId);
        return (long)(await cmd.ExecuteScalarAsync() ?? 0L);
    }

    private async Task CleanupLayerAsync(int layerId, long ruleId, string workerName)
    {
        await using var conn = await database.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("""
            DELETE FROM honua.alert_event_lifecycle WHERE event_id IN (SELECT event_id FROM honua.alert_events WHERE rule_id = @rule_id OR layer_id = @layer_id);
            DELETE FROM honua.alert_dispatch WHERE event_id IN (SELECT event_id FROM honua.alert_events WHERE rule_id = @rule_id OR layer_id = @layer_id);
            DELETE FROM honua.alert_events WHERE rule_id = @rule_id OR layer_id = @layer_id;
            DELETE FROM honua.alert_state WHERE rule_id = @rule_id OR layer_id = @layer_id;
            DELETE FROM honua.alert_rules WHERE rule_id = @rule_id OR layer_id = @layer_id;
            DELETE FROM honua.feature_changes WHERE layer_id = @layer_id;
            DELETE FROM honua.features WHERE layer_id = @layer_id;
            DELETE FROM honua.alert_worker_checkpoint WHERE worker_name = @worker_name;
            """, conn);
        cmd.Parameters.AddWithValue("layer_id", layerId);
        cmd.Parameters.AddWithValue("rule_id", ruleId);
        cmd.Parameters.AddWithValue("worker_name", workerName);
        _ = await cmd.ExecuteNonQueryAsync();
    }
}

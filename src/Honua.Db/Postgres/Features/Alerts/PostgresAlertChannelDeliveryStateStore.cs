// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Alerts;

// Each statement is a single-row upsert or update, so the row lock serialises concurrent
// dispatcher tasks. Task clocks may disagree slightly, so a window that starts up to one window
// ahead still counts; one further ahead means the clock went backwards and the window restarts
// rather than throttling the channel for the size of the jump.
internal sealed class PostgresAlertChannelDeliveryStateStore : IAlertChannelDeliveryStateStore
{
    private static readonly TimeSpan SendWindowLength = TimeSpan.FromMinutes(1);

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;

    public PostgresAlertChannelDeliveryStateStore(IAdoNetDatabaseConnectionProvider connectionProvider)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
    }

    public async Task<bool> TryCountSendAsync(AlertChannelSendWindow window, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(window);
        const string sql = """
            INSERT INTO honua.alert_channel_state AS s (channel_type, send_window_started_at, send_window_count, updated_at)
            VALUES (@channel_type, @now, 1, @now)
            ON CONFLICT (channel_type) DO UPDATE
            SET send_window_started_at = CASE WHEN COALESCE(s.send_window_started_at BETWEEN @window_floor AND @window_ceiling, false)
                                              THEN s.send_window_started_at ELSE @now END,
                send_window_count = CASE WHEN COALESCE(s.send_window_started_at BETWEEN @window_floor AND @window_ceiling, false)
                                         THEN s.send_window_count + 1 ELSE 1 END,
                updated_at = @now
            WHERE NOT COALESCE(s.send_window_started_at BETWEEN @window_floor AND @window_ceiling, false)
               OR s.send_window_count < @max_sends
            RETURNING 1
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        AddChannel(command, window.Channel);
        command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, window.Now);
        command.Parameters.AddWithValue("window_floor", NpgsqlDbType.TimestampTz, window.Now - SendWindowLength + TimeSpan.FromMicroseconds(1));
        command.Parameters.AddWithValue("window_ceiling", NpgsqlDbType.TimestampTz, window.Now + SendWindowLength);
        command.Parameters.AddWithValue("max_sends", NpgsqlDbType.Integer, window.MaxSends);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    public async Task<DateTimeOffset?> GetCircuitOpenUntilAsync(AlertChannelType channel, CancellationToken cancellationToken = default)
    {
        const string sql = "SELECT circuit_open_until FROM honua.alert_channel_state WHERE channel_type = @channel_type";

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        AddChannel(command, channel);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is DateTime openUntil ? new DateTimeOffset(openUntil, TimeSpan.Zero) : null;
    }

    public async Task<AlertCircuitAdmission> TryAdmitDeliveryAsync(AlertCircuitProbe probe, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(probe);
        const string sql = """
            WITH probe AS (
                UPDATE honua.alert_channel_state
                SET circuit_open_until = @probe_until, updated_at = @now
                WHERE channel_type = @channel_type AND circuit_open_until <= @now
                RETURNING 1
            )
            SELECT CASE
                WHEN EXISTS (SELECT 1 FROM probe) THEN 2
                WHEN NOT EXISTS (
                    SELECT 1 FROM honua.alert_channel_state
                    WHERE channel_type = @channel_type AND circuit_open_until IS NOT NULL) THEN 1
                ELSE 0
            END
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        AddChannel(command, probe.Channel);
        command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, probe.Now);
        command.Parameters.AddWithValue("probe_until", NpgsqlDbType.TimestampTz, probe.ProbeUntil);
        return (AlertCircuitAdmission)Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task CloseCircuitAsync(AlertChannelType channel, CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE honua.alert_channel_state
            SET consecutive_dead_letters = 0, circuit_open_until = NULL, updated_at = now()
            WHERE channel_type = @channel_type
              AND (consecutive_dead_letters <> 0 OR circuit_open_until IS NOT NULL)
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        AddChannel(command, channel);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ResetDeadLetterStreakAsync(AlertChannelType channel, CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE honua.alert_channel_state
            SET consecutive_dead_letters = 0, updated_at = now()
            WHERE channel_type = @channel_type AND consecutive_dead_letters <> 0 AND circuit_open_until IS NULL
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        AddChannel(command, channel);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> RecordDeadLetterAsync(AlertCircuitTrip trip, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(trip);
        const string sql = """
            INSERT INTO honua.alert_channel_state AS s (channel_type, consecutive_dead_letters, circuit_open_until, updated_at)
            VALUES (@channel_type,
                    CASE WHEN @threshold <= 1 THEN 0 ELSE 1 END,
                    CASE WHEN @threshold <= 1 THEN @open_until END,
                    now())
            ON CONFLICT (channel_type) DO UPDATE
            SET consecutive_dead_letters = CASE WHEN s.consecutive_dead_letters + 1 >= @threshold
                                                THEN 0 ELSE s.consecutive_dead_letters + 1 END,
                circuit_open_until = CASE WHEN s.consecutive_dead_letters + 1 >= @threshold
                                          THEN @open_until ELSE s.circuit_open_until END,
                updated_at = now()
            RETURNING consecutive_dead_letters = 0 AND circuit_open_until = @open_until
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        AddChannel(command, trip.Channel);
        command.Parameters.AddWithValue("threshold", NpgsqlDbType.Integer, trip.Threshold);
        command.Parameters.AddWithValue("open_until", NpgsqlDbType.TimestampTz, trip.OpenUntil);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private static void AddChannel(NpgsqlCommand command, AlertChannelType channel)
        => command.Parameters.AddWithValue("channel_type", NpgsqlDbType.Smallint, channel.ToDbValue());
}

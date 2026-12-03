// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Npgsql;

namespace Honua.Server.Tests.Features.Alerts;

internal static class AlertDispatchDeadLetterSeed
{
    private const short DeadLetterStatus = 4;

    // The production schema only accepts a terminal status after a fenced Processing claim, so the
    // seed claims the row first and then dead-letters it, exactly as a failing worker would.
    internal static async Task DeadLetterAsync(this NpgsqlDataSource dataSource, long eventId, int attempts)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            UPDATE honua.alert_dispatch
            SET status = 1, claim_token = @claim_token, updated_at = now()
            WHERE event_id = @event_id;

            UPDATE honua.alert_dispatch
            SET status = @status, attempts = @attempts, last_error = 'seeded failure',
                claim_token = NULL, updated_at = now()
            WHERE event_id = @event_id;
            """, connection);
        command.Parameters.AddWithValue("status", DeadLetterStatus);
        command.Parameters.AddWithValue("attempts", attempts);
        command.Parameters.AddWithValue("event_id", eventId);
        command.Parameters.AddWithValue("claim_token", Guid.NewGuid());
        (await command.ExecuteNonQueryAsync()).Should().BeGreaterThan(0);
    }
}

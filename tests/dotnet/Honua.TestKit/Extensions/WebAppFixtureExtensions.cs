// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Microsoft.AspNetCore.Hosting;

namespace Honua.TestKit.Extensions;

public static class WebAppFixtureExtensions
{
    public static WebAppFixture WithTestAuthorization(this WebAppFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);

        return fixture.ConfigureWebHost(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
        });
    }

    /// <summary>
    /// The feature changes a PostgreSQL install committed for one feature at or after
    /// <paramref name="since"/>, in commit order: the outbox rows the dispatcher publishes.
    /// </summary>
    public static async Task<IReadOnlyList<CommittedFeatureChange>> ReadCommittedFeatureChangesAsync(
        this WebAppFixture fixture,
        int layerId,
        long objectId,
        DateTimeOffset since)
    {
        ArgumentNullException.ThrowIfNull(fixture);

        await using var connection = await fixture.Postgres.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT operation, request_id
            FROM honua.feature_change_outbox
            WHERE layer_id = @layerId AND object_id = @objectId AND created_at >= @since
            ORDER BY created_at, outbox_id
            """;
        command.Parameters.AddWithValue("layerId", layerId);
        command.Parameters.AddWithValue("objectId", objectId);
        command.Parameters.AddWithValue("since", since);
        var changes = new List<CommittedFeatureChange>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            changes.Add(new CommittedFeatureChange(reader.GetString(0), reader.GetString(1)));
        }

        return changes;
    }

    public static async Task<long> InsertFeatureAsync(
        this WebAppFixture fixture,
        int layerId,
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fixture);

        var schema = fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            VALUES (@layerId, NULL, jsonb_build_object('name', @name))
            RETURNING objectid;
            """;
        command.Parameters.AddWithValue("layerId", layerId);
        command.Parameters.AddWithValue("name", name);

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    public static async Task<string?> ReadStoredFeatureNameAsync(
        this WebAppFixture fixture,
        int layerId,
        long objectId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fixture);

        var schema = fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT attributes->>'name' FROM features WHERE layer_id = @layerId AND objectid = @objectId";
        command.Parameters.AddWithValue("layerId", layerId);
        command.Parameters.AddWithValue("objectId", objectId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    public static async Task<long> CountStoredFeaturesByNameAsync(
        this WebAppFixture fixture,
        int layerId,
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fixture);

        var schema = fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT count(*) FROM features WHERE layer_id = @layerId AND attributes->>'name' = @name";
        command.Parameters.AddWithValue("layerId", layerId);
        command.Parameters.AddWithValue("name", name);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    public static async Task<long> CountStoredFeaturesAsync(
        this WebAppFixture fixture,
        int layerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fixture);

        var schema = fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM features WHERE layer_id = @layerId";
        command.Parameters.AddWithValue("layerId", layerId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    public static async Task<int> UpdateStoredFeatureNameAsync(
        this WebAppFixture fixture,
        int layerId,
        long objectId,
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fixture);

        var schema = fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE features
            SET attributes = jsonb_set(attributes, '{name}', to_jsonb(@name::text))
            WHERE layer_id = @layerId AND objectid = @objectId;
            """;
        command.Parameters.AddWithValue("layerId", layerId);
        command.Parameters.AddWithValue("objectId", objectId);
        command.Parameters.AddWithValue("name", name);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

public sealed record CommittedFeatureChange(string Operation, string RequestId);

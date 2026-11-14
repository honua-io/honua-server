// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Npgsql;

namespace Honua.ControlPlane;

internal sealed record ReleaseImageObservation(string ImageUri, string ReleaseVersion, DateTimeOffset FirstSeenAt);

internal sealed class PostgresReleaseImageHistory(NpgsqlDataSource dataSource)
{
    internal async Task RecordAsync(ReleaseImageObservation observation, CancellationToken cancellationToken = default)
    {
        if (!ReleaseImageDigest.TryParse(observation.ImageUri, out var repository, out var digest))
        {
            throw new ArgumentException("Release image history requires a complete immutable image reference.", nameof(observation));
        }

        await using var command = dataSource.CreateCommand("""
            INSERT INTO honua.release_image_history (image_uri, release_version, first_seen_at)
            VALUES (@image, @version, @observed)
            ON CONFLICT (image_uri) DO NOTHING
            """);
        command.Parameters.AddWithValue("image", $"{repository}@sha256:{digest}");
        command.Parameters.AddWithValue("version", observation.ReleaseVersion);
        command.Parameters.AddWithValue("observed", observation.FirstSeenAt.ToUniversalTime());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task<IReadOnlyList<ReleaseImageObservation>> ReadAsync(CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT image_uri, release_version, first_seen_at
            FROM honua.release_image_history
            ORDER BY first_seen_at DESC, image_uri
            """);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var observations = new List<ReleaseImageObservation>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            observations.Add(new ReleaseImageObservation(reader.GetString(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2)));
        }
        return observations;
    }
}

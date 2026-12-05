// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Security.Domain;
using Npgsql;
using CoreSslMode = Honua.Core.Features.Security.Domain.SslMode;

namespace Honua.Db.Postgres.Features.Security;

// A secret-referenced connection string often carries no SSL mode (AWS-format JSON secrets never do), so the
// mode chosen on the connection applies to it. When the connection requires encryption the stricter of the two
// modes wins, so a secret can tighten the session but never weaken the connection's certificate checks.
internal static class StoredSslModeApplier
{
    public static string Apply(DataConnection connection, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (string.IsNullOrWhiteSpace(connectionString)
            || string.IsNullOrWhiteSpace(connection.SecretRef)
            || connection.SslMode < CoreSslMode.Require
            || !IsPostgresFamily(connection.Provider)
            || !TryParse(connectionString, out var builder))
        {
            return connectionString;
        }

        var storedMode = PostgresConnectionDriver.MapSslMode(connection.SslMode);
        if (builder.SslMode >= storedMode)
        {
            return connectionString;
        }

        builder.SslMode = storedMode;
        return builder.ConnectionString;
    }

    private static bool IsPostgresFamily(string? provider)
        => DataProviderNames.Normalize(provider) is DataProviderNames.Postgis or DataProviderNames.PostgreSql or DataProviderNames.Redshift;

    private static bool TryParse(string connectionString, out NpgsqlConnectionStringBuilder builder)
    {
        try
        {
            builder = new NpgsqlConnectionStringBuilder(connectionString);
            return true;
        }
        catch (ArgumentException)
        {
            builder = null!;
            return false;
        }
    }
}

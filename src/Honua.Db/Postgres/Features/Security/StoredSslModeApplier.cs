// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Security.Domain;
using Npgsql;
using CoreSslMode = Honua.Core.Features.Security.Domain.SslMode;

namespace Honua.Db.Postgres.Features.Security;

// A secret-referenced connection string often carries no SSL mode (AWS-format JSON secrets never do), so the
// mode chosen on the connection applies to it. An SSL mode named in the secret itself is left for validation to
// judge, and the stored mode only ever tightens the session.
internal static class StoredSslModeApplier
{
    public static string Apply(DataConnection connection, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (string.IsNullOrWhiteSpace(connectionString)
            || string.IsNullOrWhiteSpace(connection.SecretRef)
            || connection.SslMode < CoreSslMode.Require
            || !IsPostgresFamily(connection.Provider)
            || !TryParse(connectionString, out var builder)
            || NamesSslMode(connectionString))
        {
            return connectionString;
        }

        builder.SslMode = PostgresConnectionDriver.MapSslMode(connection.SslMode);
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

    private static bool NamesSslMode(string connectionString)
    {
        var supplied = new DbConnectionStringBuilder { ConnectionString = connectionString };
        foreach (string keyword in supplied.Keys)
        {
            if (keyword.Replace(" ", string.Empty, StringComparison.Ordinal).Equals("sslmode", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

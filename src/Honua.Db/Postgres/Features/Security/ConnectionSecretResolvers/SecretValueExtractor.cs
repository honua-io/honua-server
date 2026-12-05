// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Npgsql;

namespace Honua.Db.Postgres.Features.Security.ConnectionSecretResolvers;

internal static class SecretValueExtractor
{
    private const string DefaultDatabase = "postgres";

    private const int DefaultPort = 5432;

    public static string ExtractValue(string rawSecret)
    {
        if (string.IsNullOrWhiteSpace(rawSecret))
        {
            throw new InvalidOperationException("Secret value is empty.");
        }

        var trimmed = rawSecret.Trim();
        if (!trimmed.StartsWith('{'))
        {
            return rawSecret;
        }

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            var root = document.RootElement;

            if (TryGetStringProperty(root, "connectionString", out var connectionString))
            {
                return connectionString!;
            }

            if (TryGetStringProperty(root, "ConnectionString", out connectionString))
            {
                return connectionString!;
            }

            if (TryBuildConnectionString(root, out connectionString))
            {
                return connectionString!;
            }

            return rawSecret;
        }
        catch (JsonException)
        {
            return rawSecret;
        }
    }

    private static bool TryGetStringProperty(JsonElement root, string propertyName, out string? value)
    {
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty(propertyName, out var property) &&
            property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString();
            return !string.IsNullOrWhiteSpace(value);
        }

        value = null;
        return false;
    }

    // AWS's JSON form for database secrets: {username, password, host, port, engine, dbname?}. RDS-created secrets
    // omit dbname, and sslmode is optional; without it the connection's own SSL mode applies later.
    private static bool TryBuildConnectionString(JsonElement root, out string? connectionString)
    {
        connectionString = null;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!TryGetStringProperty(root, "username", out var username) ||
            !TryGetStringProperty(root, "password", out var password) ||
            !TryGetStringProperty(root, "host", out var host))
        {
            return false;
        }

        if (!TryGetStringProperty(root, "dbname", out var database) &&
            !TryGetStringProperty(root, "database", out database))
        {
            database = DefaultDatabase;
        }

        if (!TryGetPort(root, out var port))
        {
            return false;
        }

        // Build via NpgsqlConnectionStringBuilder so values containing ';' or '='
        // (Secrets Manager generated passwords can include both) are quoted/escaped
        // instead of corrupting the string or injecting extra connection parameters.
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = host,
            Port = port,
            Username = username,
            Password = password,
            Database = database
        };

        if (TryGetStringProperty(root, "sslmode", out var sslMode))
        {
            if (!TryParseSslMode(sslMode!, out var parsedSslMode))
            {
                return false;
            }

            builder.SslMode = parsedSslMode;
        }

        connectionString = builder.ConnectionString;
        return true;
    }

    // AWS writes the port as a number; hand-written secrets often quote it.
    private static bool TryGetPort(JsonElement root, out int port)
    {
        port = DefaultPort;
        if (!root.TryGetProperty("port", out var property))
        {
            return true;
        }

        return property.ValueKind switch
        {
            JsonValueKind.Number => property.TryGetInt32(out port),
            JsonValueKind.String => int.TryParse(property.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out port),
            _ => false,
        };
    }

    // Accepts libpq spellings ("verify-full") as well as Npgsql's ("VerifyFull").
    private static bool TryParseSslMode(string value, out SslMode sslMode)
        => Enum.TryParse(value.Replace("-", string.Empty, StringComparison.Ordinal), ignoreCase: true, out sslMode)
            && Enum.IsDefined(sslMode);
}

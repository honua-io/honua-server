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

            return BuildConnectionString(root) ?? rawSecret;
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
    private static string? BuildConnectionString(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !TryGetStringProperty(root, "username", out var username) ||
            !TryGetStringProperty(root, "password", out var password) ||
            !TryGetStringProperty(root, "host", out var host) ||
            ReadPort(root) is not { } port)
        {
            return null;
        }

        if (!TryGetStringProperty(root, "dbname", out var database) &&
            !TryGetStringProperty(root, "database", out database))
        {
            database = DefaultDatabase;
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

        return ApplySecretSslMode(root, builder) ? builder.ConnectionString : null;
    }

    // False when the secret names an SSL mode that is not one.
    private static bool ApplySecretSslMode(JsonElement root, NpgsqlConnectionStringBuilder builder)
    {
        if (!TryGetStringProperty(root, "sslmode", out var sslMode))
        {
            return true;
        }

        if (ParseSslMode(sslMode!) is not { } parsedSslMode)
        {
            return false;
        }

        builder.SslMode = parsedSslMode;
        return true;
    }

    // AWS writes the port as a number; hand-written secrets often quote it. Null when the port is unreadable.
    private static int? ReadPort(JsonElement root)
    {
        if (!root.TryGetProperty("port", out var property))
        {
            return DefaultPort;
        }

        return property.ValueKind switch
        {
            JsonValueKind.Number when property.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(property.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var quoted) => quoted,
            _ => null,
        };
    }

    // Accepts libpq spellings ("verify-full") as well as Npgsql's ("VerifyFull").
    private static SslMode? ParseSslMode(string value)
        => Enum.TryParse<SslMode>(value.Replace("-", string.Empty, StringComparison.Ordinal), ignoreCase: true, out var sslMode)
            && Enum.IsDefined(sslMode)
                ? sslMode
                : null;
}

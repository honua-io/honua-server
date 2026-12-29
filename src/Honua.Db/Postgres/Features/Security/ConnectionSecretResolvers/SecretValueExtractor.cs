// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Npgsql;

namespace Honua.Db.Postgres.Features.Security.ConnectionSecretResolvers;

internal static class SecretValueExtractor
{
    private const string DefaultPostgresDatabase = "postgres";

    private const int DefaultPostgresPort = 5432;
    private const int DefaultSqlServerPort = 1433;
    private const int DefaultMySqlPort = 3306;
    private const int DefaultOraclePort = 1521;

    private readonly record struct SecretEndpoint
    {
        public required string Host { get; init; }
        public int? Port { get; init; }
        public string? Database { get; init; }
        public required string Username { get; init; }
        public required string Password { get; init; }
    }

    private enum PortStatus
    {
        Missing,
        Valid,
        Invalid,
    }

    private readonly record struct PortReadResult(PortStatus Status, int? Port);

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
        var portResult = ReadPort(root);
        if (root.ValueKind != JsonValueKind.Object ||
            !TryGetStringProperty(root, "username", out var username) ||
            !TryGetStringProperty(root, "password", out var password) ||
            !TryGetStringProperty(root, "host", out var host) ||
            !portResult.Status.Equals(PortStatus.Valid) && !portResult.Status.Equals(PortStatus.Missing))
        {
            return null;
        }

        if (!TryGetStringProperty(root, "dbname", out var database))
        {
            TryGetStringProperty(root, "database", out database);
        }

        var endpoint = new SecretEndpoint
        {
            Host = host!,
            Port = portResult.Port,
            Database = database,
            Username = username!,
            Password = password!,
        };
        TryGetStringProperty(root, "engine", out var engine);
        return engine?.Trim().ToLowerInvariant() switch
        {
            null or "" or "postgres" or "postgresql" or "postgis" or "redshift" or "aurora-postgresql"
                => BuildPostgresConnectionString(root, endpoint),
            "sqlserver" or "sql-server" or "mssql"
                => BuildSqlServerConnectionString(endpoint),
            "mysql" or "mariadb" or "aurora-mysql"
                => BuildMySqlConnectionString(endpoint),
            "oracle" or "oracle-ee" or "oracle-se2" or "oracle-se1" or "oracle-se"
                => BuildOracleConnectionString(endpoint),
            _ => null,
        };
    }

    private static string? BuildPostgresConnectionString(JsonElement root, SecretEndpoint endpoint)
    {
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = endpoint.Host,
            Port = endpoint.Port ?? DefaultPostgresPort,
            Username = endpoint.Username,
            Password = endpoint.Password,
            Database = endpoint.Database ?? DefaultPostgresDatabase
        };

        return ApplySecretSslMode(root, builder) ? builder.ConnectionString : null;
    }

    private static string BuildSqlServerConnectionString(SecretEndpoint endpoint)
    {
        var port = endpoint.Port ?? DefaultSqlServerPort;
        var builder = new DbConnectionStringBuilder
        {
            ["Data Source"] = $"{endpoint.Host},{port.ToString(CultureInfo.InvariantCulture)}",
            ["User ID"] = endpoint.Username,
            ["Password"] = endpoint.Password
        };
        if (!string.IsNullOrWhiteSpace(endpoint.Database))
        {
            builder["Initial Catalog"] = endpoint.Database;
        }

        return builder.ConnectionString;
    }

    private static string BuildMySqlConnectionString(SecretEndpoint endpoint)
    {
        var port = endpoint.Port ?? DefaultMySqlPort;
        var builder = new DbConnectionStringBuilder
        {
            ["Server"] = endpoint.Host,
            ["Port"] = port.ToString(CultureInfo.InvariantCulture),
            ["User ID"] = endpoint.Username,
            ["Password"] = endpoint.Password
        };
        if (!string.IsNullOrWhiteSpace(endpoint.Database))
        {
            builder["Database"] = endpoint.Database;
        }

        return builder.ConnectionString;
    }

    private static string? BuildOracleConnectionString(SecretEndpoint endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint.Database))
        {
            return null;
        }

        var port = endpoint.Port ?? DefaultOraclePort;
        var builder = new DbConnectionStringBuilder
        {
            ["Data Source"] = $"{endpoint.Host}:{port.ToString(CultureInfo.InvariantCulture)}/{endpoint.Database}",
            ["User Id"] = endpoint.Username,
            ["Password"] = endpoint.Password
        };
        return builder.ConnectionString;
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

    // AWS writes the port as a number; hand-written secrets often quote it. Invalid when unreadable or out of range.
    private static PortReadResult ReadPort(JsonElement root)
    {
        if (!root.TryGetProperty("port", out var property))
        {
            return new PortReadResult(PortStatus.Missing, null);
        }

        var parsed = property.ValueKind switch
        {
            JsonValueKind.Number when property.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(property.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var quoted) => quoted,
            _ => (int?)null,
        };
        return parsed is >= 1 and <= 65535
            ? new PortReadResult(PortStatus.Valid, parsed)
            : new PortReadResult(PortStatus.Invalid, null);
    }

    // Accepts libpq spellings ("verify-full") as well as Npgsql's ("VerifyFull").
    private static SslMode? ParseSslMode(string value)
        => Enum.TryParse<SslMode>(value.Replace("-", string.Empty, StringComparison.Ordinal), ignoreCase: true, out var sslMode)
            && Enum.IsDefined(sslMode)
                ? sslMode
                : null;
}

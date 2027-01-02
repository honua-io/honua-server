// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Npgsql;
using CoreSslMode = Honua.Core.Features.Security.Domain.SslMode;

namespace Honua.Db.Postgres.Features.Security;

internal sealed class PostgresConnectionStringBuilder : IDatabaseConnectionStringBuilder
{
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Performance", "CA1822:MarkMembersAsStatic", Justification = "Method is part of interface contract")]
    public string BuildConnectionString(
        string host,
        int port,
        string databaseName,
        string username,
        string password,
        CoreSslMode sslMode)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new ArgumentException("Host is required.", nameof(host));
        }

        if (string.IsNullOrWhiteSpace(databaseName))
        {
            throw new ArgumentException("Database name is required.", nameof(databaseName));
        }

        if (string.IsNullOrWhiteSpace(username))
        {
            throw new ArgumentException("Username is required.", nameof(username));
        }

        ArgumentNullException.ThrowIfNull(password);

        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = host,
            Port = port,
            Database = databaseName,
            Username = username,
            Password = password,
            SslMode = MapSslMode(sslMode)
        };

        return builder.ConnectionString;
    }

    private static Npgsql.SslMode MapSslMode(CoreSslMode sslMode) =>
        sslMode switch
        {
            CoreSslMode.Disable => Npgsql.SslMode.Disable,
            CoreSslMode.Allow => Npgsql.SslMode.Allow,
            CoreSslMode.Prefer => Npgsql.SslMode.Prefer,
            CoreSslMode.Require => Npgsql.SslMode.Require,
            CoreSslMode.VerifyCa => Npgsql.SslMode.VerifyCA,
            CoreSslMode.VerifyFull => Npgsql.SslMode.VerifyFull,
            _ => throw new ArgumentOutOfRangeException(nameof(sslMode), sslMode, "Unsupported SSL mode.")
        };
}

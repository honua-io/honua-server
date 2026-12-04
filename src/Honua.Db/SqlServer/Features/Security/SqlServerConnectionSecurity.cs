// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Data.SqlClient;

namespace Honua.Db.SqlServer.Features.Security;

internal static class SqlServerConnectionSecurity
{
    public static string RequireEncryption(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException("The SQL Server connection settings are invalid.");
        }

        if (builder.TrustServerCertificate || !string.IsNullOrEmpty(builder.HostNameInCertificate) ||
            !string.IsNullOrEmpty(builder.ServerCertificate))
        {
            throw new InvalidOperationException("SQL Server requires certificate chain and endpoint hostname validation.");
        }

        if (builder.Encrypt != SqlConnectionEncryptOption.Strict)
        {
            builder.Encrypt = SqlConnectionEncryptOption.Mandatory;
        }

        return builder.ConnectionString;
    }
}

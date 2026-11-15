// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using CoreSslMode = Honua.Core.Features.Security.Domain.SslMode;

namespace Honua.Db.Postgres.Features.Security;

/// <summary>Trusted primary-database handle; credentials remain in the primary provider.</summary>
internal sealed class ManagedDatabaseConnection : DataConnection
{
    private readonly IPrimaryDatabaseConnectionProvider _provider;

    public ManagedDatabaseConnection(IPrimaryDatabaseConnectionProvider provider)
    {
        _provider = provider;
        var settings = new NpgsqlConnectionStringBuilder(provider.GetConnectionString());
        ConnectionId = ManagedDataConnection.ConnectionId;
        Id = ConnectionId.ToString("D");
        Name = ManagedDataConnection.Name;
        Description = "Honua managed import database (configured by the deployment)";
        CreatedBy = "honua-server";
        Host = settings.Host ?? string.Empty;
        Port = settings.Port;
        DatabaseName = settings.Database ?? string.Empty;
        Username = settings.Username ?? string.Empty;
        SslMode = (CoreSslMode)(int)settings.SslMode;
        SslRequired = settings.SslMode >= Npgsql.SslMode.Require;
    }

    public string ResolveConnectionString() => _provider.GetConnectionString();
}

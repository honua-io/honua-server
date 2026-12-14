// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Honua.Server.Tests.Features.OperationsToolset;

// A registered connection to the fixture's catalog database, which layer publishing resolves
// tables through.
internal static class CatalogPublishConnection
{
    public static Task<Guid> CreateAsync(WebAppFixture fixture, string registeredBy)
        => CreateAsync(fixture, registeredBy, $"{fixture.CurrentSchema},public");

    // A null search path leaves table resolution to the schema each request names.
    public static async Task<Guid> CreateAsync(WebAppFixture fixture, string registeredBy, string? searchPath)
    {
        using var scope = fixture.Services.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<ISecureConnectionRegistry>();
        var encryption = scope.ServiceProvider.GetRequiredService<IConnectionEncryptionService>();
        var connection = new NpgsqlConnectionStringBuilder(fixture.Postgres.ConnectionString)
        {
            SearchPath = searchPath
        };
        var connectionId = Guid.NewGuid();
        var encrypted = await encryption.EncryptConnectionStringAsync(connectionId, connection.ConnectionString);
        var dataConnection = DataConnection.CreateWithEncryptedCredentials(
            "mcp-publish-" + Guid.NewGuid().ToString("N"), connection.Host!, connection.Port,
            connection.Database!, connection.Username!, encrypted, await encryption.GetCurrentKeyVersionAsync(),
            registeredBy, sslRequired: false, sslMode: Honua.Core.Features.Security.Domain.SslMode.Disable);
        dataConnection.ConnectionId = connectionId;
        var created = await registry.CreateConnectionAsync(dataConnection);
        return created.ConnectionId;
    }

    // Publishing also writes the global compatibility catalog outside the fixture schema, so the
    // connection's services are removed before the connection they reference.
    public static async Task DeleteAsync(WebAppFixture fixture, Guid connectionId)
    {
        await fixture.Postgres.ApplyGlobalSeedSqlAsync(
            "DELETE FROM honua.services WHERE connection_id = @connectionId;",
            command => command.Parameters.AddWithValue("connectionId", connectionId));
        using var scope = fixture.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ISecureConnectionRegistry>().DeleteConnectionAsync(connectionId);
    }
}

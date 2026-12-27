// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security.Domain;
using Honua.Db.Oracle.Features.FeatureStore.Services;
using Honua.Db.Oracle.Features.HealthCheck;
using Microsoft.Extensions.Logging.Abstractions;
using Oracle.ManagedDataAccess.Client;
using Testcontainers.Oracle;
using Xunit;

namespace Honua.Db.Oracle.Tests;

[Trait("Category", "Oracle")]
public sealed class OracleDatabaseHealthCheckerIntegrationTests
{
    [RequiredOracleEnvironmentFact]
    public async Task IsDatabaseHealthyAsync_AgainstRealOracleFree_ReturnsTrue()
    {
        await using var container = new OracleBuilder()
            .WithImage("gvenzl/oracle-free:23-faststart")
            .Build();
        await container.StartAsync();

        var checker = new OracleDatabaseHealthChecker(
            new StaticOracleConnectionFactory(container.GetConnectionString()),
            NullLogger<OracleDatabaseHealthChecker>.Instance);

        var healthy = await checker.IsDatabaseHealthyAsync(CancellationToken.None);

        Assert.True(healthy);
    }

    private sealed class StaticOracleConnectionFactory(string connectionString) : IOracleConnectionFactory
    {
        public async Task<OracleConnection> OpenAsync(DataConnection? dataConnection, CancellationToken cancellationToken)
        {
            var connection = new OracleConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Postgres.Features.Admin;
using Honua.Db.Postgres.Features.Security;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.PostgreSql;

namespace Honua.Db.Postgres.Tests.Features.Admin;

// A plain PostgreSQL database without the PostGIS extension: the connection test must say so, and table
// discovery must refuse with that reason instead of failing on the missing geometry_columns view.
public sealed class PostGisMissingConnectionTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _database = new PostgreSqlBuilder("postgres:16-alpine").Build();

    public Task InitializeAsync() => _database.StartAsync();

    public Task DisposeAsync() => _database.DisposeAsync().AsTask();

    [IntegrationTest]
    public async Task DiagnoseConnectionAsync_DatabaseWithoutPostGis_ReportsPostGisMissing()
    {
        var driver = new PostgresConnectionDriver(NullLogger<PostgresConnectionDriver>.Instance);

        var outcome = await driver.DiagnoseConnectionAsync(_database.GetConnectionString());

        outcome.IsHealthy.Should().BeFalse();
        outcome.FailureReason.Should().Be(ConnectionFailureReason.PostGisMissing);
    }

    [IntegrationTest]
    public async Task DiagnoseConnectionAsync_WrongPassword_ReportsAuthenticationFailed()
    {
        var driver = new PostgresConnectionDriver(NullLogger<PostgresConnectionDriver>.Instance);
        var wrongPassword = new Npgsql.NpgsqlConnectionStringBuilder(_database.GetConnectionString()) { Password = "not-the-password" };

        var outcome = await driver.DiagnoseConnectionAsync(wrongPassword.ConnectionString);

        outcome.FailureReason.Should().Be(ConnectionFailureReason.AuthenticationFailed);
    }

    [IntegrationTest]
    public async Task DiscoverPostGisTablesAsync_DatabaseWithoutPostGis_RefusesWithPostGisMissing()
    {
        var discovery = new PostgreSqlTableDiscoveryService(NullLogger<PostgreSqlTableDiscoveryService>.Instance);

        var act = () => discovery.DiscoverPostGisTablesAsync(_database.GetConnectionString());

        var refusal = (await act.Should().ThrowAsync<DataConnectionUnusableException>()).Which;
        refusal.Reason.Should().Be(ConnectionFailureReason.PostGisMissing);
        refusal.ClientMessage.Should().StartWith("PostGIS is not installed in this database.");
    }
}

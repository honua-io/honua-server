// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Infrastructure.Middleware;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Server.Tests.Features.Infrastructure.Errors;

// The driver's own exceptions, not hand-made ones: the server tells the cases apart by their texts.
[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class DatabaseFailureLogTests(DatabaseFixtureAdapter database) : IClassFixture<DatabaseFixtureAdapter>
{
    private const string RequestPath = "/collections/parcels/items";

    [IntegrationTest]
    public async Task QueryThatOutlastsTheCommandTimeout_IsLoggedAsADatabaseThatDidNotAnswerInTime()
    {
        await using var connection = await database.DataSource.OpenConnectionAsync();
        await using var slowQuery = new NpgsqlCommand("SELECT pg_sleep(20)", connection) { CommandTimeout = 1 };

        var line = await WarningForAsync(() => slowQuery.ExecuteNonQueryAsync());

        AssertLine(line, "The database accepted the connection but did not answer in time for {RequestPath}");
    }

    [IntegrationTest]
    public async Task RequestThatFindsNoFreeConnection_IsLoggedAsAFullPool()
    {
        await using var pool = NpgsqlDataSource.Create(
            new NpgsqlConnectionStringBuilder(database.ConnectionString) { MaxPoolSize = 1, MinPoolSize = 0, Timeout = 1 });
        await using var onlyConnection = await pool.OpenConnectionAsync();

        var line = await WarningForAsync(async () => await pool.OpenConnectionAsync());

        AssertLine(line, "No database connection became free in this server's pool for {RequestPath}");
    }

    [IntegrationTest]
    public async Task RequestThatCannotReachTheDatabase_IsLoggedAsAnUnavailableDatabaseWithItsCause()
    {
        await using var unreachable = NpgsqlDataSource.Create(
            new NpgsqlConnectionStringBuilder(database.ConnectionString) { Host = "127.0.0.1", Port = 1, Timeout = 2 });

        var line = await WarningForAsync(async () => await unreachable.OpenConnectionAsync());

        AssertLine(line, "Database unavailable for {RequestPath}");
    }

    private static void AssertLine(CapturedLogEvent line, string expectedStart)
    {
        Assert.StartsWith(expectedStart, line.Properties["{OriginalFormat}"]?.ToString(), StringComparison.Ordinal);
        Assert.Equal(RequestPath, line.Properties["RequestPath"]);
        Assert.IsType<NpgsqlException>(line.Exception);
    }

    private static async Task<CapturedLogEvent> WarningForAsync(Func<Task> failingRead)
    {
        using var logs = new LogEventCapture();
        using var host = await new HostBuilder()
            .ConfigureWebHost(web => web.UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddLogging(logging => logging.AddProvider(logs));
                    services.Configure<LimitsOptions>(_ => { });
                })
                .Configure(app =>
                {
                    app.UseGlobalExceptionHandling();
                    app.Run(_ => failingRead());
                }))
            .StartAsync();

        using var response = await host.GetTestClient().GetAsync(RequestPath);

        Assert.Equal(503, (int)response.StatusCode);
        return Assert.Single(logs.Events, entry =>
            entry.Level == LogLevel.Warning && entry.Category == typeof(GlobalExceptionMiddleware).FullName);
    }
}

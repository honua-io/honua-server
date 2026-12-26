// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Health;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Mixins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Honua.Server.Tests.Features.Infrastructure.Resilience;

[Protocol(TestProtocols.Health)]
public sealed class HealthProbesDuringDatabaseOutageTests
{
    public enum DatabaseOutage
    {
        Stopped,
        Hung,
    }

    private static readonly TimeSpan _loadBalancerTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _configurationStaleAfter = TimeSpan.FromSeconds(2);

    [IntegrationTheory]
    [InlineData(DatabaseOutage.Stopped)]
    [InlineData(DatabaseOutage.Hung)]
    [Operation(Operations.LivenessCheck)]
    [Operation(Operations.ReadinessCheck)]
    [Endpoint("GET /healthz/live")]
    [Endpoint("GET /healthz/ready")]
    public async Task ProductionHost_WhenDatabaseIsUnavailable_StaysLiveAndReportsNotReady(DatabaseOutage outage)
    {
        await using var container = new PostgreSqlBuilder()
            .WithImage(PostgresFixture.DefaultImage)
            .WithDatabase("honua_probe_outage_test")
            .WithUsername("postgres")
            .WithPassword("outage_test_password")
            .WithLabel("honua.test.owner", "honua-server")
            .Build();
        await container.StartAsync();
        await using var factory = CreateProductionHost(container.GetConnectionString());
        using var client = factory.CreateClient();
        await AssertLiveAsync(client);

        if (outage == DatabaseOutage.Hung)
        {
            await container.PauseAsync();
        }
        else
        {
            await container.StopAsync();
        }

        try
        {
            await Task.Delay(_configurationStaleAfter + TimeSpan.FromSeconds(2));

            await AssertLiveAsync(client);
            await AssertNotReadyBecauseOfDatabaseAsync(client);
            await AssertLiveAsync(client);
        }
        finally
        {
            if (outage == DatabaseOutage.Hung)
            {
                await container.UnpauseAsync();
            }
        }
    }

    private static async Task AssertLiveAsync(HttpClient client)
    {
        using var timeout = new CancellationTokenSource(_loadBalancerTimeout);
        using var response = await client.GetAsync("/healthz/live", timeout.Token);
        response.StatusCode.Should().Be(HttpStatusCode.OK, "liveness describes the process, not its database");
        (await response.Content.ReadAsStringAsync(timeout.Token)).Should().Be("Healthy");
    }

    private static async Task AssertNotReadyBecauseOfDatabaseAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/healthz/ready");
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.GetValues(ReadinessReasonCodes.HeaderName)
            .Should().ContainSingle().Which.Should().Be(ReadinessReasonCodes.DatabaseUnavailable);
    }

    private static WebApplicationFactory<Program> CreateProductionHost(string containerConnectionString)
    {
        var connectionString = new NpgsqlConnectionStringBuilder(containerConnectionString) { Timeout = 3 }.ToString();
        var settings = WebAppFixturePostgresWiringMixin.BuildAppConfigurationDictionary(
            connectionString,
            new Dictionary<string, string?>(ManagedKeyCustodyFixtureExtensions.BootstrapSettings)
            {
                ["HONUA_SKIP_MIGRATIONS"] = "false",
                ["HONUA_TEST_SCHEMA_HEADERS"] = "false",
                ["HONUA_ADMIN_PASSWORD"] = WebAppFixture.ProductionAdminPassword,
                // The standard install's setting; it entitles the output cache that every probe passes through.
                ["Licensing:Mode"] = "Disabled",
                ["Public:BaseUrl"] = "https://localhost",
                ["ConfigurationGeneration:StaleAfter"] = _configurationStaleAfter.ToString("c"),
            });
        return ConfiguredWebApplicationFactory.Create(
            builder =>
            {
                foreach (var (key, value) in settings)
                {
                    builder.UseSetting(key, value);
                }

                builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(settings));
                builder.ConfigureTestServices(ManagedKeyCustodyFixtureExtensions.ConfigureServices);
            },
            Environments.Production,
            settings.AsReadOnly());
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Identity.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Infrastructure.Configuration;
using Honua.Server.Tests.Features.Infrastructure.ControlPlane;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Infrastructure.Configuration;

[Protocol(TestProtocols.Infrastructure)]
[Operation(Operations.TestInfrastructure)]
public sealed class ConfigurationGenerationPollingTests(DatabaseFixtureAdapter database)
    : IClassFixture<DatabaseFixtureAdapter>
{
    [IntegrationTest]
    public async Task GetCurrentGenerationAsync_AfterInitialPoll_ServesCachedGenerationWithoutDatabaseReads()
    {
        await using var harness = await CreateHarnessAsync();
        var registry = new OidcRuntimeProviderRegistry();
        using var refresh = new ConfigurationRuntimeRefresh(harness.CreateConfigurationDocuments(), registry);
        var source = new RequestConfigurationGeneration(refresh, new HttpContextAccessor());

        var initial = await source.GetGenerationAsync(CancellationToken.None);
        refresh.ObservedGeneration.Should().Be(initial);

        // Advance generation from a separate connection (simulating another ECS task).
        await harness.ExecuteAsync(
            $"INSERT INTO {harness.Table("configuration_documents")} (kind, key, payload) VALUES ('test', 'remote', decode('01', 'hex'))");

        // Steady-state requests must NOT hit Postgres on every request; they read the cached generation.
        (await source.GetGenerationAsync(CancellationToken.None)).Should().Be(initial);
        (await source.GetGenerationAsync(CancellationToken.None)).Should().Be(initial);

        // When the single background poll tick runs, the new generation is observed.
        var polled = await refresh.RefreshAsync(CancellationToken.None);
        polled.Should().Be(initial + 1);
        (await source.GetGenerationAsync(CancellationToken.None)).Should().Be(initial + 1);
    }

    [IntegrationTest]
    public async Task BackgroundPoller_AdvancesGenerationAndReloadsOidcProvidersOnPollInterval()
    {
        await using var harness = await CreateHarnessAsync();
        var registry = new OidcRuntimeProviderRegistry();
        var documents = harness.CreateConfigurationDocuments();
        using var refresh = new ConfigurationRuntimeRefresh(documents, registry);

        await using var provider = new ServiceCollection()
            .AddSingleton(harness.DataSource)
            .AddSingleton(refresh)
            .BuildServiceProvider();

        using var poller = new ConfigurationGenerationPollingService(
            provider,
            Options.Create(new ConfigurationGenerationOptions { PollInterval = TimeSpan.FromMilliseconds(50) }),
            NullLogger<ConfigurationGenerationPollingService>.Instance);

        using var cts = new CancellationTokenSource();
        await poller.StartAsync(cts.Token);
        try
        {
            await WaitUntilAsync(() => refresh.ObservedGeneration.HasValue, TimeSpan.FromSeconds(5));
            var initial = refresh.ObservedGeneration!.Value;
            registry.Current.Should().BeEmpty();

            await harness.CreateOidcStore().CreateProviderAsync(PolledProvider());

            await WaitUntilAsync(() => refresh.ObservedGeneration >= initial + 1, TimeSpan.FromSeconds(5));

            refresh.ObservedGeneration.Should().Be(initial + 1);
            registry.Current.Should().ContainSingle().Which.ClientId.Should().Be("polled-client");
        }
        finally
        {
            await cts.CancelAsync();
            await poller.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }

        poller.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue("stopping ends the poll loop without a fault");
    }

    [IntegrationTest]
    public async Task GetCurrentGenerationAsync_AfterLocalWrite_RefreshesImmediatelyForWritingTask()
    {
        await using var harness = await CreateHarnessAsync();
        var documents = harness.CreateConfigurationDocuments();
        var registry = new OidcRuntimeProviderRegistry();
        using var refresh = new ConfigurationRuntimeRefresh(documents, registry);

        var initial = await refresh.GetCurrentGenerationAsync(CancellationToken.None);

        var oidcStore = new PostgresOidcProviderStore(documents);
        await oidcStore.CreateProviderAsync(new OidcProviderConfiguration
        {
            ProviderId = Guid.NewGuid(),
            Name = "Local IdP",
            ProviderType = "Generic",
            Authority = "https://local.example.com",
            ClientId = "local-client",
            ClientSecret = "secret",
            Enabled = true
        });

        // Writing task immediately observes its own write without waiting for the background poll.
        var afterLocalWrite = await refresh.GetCurrentGenerationAsync(CancellationToken.None);
        afterLocalWrite.Should().Be(initial + 1);
        registry.Current.Should().ContainSingle().Which.ClientId.Should().Be("local-client");
    }

    private Task<ControlPlaneStateHarness> CreateHarnessAsync()
        => ControlPlaneStateHarness.CreateAsync(database, nameof(ConfigurationGenerationPollingTests));

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(15);
        }

        condition().Should().BeTrue($"condition did not become true within {timeout.TotalMilliseconds:F0} ms");
    }

    private static OidcProviderConfiguration PolledProvider() => new()
    {
        ProviderId = Guid.NewGuid(),
        Name = "Polled IdP",
        ProviderType = "Generic",
        Authority = "https://idp.example.com",
        ClientId = "polled-client",
        ClientSecret = "top-secret",
        Enabled = true
    };
}

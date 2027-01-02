// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Geocoding.Features.Geocoding.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class GeocodingOperationsEndpointsTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateAdminClient();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/operations/geocoding/providers")]
    public async Task GetProviders_ReturnsHealthAndCapabilities()
    {
        var response = await _client.GetAsync("/api/v1/admin/operations/geocoding/providers");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        root.GetProperty("success").GetBoolean().Should().BeTrue();

        var data = root.GetProperty("data");
        data.TryGetProperty("providers", out var providers).Should().BeTrue();
        providers.ValueKind.Should().Be(JsonValueKind.Array);
        data.TryGetProperty("defaultProvider", out _).Should().BeTrue();
        data.TryGetProperty("failoverEnabled", out _).Should().BeTrue();
        data.TryGetProperty("generatedAt", out _).Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/operations/geocoding/configuration")]
    public async Task GetConfiguration_ReturnsConfig()
    {
        var response = await _client.GetAsync("/api/v1/admin/operations/geocoding/configuration");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        root.GetProperty("success").GetBoolean().Should().BeTrue();

        var data = root.GetProperty("data");
        data.TryGetProperty("enabled", out _).Should().BeTrue();
        data.TryGetProperty("defaultProvider", out _).Should().BeTrue();
        data.TryGetProperty("enableFailover", out _).Should().BeTrue();
        data.TryGetProperty("maxFailoverAttempts", out _).Should().BeTrue();
        data.TryGetProperty("enableCaching", out _).Should().BeTrue();
        data.TryGetProperty("cacheExpirationMinutes", out _).Should().BeTrue();
        data.TryGetProperty("defaultTimeoutSeconds", out _).Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/operations/geocoding/providers")]
    public async Task GetProviders_WhenCoordinatorThrows_ReturnsSanitizedError()
    {
        var coordinator = Substitute.For<IGeocodeProviderCoordinator>();
        coordinator.CheckAllProvidersHealthAsync(Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<Honua.Geocoding.Features.Geocoding.Domain.GeocodeProviderHealth>>>(_ =>
                throw new InvalidOperationException("provider secret connection string"));

        var fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IGeocodeProviderCoordinator>();
                services.AddSingleton(coordinator);
            });

        await fixture.InitializeAsync();
        try
        {
            var response = await fixture.CreateAdminClient().GetAsync("/api/v1/admin/operations/geocoding/providers");

            response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            var body = await response.Content.ReadAsStringAsync();
            body.Should().Contain("Geocoding provider health check failed.");
            body.Should().NotContain("provider secret connection string");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/geocoding/providers")]
    [Endpoint("GET /api/v1/admin/operations/geocoding/providers")]
    public async Task GetProviders_WithTwoProvidersAndFailoverDisabled_MatchesAcrossAdminAndOperationsEndpoints()
    {
        var coordinator = CreateTwoProviderCoordinator();
        await using var fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IGeocodeProviderCoordinator>();
                services.AddSingleton(coordinator);
                services.PostConfigure<Honua.Geocoding.Features.Geocoding.Domain.GeocodingConfiguration>(config =>
                {
                    config.DefaultProvider = null;
                    config.EnableFailover = false;
                });
            });
        await fixture.InitializeAsync();
        using var adminClient = fixture.CreateAdminClient();

        using var adminDoc = JsonDocument.Parse(await adminClient.GetStringAsync("/api/v1/admin/geocoding/providers"));
        using var opsDoc = JsonDocument.Parse(await adminClient.GetStringAsync("/api/v1/admin/operations/geocoding/providers"));

        var adminData = adminDoc.RootElement.GetProperty("data");
        var opsData = opsDoc.RootElement.GetProperty("data");
        adminData.GetProperty("failoverEnabled").GetBoolean().Should().BeFalse();
        opsData.GetProperty("failoverEnabled").GetBoolean().Should().BeFalse();
        adminData.GetProperty("defaultProvider").GetString().Should().Be("provider-a");
        opsData.GetProperty("defaultProvider").GetString().Should().Be("provider-a");
    }

    private static IGeocodeProviderCoordinator CreateTwoProviderCoordinator()
    {
        var providerA = Substitute.For<IGeocodeProvider>();
        providerA.Name.Returns("provider-a");
        providerA.Capabilities.Returns(new Honua.Geocoding.Features.Geocoding.Domain.GeocodeProviderCapabilities());
        var providerB = Substitute.For<IGeocodeProvider>();
        providerB.Name.Returns("provider-b");
        providerB.Capabilities.Returns(new Honua.Geocoding.Features.Geocoding.Domain.GeocodeProviderCapabilities());

        var coordinator = Substitute.For<IGeocodeProviderCoordinator>();
        coordinator.GetAllProviders().Returns([providerA, providerB]);
        coordinator.GetProvider().Returns(providerA);
        coordinator.CheckAllProvidersHealthAsync(Arg.Any<CancellationToken>())
            .Returns([
                new Honua.Geocoding.Features.Geocoding.Domain.GeocodeProviderHealth { ProviderName = "provider-a", IsHealthy = true },
                new Honua.Geocoding.Features.Geocoding.Domain.GeocodeProviderHealth { ProviderName = "provider-b", IsHealthy = true },
            ]);
        return coordinator;
    }
}

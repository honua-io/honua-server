// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Server.Features.Mobile.ScopedChangeFeed;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Mobile.FieldCollection;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Features)]
public sealed class ScopedChangeFeedEndpointsTests(ScopedChangeFeedEndpointsTests.FeedHost host)
    : IClassFixture<ScopedChangeFeedEndpointsTests.FeedHost>
{
    private readonly WebAppFixture _fixture = host.Fixture;
    private readonly HttpClient _client = host.Fixture.Client;

    // The feed asks for a resync once the database's change log passes the retention window, so the
    // host needs a change log that other tests do not write to.
    public sealed class FeedHost : IAsyncLifetime
    {
        internal WebAppFixture Fixture { get; } = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .UsePrivateDatabase();

        public Task InitializeAsync() => Fixture.InitializeAsync();

        public Task DisposeAsync() => Fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/fieldcollection/layers/{layerId}/change-feed")]
    public async Task GetChangeFeed_ValidRequest_ReturnsOkWithNoStore()
    {
        var response = await _client.GetAsync($"/api/v1/fieldcollection/layers/{WebAppFixture.TestLayerId}/change-feed");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.GetProperty("status").GetString().Should().Be("Ok");
        json.RootElement.GetProperty("entries").ValueKind.Should().Be(JsonValueKind.Array);
        json.RootElement.GetProperty("nextCursor").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/fieldcollection/layers/{layerId}/change-feed")]
    public async Task GetChangeFeed_MalformedCursor_ReturnsBadRequest()
    {
        var response = await _client.GetAsync($"/api/v1/fieldcollection/layers/{WebAppFixture.TestLayerId}/change-feed?cursor=garbage");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/fieldcollection/layers/{layerId}/change-feed")]
    public async Task GetChangeFeed_MalformedBbox_ReturnsBadRequest()
    {
        var response = await _client.GetAsync($"/api/v1/fieldcollection/layers/{WebAppFixture.TestLayerId}/change-feed?bbox=10,20,5,30");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/fieldcollection/layers/{layerId}/change-feed")]
    public async Task GetChangeFeed_WithoutProEntitlement_ReturnsPaymentRequired()
    {
        var community = new WebAppFixture().WithTestLicense(HonuaEdition.Community);
        await community.InitializeAsync();
        try
        {
            var response = await community.Client.GetAsync($"/api/v1/fieldcollection/layers/{WebAppFixture.TestLayerId}/change-feed");
            response.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        }
        finally
        {
            await community.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/fieldcollection/layers/{layerId}/change-feed")]
    public async Task GetChangeFeed_RlsDeniedLayer_ReturnsForbidden()
    {
        var denied = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureServices(services =>
                services.AddSingleton<IRowLevelSecurityFilterSource>(new AlwaysDenyRlsSource()));
        await denied.InitializeAsync();
        try
        {
            var response = await denied.Client.GetAsync("/api/v1/fieldcollection/layers/999999/change-feed");
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            await denied.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/fieldcollection/layers/{layerId}/change-feed")]
    public void MapEntry_SridLessWkbWithLayerSrid_PreservesGeometry()
    {
        var wkb = new WKBWriter().Write(new Point(-122.4, 37.8));
        var feature = Feature.Create(42, wkb, ImmutableDictionary<string, object?>.Empty);
        var entry = ScopedChangeEntry.Upsert(generation: 3, feature);

        var mapped = ScopedChangeFeedEndpoints.MapEntry(entry, layerSrid: 4326);

        mapped.Geometry.Should().NotBeNull();
        mapped.Geometry!.Value.GetProperty("type").GetString().Should().Be("Point");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/fieldcollection/layers/{layerId}/change-feed")]
    public void MapEntry_AttributesThatCannotBeWritten_LogsWarning()
    {
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(LogLevel.Warning).Returns(true);
        var attributes = ImmutableDictionary<string, object?>.Empty.Add("undefined", default(JsonElement));
        var entry = ScopedChangeEntry.Upsert(generation: 3, Feature.Create(42, geometry: null, attributes));

        var mapped = ScopedChangeFeedEndpoints.MapEntry(entry, layerSrid: 4326, logger);

        mapped.Attributes.Should().BeNull();
        logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Should().ContainSingle()
            .Which.GetArguments()[0].Should().Be(LogLevel.Warning);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/fieldcollection/layers/{layerId}/change-feed")]
    public void MapEntry_PermissionRevokedTombstone_CoalescesReasonToDeleted()
    {
        var entry = ScopedChangeEntry.Tombstone(42, generation: 5, ScopedTombstoneReason.PermissionRevoked);

        var mapped = ScopedChangeFeedEndpoints.MapEntry(entry, layerSrid: 4326);

        mapped.Kind.Should().Be("Tombstone");
        mapped.TombstoneReason.Should().Be("Deleted");
        mapped.Geometry.Should().BeNull();
        mapped.Attributes.Should().BeNull();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/fieldcollection/layers/{layerId}/change-feed")]
    public void ResolveOptions_ConfiguredSection_OverridesDefaults()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FieldCollection:ChangeFeed:RetentionGenerations"] = "2500",
                ["FieldCollection:ChangeFeed:DefaultPageSize"] = "25",
                ["FieldCollection:ChangeFeed:MaxPageSize"] = "200"
            })
            .Build();

        var options = ScopedChangeFeedEndpoints.ResolveOptions(config);

        options.RetentionGenerations.Should().Be(2500);
        options.DefaultPageSize.Should().Be(25);
        options.MaxPageSize.Should().Be(200);
    }

    public sealed record PageSizeResolutionCase
    {
        public required string MaxPageSize { get; init; }
        public string? DefaultPageSize { get; init; }
        public required int ExpectedDefault { get; init; }
        public required int ExpectedMax { get; init; }
    }

    public static TheoryData<PageSizeResolutionCase> PageSizeResolutionCases => new()
    {
        new() { MaxPageSize = "50", DefaultPageSize = null, ExpectedDefault = 50, ExpectedMax = 50 },
        new() { MaxPageSize = "50", DefaultPageSize = "80", ExpectedDefault = 50, ExpectedMax = 50 },
        new() { MaxPageSize = "0", DefaultPageSize = null, ExpectedDefault = 100, ExpectedMax = 1000 },
        new() { MaxPageSize = "200", DefaultPageSize = "-1", ExpectedDefault = 100, ExpectedMax = 200 },
    };

    [UnitTheory]
    [MemberData(nameof(PageSizeResolutionCases))]
    public void ResolveOptions_PageSizesThatDisagree_YieldAUsableFeed(PageSizeResolutionCase scenario)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FieldCollection:ChangeFeed:MaxPageSize"] = scenario.MaxPageSize,
                ["FieldCollection:ChangeFeed:DefaultPageSize"] = scenario.DefaultPageSize
            })
            .Build();

        var options = ScopedChangeFeedEndpoints.ResolveOptions(config);

        options.DefaultPageSize.Should().Be(scenario.ExpectedDefault);
        options.MaxPageSize.Should().Be(scenario.ExpectedMax);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/fieldcollection/layers/{layerId}/change-feed")]
    public async Task AccessEvaluator_LayerWithJsonFieldAndSrid_PopulatesSecuredQuery()
    {
        var resolver = LayerReadSecurityResolver.FromServices(_fixture.Services);
        var evaluator = new CanonicalScopedChangeAccessEvaluator(resolver);

        var allowed = await evaluator.CanReadLayerAsync(WebAppFixture.TestLayerId, CancellationToken.None);

        allowed.Should().BeTrue();
        evaluator.SecuredQuery.Should().NotBeNull();
        evaluator.SecuredQuery!.Value.IncludeZ.Should().BeTrue();
        evaluator.SecuredQuery.Value.IncludeM.Should().BeTrue();
        evaluator.LayerSrid.Should().BeGreaterThan(0);
    }

    [IntegrationTheory]
    [InlineData("admin:read")]
    [InlineData("admin:approve")]
    [Endpoint("GET /api/v1/fieldcollection/layers/{layerId}/change-feed")]
    public async Task GetChangeFeed_ScopedAdminKey_ReturnsForbidden(string permission)
    {
        await using var strictHost = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            });
        await strictHost.InitializeAsync();
        var store = strictHost.GetService<Honua.Infrastructure.Authentication.IAdminApiKeyStore>();
        var issued = await store.CreateAsync("scoped-change-feed-test", [permission], DateTimeOffset.UtcNow.AddHours(1), "admin", CancellationToken.None);
        using var scopedClient = strictHost.CreateClient();
        scopedClient.DefaultRequestHeaders.Clear();
        scopedClient.DefaultRequestHeaders.Add("X-API-Key", issued.Key);

        using var response = await scopedClient.GetAsync($"/api/v1/fieldcollection/layers/{WebAppFixture.TestLayerId}/change-feed");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private sealed class AlwaysDenyRlsSource : IRowLevelSecurityFilterSource
    {
        public bool IsCallerRead => true;

        public Task<SqlFragment?> ResolveAsync(MetadataV2Object resource, CancellationToken cancellationToken = default)
            => Task.FromResult<SqlFragment?>(null);
    }
}

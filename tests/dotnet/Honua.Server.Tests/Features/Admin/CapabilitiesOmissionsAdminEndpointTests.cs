// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Capabilities;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using NSubstitute;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Metadata)]
public sealed class CapabilitiesOmissionsAdminEndpointTests(DatabaseFixtureAdapter database)
    : IClassFixture<DatabaseFixtureAdapter>
{
    private const string AdminPassword = "capabilities-omissions-admin-key";
    private const string SecretErrorMessage = "SECRET_DB_PASSWORD_LEAK_/var/lib/pg";

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/capabilities/omissions")]
    public async Task GetCapabilitiesOmissions_AnonymousCaller_ReturnsUnauthorized()
    {
        await using var fixture = CreateAdminHost(new InMemoryCapabilitiesOmissionStore());
        await fixture.InitializeAsync();

        using var response = await fixture.Client.GetAsync("/api/v1/admin/capabilities/omissions");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/capabilities/omissions")]
    public async Task GetCapabilitiesOmissions_TenantAdminWithoutPlatformAuthority_ReturnsForbidden()
    {
        await using var fixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            })
            .ConfigureServices(services =>
            {
                services.RemoveAll<ICapabilitiesOmissionStore>();
                services.AddSingleton<ICapabilitiesOmissionStore>(new InMemoryCapabilitiesOmissionStore());
                services.Configure<TenantContextOptions>(options => options.Enabled = true);
                services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, PlatformAdminTestAuthentication>(
                    PlatformAdminTestAuthentication.SchemeName, _ => { });
                services.PostConfigure<AuthorizationOptions>(options =>
                {
                    var policy = new AuthorizationPolicyBuilder(PlatformAdminTestAuthentication.SchemeName)
                        .RequireAuthenticatedUser().RequireRole("admin").Build();
                    options.AddPolicy(AuthenticationExtensions.AdminPolicy, policy);
                    options.AddPolicy(AuthenticationExtensions.AdminPolicyAlias, policy);
                });
            });
        await fixture.InitializeAsync();

        using var tenantClient = fixture.CreateClient(c =>
            c.DefaultRequestHeaders.Add(PlatformAdminTestAuthentication.IdentityHeader, "tenant-admin"));
        using var response = await tenantClient.GetAsync("/api/v1/admin/capabilities/omissions");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().Contain("platform_admin_required");
    }

    [IntegrationTheory]
    [InlineData("limit=0")]
    [InlineData("limit=-5")]
    [InlineData("limit=501")]
    [InlineData("limit=abc")]
    [InlineData("protocol=INVALID!")]
    [InlineData("scope=")]
    [InlineData("resourceId=")]
    [Endpoint("GET /api/v1/admin/capabilities/omissions")]
    public async Task GetCapabilitiesOmissions_InvalidQueryParameters_ReturnsBadRequest(string queryString)
    {
        await using var fixture = CreateAdminHost(new InMemoryCapabilitiesOmissionStore());
        await fixture.InitializeAsync();

        using var client = fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
        using var response = await client.GetAsync($"/api/v1/admin/capabilities/omissions?{queryString}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/capabilities/omissions")]
    public async Task PostgresStore_TwoReplicas_ShareOmissionsRefreshExpireAndEnforceBounds()
    {
        await using var schema = await IsolatedOmissionSchema.CreateAsync(database);
        var start = new DateTimeOffset(2026, 12, 20, 2, 0, 0, TimeSpan.Zero);
        var clockA = new ManualTimeProvider(start);
        var clockB = new ManualTimeProvider(start);
        var options = Options.Create(new CapabilitiesOmissionStoreOptions { EntryTtl = TimeSpan.FromMinutes(10), MaxEntries = 2 });
        var replicaA = new PostgresCapabilitiesOmissionStore(schema.Database, options, clockA);
        var replicaB = new PostgresCapabilitiesOmissionStore(schema.Database, options, clockB);

        await AssertSharedSanitizedRecordAsync(replicaA, replicaB, start);
        clockB.Advance(TimeSpan.FromMinutes(3));
        await AssertRefreshAcrossReplicasAsync(replicaA, replicaB, start, clockB.GetUtcNow());
        await AssertEvictionAndExpiryAsync(replicaA, replicaB, clockA, clockB);
    }

    private static async Task AssertSharedSanitizedRecordAsync(
        PostgresCapabilitiesOmissionStore replicaA,
        PostgresCapabilitiesOmissionStore replicaB,
        DateTimeOffset start)
    {
        await replicaA.RecordAsync(NewRecord("res-projected", "WFS", "svc-extents", $"InvalidOperationException: {SecretErrorMessage}", start));
        var observedOnB = await replicaB.ListAsync(new CapabilitiesOmissionQuery());
        observedOnB.Should().ContainSingle();
        observedOnB[0].ResourceId.Should().Be("res-projected");
        observedOnB[0].Protocol.Should().Be("wfs");
        observedOnB[0].Scope.Should().Be("svc-extents");
        observedOnB[0].ErrorClass.Should().Be(CapabilitiesOmissionSanitizer.UnknownErrorClass);
        observedOnB[0].ObservedAt.Should().Be(start);
    }

    private static async Task AssertRefreshAcrossReplicasAsync(
        PostgresCapabilitiesOmissionStore replicaA,
        PostgresCapabilitiesOmissionStore replicaB,
        DateTimeOffset start,
        DateTimeOffset refreshedAt)
    {
        await replicaB.RecordAsync(NewRecord("res-projected", "wfs", "svc-extents", nameof(TimeoutException), refreshedAt));
        var afterSameFailure = await replicaA.ListAsync(new CapabilitiesOmissionQuery());
        afterSameFailure.Should().ContainSingle();
        afterSameFailure[0].ErrorClass.Should().Be(nameof(TimeoutException));
        afterSameFailure[0].ObservedAt.Should().Be(start.AddMinutes(3));
        afterSameFailure[0].ExpiresAt.Should().Be(start.AddMinutes(13));
    }

    private static async Task AssertEvictionAndExpiryAsync(
        PostgresCapabilitiesOmissionStore replicaA,
        PostgresCapabilitiesOmissionStore replicaB,
        ManualTimeProvider clockA,
        ManualTimeProvider clockB)
    {
        clockA.Advance(TimeSpan.FromMinutes(4));
        await replicaA.RecordAsync(NewRecord("res-second", "wms", "svc-extents", nameof(IOException), clockA.GetUtcNow()));
        clockA.Advance(TimeSpan.FromMinutes(1));
        await replicaA.RecordAsync(NewRecord("res-third", "wms", "svc-extents", nameof(IOException), clockA.GetUtcNow()));

        var bounded = await replicaB.ListAsync(new CapabilitiesOmissionQuery());
        bounded.Select(static e => e.ResourceId).Should().Equal("res-third", "res-second");

        clockB.Advance(TimeSpan.FromMinutes(15));
        (await replicaB.ListAsync(new CapabilitiesOmissionQuery())).Should().BeEmpty();
        (await replicaB.DeleteExpiredAsync(10, CancellationToken.None)).Should().Be(2);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/capabilities/omissions")]
    public async Task GetCapabilitiesOmissions_TwoReplicasObserveWfsAndWmsFailures_ListsSanitizedEntriesWithoutChangingEtag()
    {
        await using var schema = await IsolatedOmissionSchema.CreateAsync(database);
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero));
        var options = Options.Create(new CapabilitiesOmissionStoreOptions { EntryTtl = TimeSpan.FromMinutes(15), MaxEntries = 50 });
        var graphProvider = CreateOmissionFixtureGraph();
        var etagBefore = (await graphProvider.GetCurrentAsync(CancellationToken.None)).Etag;

        await using var replicaA = CreateCapabilitiesHost(graphProvider, new PostgresCapabilitiesOmissionStore(schema.Database, options, clock), clock);
        await using var replicaB = CreateCapabilitiesHost(graphProvider, new PostgresCapabilitiesOmissionStore(schema.Database, options, clock), clock);
        await replicaA.InitializeAsync();
        await replicaB.InitializeAsync();

        await AssertWfsAndWmsOmitProjectedLayerAsync(replicaA.Client, replicaB.Client);
        (await graphProvider.GetCurrentAsync(CancellationToken.None)).Etag.Should().Be(etagBefore);

        using var adminClient = replicaA.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
        await AssertAdminListsBothAndFiltersAsync(adminClient, clock.GetUtcNow());

        clock.Advance(TimeSpan.FromMinutes(16));
        using var replicaBAdmin = replicaB.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
        await AssertExpiredOmissionsEmptyAsync(replicaBAdmin);
    }

    private static async Task AssertWfsAndWmsOmitProjectedLayerAsync(HttpClient wfsClient, HttpClient wmsClient)
    {
        using var wfsResponse = await wfsClient.GetAsync("/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0");
        var wfsXml = await wfsResponse.Content.ReadAsStringAsync();
        wfsResponse.StatusCode.Should().Be(HttpStatusCode.OK, wfsXml);
        ExtractLayerTitles(wfsXml, "FeatureType").Should().Equal("healthy_layer");
        wfsXml.Should().NotContain(SecretErrorMessage);

        using var wmsResponse = await wmsClient.GetAsync("/rest/services/capabilities_omissions/MapServer/WMS?SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.3.0");
        var wmsXml = await wmsResponse.Content.ReadAsStringAsync();
        wmsResponse.StatusCode.Should().Be(HttpStatusCode.OK, wmsXml);
        ExtractWmsLayerTitles(wmsXml).Should().Equal("healthy_layer");
        wmsXml.Should().NotContain(SecretErrorMessage);
    }

    private static async Task AssertAdminListsBothAndFiltersAsync(HttpClient adminClient, DateTimeOffset observedAt)
    {
        using var response = await adminClient.GetAsync("/api/v1/admin/capabilities/omissions");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().NotContain(SecretErrorMessage);
        using var json = JsonDocument.Parse(body);
        var projected = json.RootElement.GetProperty("data").GetProperty("omissions").EnumerateArray()
            .Select(item => (
                item.GetProperty("resourceId").GetString(),
                item.GetProperty("protocol").GetString(),
                item.GetProperty("scope").GetString(),
                item.GetProperty("errorClass").GetString(),
                item.GetProperty("observedAt").GetDateTimeOffset()))
            .ToArray();
        projected.Should().BeEquivalentTo(new[]
        {
            ("res-projected_layer", "wfs", "svc-capabilities-omissions", nameof(InvalidOperationException), observedAt),
            ("res-projected_layer", "wms", "svc-capabilities-omissions", nameof(InvalidOperationException), observedAt),
        });

        using var filteredResponse = await adminClient.GetAsync("/api/v1/admin/capabilities/omissions?protocol=wfs");
        var filteredBody = await filteredResponse.Content.ReadAsStringAsync();
        filteredResponse.StatusCode.Should().Be(HttpStatusCode.OK, filteredBody);
        using var filteredJson = JsonDocument.Parse(filteredBody);
        var filtered = filteredJson.RootElement.GetProperty("data").GetProperty("omissions");
        filtered.GetArrayLength().Should().Be(1);
        filtered[0].GetProperty("protocol").GetString().Should().Be("wfs");
    }

    private static async Task AssertExpiredOmissionsEmptyAsync(HttpClient adminClient)
    {
        using var expiredResponse = await adminClient.GetAsync("/api/v1/admin/capabilities/omissions");
        var body = await expiredResponse.Content.ReadAsStringAsync();
        expiredResponse.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var json = JsonDocument.Parse(body);
        json.RootElement.GetProperty("data").GetProperty("omissions").GetArrayLength().Should().Be(0);
    }

    private static CapabilitiesOmissionRecord NewRecord(
        string resourceId,
        string protocol,
        string scope,
        string errorClass,
        DateTimeOffset observedAt) =>
        new()
        {
            ResourceId = resourceId,
            Protocol = protocol,
            Scope = scope,
            ErrorClass = errorClass,
            ObservedAt = observedAt,
        };

    private static WebAppFixture CreateAdminHost(ICapabilitiesOmissionStore store)
        => new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            })
            .ConfigureServices(services =>
            {
                services.RemoveAll<ICapabilitiesOmissionStore>();
                services.AddSingleton(store);
            });

    private static WebAppFixture CreateCapabilitiesHost(
        IMetadataV2GraphProvider graphProvider,
        ICapabilitiesOmissionStore store,
        TimeProvider timeProvider)
        => new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            })
            .ReplaceService<IMetadataV2GraphProvider>(graphProvider)
            .ReplaceService<ICoordinateTransformService>(CreateFailingTransform())
            .ConfigureServices(services =>
            {
                services.RemoveAll<ICapabilitiesOmissionStore>();
                services.AddSingleton(store);
                services.RemoveAll<TimeProvider>();
                services.AddSingleton(timeProvider);
            });

    private static TestMetadataV2GraphProvider CreateOmissionFixtureGraph()
    {
        const string ServiceId = "svc-capabilities-omissions";
        var builder = new TestMetadataV2GraphBuilder().AddService(
            ServiceId,
            "capabilities_omissions",
            protocols: [MetadataV2ServiceProtocols.Wfs20, MetadataV2ServiceProtocols.Wms],
            accessPolicy: new AccessPolicy { AllowAnonymous = true });

        foreach (var (name, layerId, srid) in new[] { ("healthy_layer", 1, 4326), ("projected_layer", 2, 32618) })
        {
            var resourceId = "res-" + name;
            var bindingId = "binding-" + name;
            builder.AddResource(
                    resourceId,
                    name,
                    fields:
                    [
                        new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                        new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = false }
                    ],
                    accessPolicy: new AccessPolicy { AllowAnonymous = true },
                    spatial: new MetadataV2ObjectSpatial
                    {
                        SpatialReference = new MetadataV2SpatialReference { Srid = srid, Crs = $"EPSG:{srid}", IsGeographic = srid == 4326 },
                        GeometryType = MetadataV2GeometryType.Point,
                        Bbox = srid == 4326
                            ? new MetadataV2Bbox { West = -5, South = 40, East = -4, North = 41 }
                            : new MetadataV2Bbox { West = 500_000, South = 4_100_000, East = 600_000, North = 4_200_000 }
                    })
                .AddStorageBinding(bindingId, resourceId, name, storageLayerId: layerId)
                .AddPublication("pub-wfs-" + name, ServiceId, resourceId,
                    layerIndex: layerId, storageBindingId: bindingId, publicationType: MetadataV2LayerType.WfsFeatureType)
                .AddPublication("pub-wms-" + name, ServiceId, resourceId,
                    layerIndex: layerId, storageBindingId: bindingId, publicationType: MetadataV2LayerType.WmsLayer);
        }

        return new TestMetadataV2GraphProvider(builder.Build());
    }

    private static string[] ExtractLayerTitles(string content, string localName)
        => XDocument.Parse(content).Descendants().Where(e => e.Name.LocalName == localName)
            .Select(e => e.Elements().Single(c => c.Name.LocalName == "Title").Value).Order(StringComparer.Ordinal).ToArray();

    private static string[] ExtractWmsLayerTitles(string content)
        => XDocument.Parse(content).Descendants().Where(e => e.Name.LocalName == "Layer" && e.Elements().Any(c => c.Name.LocalName == "Name"))
            .Select(e => e.Elements().Single(c => c.Name.LocalName == "Title").Value).Order(StringComparer.Ordinal).ToArray();

    private static ICoordinateTransformService CreateFailingTransform()
    {
        var transform = Substitute.For<ICoordinateTransformService>();
#pragma warning disable CA2012 // NSubstitute setup invokes ValueTask-returning interface members without awaiting.
        transform.TransformExtentAsync(
                Arg.Any<double>(), Arg.Any<double>(), Arg.Any<double>(), Arg.Any<double>(),
                Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<(double, double, double, double)?>(new InvalidOperationException(SecretErrorMessage)));
        transform.TransformPointAsync(
                Arg.Any<double>(), Arg.Any<double>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<(double, double)?>(new NotSupportedException()));
#pragma warning restore CA2012
        return transform;
    }

    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class IsolatedOmissionSchema(NpgsqlDataSource dataSource, string schemaName, JobStoreDatabase database) : IAsyncDisposable
    {
        public JobStoreDatabase Database { get; } = database;
        public static async Task<IsolatedOmissionSchema> CreateAsync(DatabaseFixtureAdapter fixture)
        {
            var dataSource = NpgsqlDataSource.Create(fixture.ConnectionString);
            var schemaName = $"cap_omit_{Guid.NewGuid():N}";
            await using var create = dataSource.CreateCommand($"CREATE SCHEMA {schemaName}");
            await create.ExecuteNonQueryAsync();
            using var stream = typeof(PostgresCapabilitiesOmissionStore).Assembly
                .GetManifestResourceStream("Honua.Server.Migrations.269_CreateCapabilitiesOmissions.sql")
                ?? throw new InvalidOperationException("Migration 269_CreateCapabilitiesOmissions.sql was not embedded.");
            using var reader = new StreamReader(stream);
            var sql = (await reader.ReadToEndAsync()).Replace("$HonuaSchema$", schemaName, StringComparison.Ordinal);
            await using var migrate = dataSource.CreateCommand(sql);
            await migrate.ExecuteNonQueryAsync();
            return new IsolatedOmissionSchema(dataSource, schemaName, new JobStoreDatabase(dataSource, schemaName));
        }

        public async ValueTask DisposeAsync()
        {
            try { await using var drop = dataSource.CreateCommand($"DROP SCHEMA IF EXISTS {schemaName} CASCADE"); await drop.ExecuteNonQueryAsync(); }
            finally { await dataSource.DisposeAsync(); }
        }
    }
}

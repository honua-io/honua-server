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
        var options = Options.Create(new CapabilitiesOmissionStoreOptions
        {
            EntryTtl = TimeSpan.FromMinutes(10),
            MaxEntries = 2
        });

        var replicaA = new PostgresCapabilitiesOmissionStore(schema.Database, options, clockA);
        var replicaB = new PostgresCapabilitiesOmissionStore(schema.Database, options, clockB);

        // Replica A records a failure with an attempted secret message disguised as error class.
        await replicaA.RecordAsync(new CapabilitiesOmissionRecord(
            "res-projected", "WFS", "svc-extents", $"InvalidOperationException: {SecretErrorMessage}", start));

        // Replica B reads the exact omission written by Replica A, with zero leaked message.
        var observedOnB = await replicaB.ListAsync(new CapabilitiesOmissionQuery());
        observedOnB.Should().ContainSingle();
        observedOnB[0].ResourceId.Should().Be("res-projected");
        observedOnB[0].Protocol.Should().Be("wfs");
        observedOnB[0].Scope.Should().Be("svc-extents");
        observedOnB[0].ErrorClass.Should().Be(CapabilitiesOmissionSanitizer.UnknownErrorClass);
        observedOnB[0].ObservedAt.Should().Be(start);

        // Replica B observes the same failure later: updates single row rather than duplicating.
        clockB.Advance(TimeSpan.FromMinutes(3));
        await replicaB.RecordAsync(new CapabilitiesOmissionRecord(
            "res-projected", "wfs", "svc-extents", nameof(TimeoutException), clockB.GetUtcNow()));

        var afterSameFailure = await replicaA.ListAsync(new CapabilitiesOmissionQuery());
        afterSameFailure.Should().ContainSingle();
        afterSameFailure[0].ErrorClass.Should().Be(nameof(TimeoutException));
        afterSameFailure[0].ObservedAt.Should().Be(start.AddMinutes(3));
        afterSameFailure[0].ExpiresAt.Should().Be(start.AddMinutes(13));

        // MaxEntries = 2 evicts the oldest entry when a third key arrives.
        clockA.Advance(TimeSpan.FromMinutes(4));
        await replicaA.RecordAsync(new CapabilitiesOmissionRecord(
            "res-second", "wms", "svc-extents", nameof(IOException), clockA.GetUtcNow()));
        clockA.Advance(TimeSpan.FromMinutes(1));
        await replicaA.RecordAsync(new CapabilitiesOmissionRecord(
            "res-third", "wms", "svc-extents", nameof(IOException), clockA.GetUtcNow()));

        var bounded = await replicaB.ListAsync(new CapabilitiesOmissionQuery());
        bounded.Select(static e => e.ResourceId).Should().Equal("res-third", "res-second");

        // Entries expire once TTL elapses and DeleteExpiredAsync removes them.
        clockB.Advance(TimeSpan.FromMinutes(15));
        (await replicaB.ListAsync(new CapabilitiesOmissionQuery())).Should().BeEmpty();
        var deleted = await replicaB.DeleteExpiredAsync(10, CancellationToken.None);
        deleted.Should().Be(2);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/capabilities/omissions")]
    public async Task GetCapabilitiesOmissions_TwoReplicasObserveWfsAndWmsFailures_ListsSanitizedEntriesWithoutChangingEtag()
    {
        await using var schema = await IsolatedOmissionSchema.CreateAsync(database);
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero));
        var options = Options.Create(new CapabilitiesOmissionStoreOptions
        {
            EntryTtl = TimeSpan.FromMinutes(15),
            MaxEntries = 50
        });
        var replicaAStore = new PostgresCapabilitiesOmissionStore(schema.Database, options, clock);
        var replicaBStore = new PostgresCapabilitiesOmissionStore(schema.Database, options, clock);
        var graphProvider = CreateOmissionFixtureGraph();
        var etagBefore = (await graphProvider.GetCurrentAsync(CancellationToken.None)).Etag;

        await using var replicaA = CreateCapabilitiesHost(graphProvider, replicaAStore, clock);
        await using var replicaB = CreateCapabilitiesHost(graphProvider, replicaBStore, clock);
        await replicaA.InitializeAsync();
        await replicaB.InitializeAsync();

        // Replica A serves WFS GetCapabilities; projected layer fails and is omitted.
        using (var wfsResponse = await replicaA.Client.GetAsync("/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0"))
        {
            var wfsXml = await wfsResponse.Content.ReadAsStringAsync();
            wfsResponse.StatusCode.Should().Be(HttpStatusCode.OK, wfsXml);
            ExtractLayerTitles(wfsXml, "FeatureType").Should().Equal("healthy_layer");
            wfsXml.Should().NotContain(SecretErrorMessage);
        }

        // Replica B serves WMS GetCapabilities; projected layer fails and is omitted.
        using (var wmsResponse = await replicaB.Client.GetAsync("/rest/services/capabilities_omissions/MapServer/WMS?SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.3.0"))
        {
            var wmsXml = await wmsResponse.Content.ReadAsStringAsync();
            wmsResponse.StatusCode.Should().Be(HttpStatusCode.OK, wmsXml);
            ExtractWmsLayerTitles(wmsXml).Should().Equal("healthy_layer");
            wmsXml.Should().NotContain(SecretErrorMessage);
        }

        // Canonical metadata snapshot ETag is completely unchanged by capabilities GETs.
        var etagAfter = (await graphProvider.GetCurrentAsync(CancellationToken.None)).Etag;
        etagAfter.Should().Be(etagBefore);

        // Replica A's admin endpoint sees both WFS (from A) and WMS (from B) omissions.
        using var adminClient = replicaA.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
        using (var response = await adminClient.GetAsync("/api/v1/admin/capabilities/omissions"))
        {
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            body.Should().NotContain(SecretErrorMessage);

            using var json = JsonDocument.Parse(body);
            var omissions = json.RootElement.GetProperty("data").GetProperty("omissions");
            omissions.GetArrayLength().Should().Be(2);
            var projected = omissions.EnumerateArray()
                .Select(item => (
                    ResourceId: item.GetProperty("resourceId").GetString(),
                    Protocol: item.GetProperty("protocol").GetString(),
                    Scope: item.GetProperty("scope").GetString(),
                    ErrorClass: item.GetProperty("errorClass").GetString(),
                    ObservedAt: item.GetProperty("observedAt").GetDateTimeOffset()))
                .ToArray();

            projected.Should().BeEquivalentTo(new[]
            {
                ("res-projected_layer", "wfs", "svc-capabilities-omissions", nameof(InvalidOperationException), clock.GetUtcNow()),
                ("res-projected_layer", "wms", "svc-capabilities-omissions", nameof(InvalidOperationException), clock.GetUtcNow()),
            });
        }

        // Protocol filter returns only matching entries.
        using (var filteredResponse = await adminClient.GetAsync("/api/v1/admin/capabilities/omissions?protocol=wfs"))
        {
            var body = await filteredResponse.Content.ReadAsStringAsync();
            filteredResponse.StatusCode.Should().Be(HttpStatusCode.OK, body);
            using var json = JsonDocument.Parse(body);
            var omissions = json.RootElement.GetProperty("data").GetProperty("omissions");
            omissions.GetArrayLength().Should().Be(1);
            omissions[0].GetProperty("protocol").GetString().Should().Be("wfs");
        }

        // After TTL expires, Replica B's admin endpoint returns an empty list.
        clock.Advance(TimeSpan.FromMinutes(16));
        using var replicaBAdmin = replicaB.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
        using (var expiredResponse = await replicaBAdmin.GetAsync("/api/v1/admin/capabilities/omissions"))
        {
            var body = await expiredResponse.Content.ReadAsStringAsync();
            expiredResponse.StatusCode.Should().Be(HttpStatusCode.OK, body);
            using var json = JsonDocument.Parse(body);
            json.RootElement.GetProperty("data").GetProperty("omissions").GetArrayLength().Should().Be(0);
        }
    }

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
            .ReplaceService<ICoordinateTransformService>(new FailingProjectedExtentTransform())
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

    private sealed class FailingProjectedExtentTransform : ICoordinateTransformService
    {
        public ValueTask<(double MinX, double MinY, double MaxX, double MaxY)?> TransformExtentAsync(
            double minX, double minY, double maxX, double maxY, int fromSrid, int toSrid, CancellationToken cancellationToken = default)
            => ValueTask.FromException<(double, double, double, double)?>(new InvalidOperationException(SecretErrorMessage));
        public ValueTask<(double X, double Y)?> TransformPointAsync(
            double x, double y, int fromSrid, int toSrid, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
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

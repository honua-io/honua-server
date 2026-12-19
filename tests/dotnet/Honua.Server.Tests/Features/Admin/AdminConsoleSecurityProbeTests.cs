// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Console.Abstractions;
using Honua.Core.Features.Console.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Federation.Abstractions;
using Honua.Core.Features.Federation.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Share.Abstractions;
using Honua.Core.Features.Share.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Federation;
using Honua.Server.Features.Admin.Federation.Connectors;
using Honua.Server.Features.Admin.Share;
using Honua.Server.Features.Console;
using Honua.Server.Features.Console.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class AdminConsoleSecurityProbeTests
{
    private const string PlatformAdminRole = "admin";
    private const string TenantClaimType = "tenant_id";

    private enum CallerScope
    {
        PlatformAdmin,
        TenantBoundAdmin,
    }

    [UnitTest]
    public async Task ExternalServiceDiscovery_TenantBoundAdmin_IsDenied403()
    {
        using var host = await StartTestHostAsync(
            CallerScope.TenantBoundAdmin,
            configureServices: static _ => { },
            mapEndpoints: static endpoints => endpoints.MapExternalServiceDiscoveryEndpoints());

        using var client = host.GetTestClient();
        using var body = new StringContent("""{"url":"https://example.com"}""", Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/v1/admin/external-services/discover", body);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().Contain(PlatformDeployAuthority.DenialCode);
    }

    [UnitTest]
    public async Task CatalogDiscovery_TenantBoundAdmin_IsDenied403()
    {
        var store = Substitute.For<ICatalogDiscoveryRegistryStore>();
        using var host = await StartTestHostAsync(
            CallerScope.TenantBoundAdmin,
            configureServices: services => services.AddSingleton(store),
            mapEndpoints: static endpoints => endpoints.MapCatalogDiscoveryEndpoints());

        using var client = host.GetTestClient();
        var response = await client.GetAsync("/api/v1/console/catalog-endpoints/env-a");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().Contain(PlatformDeployAuthority.DenialCode);
    }

    [UnitTest]
    public async Task FederationListSources_RedactsUserInfoAndQuerySecrets()
    {
        var descriptor = new FederatedSourceDescriptor
        {
            Id = "ext-secret",
            DisplayName = "Secret Source",
            Kind = FederatedSourceKind.EsriRest,
            Endpoint = new Uri("https://svc-user:supersecret@gis.example.com/arcgis/rest/services/Parcels/FeatureServer?token=tok123&apiKey=key456"),
            RemoteLayer = "0",
            RequestTimeout = TimeSpan.FromSeconds(10),
            Enabled = true,
        };
        var registry = Substitute.For<IFederationSourceRegistry>();
        registry.GetSources().Returns(ImmutableArray.Create(descriptor));

        using var host = await StartTestHostAsync(
            CallerScope.PlatformAdmin,
            configureServices: services =>
            {
                services.AddSingleton(registry);
                services.AddSingleton(Substitute.For<IFederationQueryPlanner>());
            },
            mapEndpoints: static endpoints => endpoints.MapFederationEndpoints());

        using var client = host.GetTestClient();
        var response = await client.GetAsync("/api/v1/admin/federation/sources");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var raw = await response.Content.ReadAsStringAsync();
        raw.Should().NotContain("supersecret");
        raw.Should().NotContain("svc-user");
        raw.Should().NotContain("tok123");
        raw.Should().NotContain("key456");
        raw.Should().Contain("https://gis.example.com/arcgis/rest/services/Parcels/FeatureServer");
    }

    [UnitTest]
    public async Task HttpGeoJsonFederatedSourceConnector_OversizedResponse_ThrowsWithoutUnboundedRead()
    {
        var stream = new OversizedCountingStream(40L * 1024 * 1024);
        var handler = new FakeResponseHandler(() =>
        {
            var msg = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(stream),
            };
            msg.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return msg;
        });
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient(HttpGeoJsonFederatedSourceConnector.HttpClientName)
            .Returns(new System.Net.Http.HttpClient(handler));

        var connector = new OgcFeaturesFederatedSourceConnector(
            httpClientFactory,
            NullLogger<OgcFeaturesFederatedSourceConnector>.Instance);
        var request = new FederatedFetchRequest(
            new FederatedSourceDescriptor
            {
                Id = "ogc-big",
                DisplayName = "Big OGC",
                Kind = FederatedSourceKind.OgcWfs,
                Endpoint = new Uri("https://gis.example.com/ogc"),
                RemoteLayer = "parcels",
                RequestTimeout = TimeSpan.FromSeconds(10),
                Enabled = true,
            },
            new FeatureQuery(),
            new FederationQueryPlan
            {
                SourceId = "ogc-big",
                Capabilities = new FederatedSourceCapabilities
                {
                    SupportsAttributeFilterPushdown = false,
                    SupportsSpatialFilterPushdown = false,
                    SupportsExactSpatialRelationshipPushdown = false,
                    SupportsTemporalFilterPushdown = false,
                    SupportsOrderByPushdown = false,
                    SupportsPagingPushdown = false,
                },
                Decisions = ImmutableArray<FederationPredicateDecision>.Empty,
                RequiresLocalJoin = false,
            });

        var act = async () => await connector.FetchAsync(request, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*size limit*");
        stream.BytesRead.Should().BeLessThan(34L * 1024 * 1024);
    }

    [UnitTest]
    public void ProposalEndpoints_SanitizeExecutionPayload_RedactsSensitiveArraysAndCredentialValues()
    {
        var sanitized = ProposalEndpoints.SanitizeExecutionPayload(
            """{"targetId":"ecs-prod","apiKeys":["sk_live_abc"],"tokens":["tok-1"],"endpoint":"https://svc:topsecret@api.example.com/v1","dsn":"Host=db;Password=pw123"}""");

        sanitized.Should().NotBeNull();
        sanitized.Should().NotContain("sk_live_abc");
        sanitized.Should().NotContain("tok-1");
        sanitized.Should().NotContain("topsecret");
        sanitized.Should().NotContain("pw123");

        using var doc = JsonDocument.Parse(sanitized!);
        doc.RootElement.GetProperty("targetId").GetString().Should().Be("ecs-prod");
        doc.RootElement.GetProperty("apiKeys")[0].GetString().Should().Be("[REDACTED]");
        doc.RootElement.GetProperty("tokens")[0].GetString().Should().Be("[REDACTED]");
        doc.RootElement.GetProperty("endpoint").GetString().Should().Be("[REDACTED]");
        doc.RootElement.GetProperty("dsn").GetString().Should().Be("[REDACTED]");
    }

    [UnitTest]
    public async Task ShareAdmin_RejectsCredentialBearingDestinationConfigAndRedactsStoredValues()
    {
        var storedDefinition = new ShareExportDefinition
        {
            ExportId = "exp-1",
            ServiceName = "parcels",
            LayerId = 0,
            DestinationType = ShareExportDestinationType.Webhook,
            DestinationStatus = ShareExportDestinationStatus.Supported,
            DestinationConfig = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["url"] = "https://user:hookpass@hooks.example.com/notify?token=hooktok",
                ["dsn"] = "Host=db.internal;Database=gis;Password=dbpass",
            },
            Format = "geojson",
            Schedule = "0 * * * *",
            ScheduleState = ShareExportScheduleState.Active,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        var store = Substitute.For<IShareExportStore>();
        store.GetDefinitionAsync("exp-1", Arg.Any<CancellationToken>()).Returns(storedDefinition);
        store.AppendRunAsync(Arg.Any<ShareExportRun>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<ShareExportRun>());

        var resolver = Substitute.For<IShareExportDestinationResolver>();
        resolver.Resolve(ShareExportDestinationType.Webhook).Returns(ShareExportDestinationStatus.Supported);

        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.TryCreateAsync(
                Arg.Any<Honua.Core.Features.ControlPlane.Domain.ExecutionJobRecord>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>())
            .Returns(true);
        var jobQueue = Substitute.For<IJobQueue>();

        using var host = await StartTestHostAsync(
            CallerScope.PlatformAdmin,
            configureServices: services =>
            {
                services.AddSingleton(store);
                services.AddSingleton(Substitute.For<IShareTrafficStore>());
                services.AddSingleton(resolver);
                services.AddSingleton(jobStore);
                services.AddSingleton(jobQueue);
                services.AddSingleton(TimeProvider.System);
            },
            mapEndpoints: static endpoints => endpoints.MapShareAdminEndpoints());

        using var client = host.GetTestClient();

        using var createBody = new StringContent(
            """{"serviceName":"parcels","serviceLayerIndex":0,"destinationType":"Webhook","format":"geojson","schedule":"0 * * * *","destinationConfig":{"url":"https://user:hookpass@hooks.example.com/notify?token=hooktok"}}""",
            Encoding.UTF8,
            "application/json");
        var createResponse = await client.PostAsync("/api/v1/admin/share/exports", createBody);
        createResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var getResponse = await client.GetAsync("/api/v1/admin/share/exports/exp-1");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var getRaw = await getResponse.Content.ReadAsStringAsync();
        getRaw.Should().NotContain("hookpass");
        getRaw.Should().NotContain("hooktok");
        getRaw.Should().NotContain("dbpass");

        var triggerResponse = await client.PostAsync("/api/v1/admin/share/exports/exp-1/trigger", null);
        triggerResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var triggerRaw = await triggerResponse.Content.ReadAsStringAsync();
        triggerRaw.Should().NotContain("hookpass");
        triggerRaw.Should().NotContain("hooktok");
    }

    [UnitTest]
    public async Task ConsoleOpenData_SavePageWithNullDistributionElement_Returns400Not500()
    {
        var contentStore = Substitute.For<IConsoleContentStore>();
        contentStore.GetAsync("item-1", Arg.Any<CancellationToken>()).Returns(new ConsoleContentItem
        {
            Id = "item-1",
            Name = "parcels",
            ItemType = ConsoleContentItemType.Layer,
            Visibility = ConsoleVisibility.Public,
        });

        using var host = await StartTestHostAsync(
            CallerScope.PlatformAdmin,
            configureServices: services =>
            {
                services.AddSingleton(contentStore);
                services.AddSingleton(Substitute.For<IConsoleShareStore>());
                services.AddSingleton(Substitute.For<IConsoleOpenDataStore>());
            },
            mapEndpoints: static endpoints => endpoints.MapConsoleOpenDataEndpoints());

        using var client = host.GetTestClient();
        using var body = new StringContent("""{"distributions":[null]}""", Encoding.UTF8, "application/json");
        var response = await client.PutAsync("/api/v1/console/content/item-1/open-data", body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [UnitTest]
    public async Task SceneBimIngest_MalformedMultipartBody_Returns400Not500()
    {
        var entitlementService = Substitute.For<ILicenseEntitlementService>();
        entitlementService.GetSnapshot().Returns(new LicenseSnapshot(
            HonuaEdition.Enterprise,
            IsValid: true,
            LicenseValidationState.Valid,
            ExpiresAt: null,
            LicensedTo: "Test",
            LicenseId: "lic-1",
            IssuedAt: DateTimeOffset.UtcNow,
            Entitlements: [],
            ActiveEntitlementKeys: ImmutableHashSet.Create(FeatureCatalog.SceneBimIngestKey),
            SnapshotVersion: 1,
            KeyId: "k-1"));

        entitlementService.CheckEntitlement(FeatureCatalog.SceneBimIngestKey).Returns(new LicenseEntitlementDecision(
            FeatureCatalog.SceneBimIngestKey,
            IsActive: true,
            HonuaEdition.Enterprise,
            LicenseValidationState.Valid,
            HonuaEdition.Enterprise,
            UpgradeMessage: string.Empty));

        using var host = await StartTestHostAsync(
            CallerScope.PlatformAdmin,
            configureServices: services =>
            {
                services.AddSingleton(entitlementService);
                services.AddSingleton(Options.Create(new Honua.Infrastructure.Scene.SceneGenerationServerOptions()));
                services.AddSingleton<Honua.Infrastructure.Scene.CityGmlScenePublishExecutor>();
            },
            mapEndpoints: static endpoints => endpoints.MapSceneBimIngestEndpoints());

        using var client = host.GetTestClient();
        using var body = new StringContent("not-a-valid-multipart-body", Encoding.UTF8);
        body.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=test-boundary");
        var response = await client.PostAsync("/api/v1/admin/scenes/ingest/citygml", body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private static async Task<IHost> StartTestHostAsync(
        CallerScope callerScope,
        Action<IServiceCollection> configureServices,
        Action<IEndpointRouteBuilder> mapEndpoints)
    {
        var host = new HostBuilder()
            .ConfigureWebHost(webHost =>
            {
                webHost.UseTestServer()
                    .ConfigureServices(services =>
                    {
                        services.AddRouting();
                        services.AddLogging();
                        services.AddApiVersioning();
                        services.AddAuthorization(options =>
                        {
                            options.AddPolicy(AuthenticationExtensions.AdminPolicy, policy => policy.RequireAuthenticatedUser());
                        });
                        services.AddSingleton<IOptions<TenantContextOptions>>(
                            Options.Create(new TenantContextOptions { Enabled = true }));
                        configureServices(services);
                    })
                    .Configure(app =>
                    {
                        app.Use(async (context, next) =>
                        {
                            var claims = new List<Claim>
                            {
                                new(ClaimTypes.NameIdentifier, callerScope == CallerScope.TenantBoundAdmin ? "tenant-admin-1" : "platform-admin-1"),
                                new(ClaimTypes.Role, PlatformAdminRole),
                            };
                            if (callerScope == CallerScope.TenantBoundAdmin)
                            {
                                claims.Add(new Claim(TenantClaimType, "tenant-a"));
                            }
                            context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
                            await next().ConfigureAwait(false);
                        });
                        app.UseRouting();
                        app.UseAuthorization();
                        app.UseEndpoints(mapEndpoints);
                    });
            })
            .Build();

        await host.StartAsync();
        return host;
    }

    private sealed class FakeResponseHandler(Func<HttpResponseMessage> factory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(factory());
    }

    private sealed class OversizedCountingStream(long totalBytes) : Stream
    {
        private long _position;
        public long BytesRead => _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => totalBytes;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var remaining = totalBytes - _position;
            if (remaining <= 0)
            {
                return 0;
            }
            var toRead = (int)Math.Min(buffer.Length, remaining);
            buffer[..toRead].Fill((byte)' ');
            _position += toRead;
            return toRead;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Read(buffer.Span));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

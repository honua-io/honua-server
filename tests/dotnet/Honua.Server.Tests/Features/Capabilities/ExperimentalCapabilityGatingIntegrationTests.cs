// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Capabilities;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace Honua.Server.Tests.Features.Capabilities;

[Protocol(TestProtocols.Infrastructure)]
[Operation(Operations.Metadata)]
public sealed class ExperimentalCapabilityGatingIntegrationTests(
    ExperimentalCapabilityGatingIntegrationTests.DisabledPostureHost disabledPosture)
    : IClassFixture<ExperimentalCapabilityGatingIntegrationTests.DisabledPostureHost>
{
    private static readonly string[] ExperimentalCapabilityIds =
    [
        "serve.3d-tiles-scene",
        "serve.i3s-scene",
        "serve.3d-geovolumes",
        "scene.catalog",
        "scene.bim-ingest",
        "scene.pointcloud-ingest",
        // temporal.* is GA (Implemented), so it is not experimental-gated.
        // sync.offline is not experimental-gated either.
        // alerts.geofence is Preview in 2026.1 and is asserted separately below.
        // Realtime feature streams are Experimental: they deliver from the PostgreSQL event log.
        "realtime.feature-streams",
        // versioning.branch (VMS REST surface) is gated Preview.
        "versioning.branch",
        // security.mtls is experimental: the always-on client-certificate scheme/RBAC layer
        // interposes on admin requests regardless of bearer-token validity.
        "security.mtls",
    ];

    [IntegrationTest]
    [Endpoint("GET /api/v1/capabilities/manifest")]
    public async Task Manifest_WhenLifecycleFlagsAreEmpty_ReportsEveryAdoptedCapabilityUnavailable()
    {
        // Registry-derived manifest (the production composition) with experimental OFF:
        // every built-experimental capability resolves experimental-disabled, so the
        // manifest omits it entirely (wire-compatible absence), while the in-release
        // capabilities stay present.
        var fixture = disabledPosture.Share();
        await fixture.InitializeAsync();

        try
        {
            using var client = fixture.CreateClient();
            using var response = await client.GetAsync("/api/v1/capabilities/manifest");

            response.StatusCode.Should().Be(HttpStatusCode.OK);

            using var document = await ReadDocumentAsync(response);
            var root = document.RootElement;

            // codeql[cs/linq/missed-select]: asserts each experimental capability stayed disabled
            foreach (var experimentalId in ExperimentalCapabilityIds)
            {
                var experimental = GetCapability(root, experimentalId);
                experimental.GetProperty("lifecycle").GetString().Should().Be("experimental");
                experimental.GetProperty("available").GetBoolean().Should().BeFalse();
                experimental.GetProperty("reasonCode").GetString().Should().Be("experimental-disabled");
            }

            // codeql[cs/linq/missed-select]: asserts each opt-in preview capability stayed disabled
            foreach (var previewId in new[] { "alerts.geofence", "sync.offline", "serve.ogc-api-edr" })
            {
                var preview = GetCapability(root, previewId);
                preview.GetProperty("lifecycle").GetString().Should().Be("preview");
                preview.GetProperty("optInRequired").GetBoolean().Should().BeTrue();
                preview.GetProperty("available").GetBoolean().Should().BeFalse();
                preview.GetProperty("reasonCode").GetString().Should().Be("experimental-disabled");
            }

            // codeql[cs/linq/missed-select]: asserts each in-release preview capability stayed available
            foreach (var previewId in new[] { "serve.wmts", "serve.ogc-api-coverages" })
            {
                var preview = GetCapability(root, previewId);
                preview.GetProperty("lifecycle").GetString().Should().Be("preview");
                preview.GetProperty("optInRequired").GetBoolean().Should().BeFalse();
                preview.GetProperty("available").GetBoolean().Should().BeTrue();
                AssertNotLifecycleDisabled(preview);
            }

            // ImageServer and SensorThings are GA: default available, no opt-in, reported as implemented.
            foreach (var gaId in new[] { "serve.geoservices-imageserver", "serve.sensorthings" })
            {
                var ga = GetCapability(root, gaId);
                ga.GetProperty("lifecycle").GetString().Should().Be("implemented");
                ga.GetProperty("optInRequired").GetBoolean().Should().BeFalse();
                ga.GetProperty("available").GetBoolean().Should().BeTrue();
                AssertNotLifecycleDisabled(ga);
            }

            // In-release capabilities are unaffected by the flip — still served.
            HasCapability(root, "query.features").Should().BeTrue();
            HasCapability(root, "edit.features").Should().BeTrue();
            HasCapability(root, "package.metadata-v2").Should().BeTrue();
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/capabilities/manifest")]
    public async Task Manifest_WhenExperimentalEnabledPerCapability_IncludesExactlyThatCapability()
    {
        // Opt a single experimental capability in (global switch still OFF). It must
        // reappear in the served manifest while its experimental siblings stay omitted —
        // proving the gate is a real, per-capability lever, not an always-off constant.
        // (sync.offline is not a valid experimental control, so this uses
        // versioning.branch, which remains built-experimental.)
        var fixture = CreateFixture(
            experimentalGlobalEnabled: false,
            perCapabilityEnabled: "versioning.branch").ShareSchemaWith(disabledPosture.SchemaOwner);
        await fixture.InitializeAsync();

        try
        {
            using var client = fixture.CreateClient();
            using var response = await client.GetAsync("/api/v1/capabilities/manifest");

            response.StatusCode.Should().Be(HttpStatusCode.OK);

            using var document = await ReadDocumentAsync(response);
            var root = document.RootElement;

            AssertNotLifecycleDisabled(GetCapability(root, "versioning.branch"));

            foreach (var stillDisabled in ExperimentalCapabilityIds.Where(
                id => !string.Equals(id, "versioning.branch", StringComparison.Ordinal)))
            {
                GetCapability(root, stillDisabled).GetProperty("reasonCode").GetString()
                    .Should().Be("experimental-disabled", "{0} was not opted in", stillDisabled);
            }
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/capabilities/manifest")]
    public async Task Manifest_WhenCustomerAlertingAndRealtimePreviewsOptedIn_DeclaresPreviewLifecycle()
    {
        var fixture = CreateFixture(experimentalGlobalEnabled: true)
            .ShareSchemaWith(disabledPosture.SchemaOwner);
        await fixture.InitializeAsync();

        try
        {
            using var client = fixture.CreateClient();
            using var response = await client.GetAsync("/api/v1/capabilities/manifest");
            response.StatusCode.Should().Be(HttpStatusCode.OK);

            using var document = await ReadDocumentAsync(response);
            foreach (var id in new[] { "alerts.geofence", "realtime.feature-streams", "serve.sensorthings",
                "serve.geoservices-imageserver", "serve.wmts", "serve.ogc-api-coverages", "serve.ogc-api-edr" })
            {
                var capability = document.RootElement.GetProperty("capabilities")
                    .EnumerateArray()
                    .Single(item => item.GetProperty("id").GetString() == id);
                capability.GetProperty("lifecycle").GetString().Should().Be(id switch
                {
                    "serve.geoservices-imageserver" or "serve.sensorthings" => "implemented",
                    "realtime.feature-streams" => "experimental",
                    _ => "preview",
                });
                capability.GetProperty("optInRequired").GetBoolean().Should().Be(
                    id is not ("serve.geoservices-imageserver" or "serve.sensorthings" or "serve.wmts" or "serve.ogc-api-coverages"));
            }
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("serve.3d-tiles-scene")]
    [InlineData("serve.i3s-scene")]
    [InlineData("serve.3d-geovolumes")]
    [InlineData("scene.catalog")]
    [InlineData("scene.bim-ingest")]
    [InlineData("scene.pointcloud-ingest")]
    [InlineData("alerts.geofence")]
    [InlineData("sync.offline")]
    [InlineData("serve.geoservices-imageserver")]
    [InlineData("serve.wmts")]
    [InlineData("serve.ogc-api-coverages")]
    [InlineData("serve.ogc-api-edr")]
    public async Task Manifest_WhenAdoptedCapabilityIsIndividuallyOptedIn_IsRuntimeEligible(string capabilityId)
    {
        var fixture = CreateFixture(experimentalGlobalEnabled: false, perCapabilityEnabled: capabilityId)
            .ShareSchemaWith(disabledPosture.SchemaOwner);
        await fixture.InitializeAsync();

        try
        {
            using var client = fixture.CreateClient();
            using var response = await client.GetAsync("/api/v1/capabilities/manifest");
            response.StatusCode.Should().Be(HttpStatusCode.OK);

            using var document = await ReadDocumentAsync(response);
            var capability = GetCapability(document.RootElement, capabilityId);
            AssertNotLifecycleDisabled(capability);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/capabilities")]
    public async Task TemporalEndpoint_AfterGaPromotion_IsNotExperimentalGated()
    {
        // temporal.* is Implemented (GA). The temporal route
        // group must no longer short-circuit as experimental-disabled even with the global
        // experimental switch OFF — the request reaches the handler (which then returns a
        // normal not-found for the deliberately unseeded service/layer, a DIFFERENT 404
        // than the experimental-disabled gate).
        var fixture = disabledPosture.Share();
        await fixture.InitializeAsync();

        try
        {
            using var client = fixture.CreateAdminClient();
            using var response = await client.GetAsync(
                "/api/v1/temporal/services/svc-experimental/layers/1/capabilities");

            await AssertNotExperimentalDisabledAsync(response);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/VersionManagementServer")]
    public async Task VmsEndpoint_WhenExperimentalDisabled_Returns404ExperimentalDisabled()
    {
        // The VMS REST surface (versioning.branch) is gated Preview. With experimental
        // OFF the capability-gate filter must short-circuit with
        // 404 honua:capability-experimental-disabled before any handler runs — proving the GA
        // surface no longer exposes the VMS endpoints by default.
        var fixture = disabledPosture.Share();
        await fixture.InitializeAsync();

        try
        {
            using var client = fixture.CreateAdminClient();
            using var response = await client.GetAsync(
                "/rest/services/svc-vms-gate-test/VersionManagementServer?f=json");

            await AssertExperimentalDisabledAsync(response);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    // The certificate validator is registered only while mTLS is enabled, so every route in the group,
    // including validation, must stop at the capability gate instead of failing to resolve it.
    [IntegrationTheory]
    [InlineData("GET", "/api/v1/admin/security/client-certificates/profiles")]
    [InlineData("POST", "/api/v1/admin/security/client-certificates/validate")]
    [Endpoint("GET /api/v1/admin/security/client-certificates/profiles")]
    [Endpoint("POST /api/v1/admin/security/client-certificates/validate")]
    public async Task ClientCertificateAdmin_WhenMtlsDisabled_Returns404ExperimentalDisabled(string method, string path)
    {
        var fixture = disabledPosture.Share();
        await fixture.InitializeAsync();

        try
        {
            using var client = fixture.CreateAdminClient();
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            request.Content = new StringContent("""{"certificate":"not-a-certificate"}""", System.Text.Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request);

            await AssertExperimentalDisabledAsync(response);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/alerts/zones")]
    public async Task AlertsEndpoint_WhenPreviewDisabled_IsNotMapped()
    {
        // Operator ruling 2026-09-04 keeps alerts.geofence Preview for 2026.1. The
        // admin group must remain hidden behind the canonical explicit opt-in.
        var fixture = disabledPosture.Share();
        await fixture.InitializeAsync();

        try
        {
            using var client = fixture.CreateAdminClient();
            using var response = await client.GetAsync("/api/v1/admin/alerts/zones");

            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    // 3D Tiles serving stays on, so the scene module is composed and only the GeoVolumes switch is off.
    [IntegrationTheory]
    [InlineData("/ogc/geovolumes")]
    [InlineData("/ogc/geovolumes/conformance")]
    [InlineData("/ogc/geovolumes/collections")]
    [Endpoint("GET /ogc/geovolumes")]
    [Endpoint("GET /ogc/geovolumes/conformance")]
    [Endpoint("GET /ogc/geovolumes/collections")]
    public async Task GeoVolumesEndpoint_WhenSwitchIsOff_IsNotMapped(string path)
    {
        var fixture = CreateFixture(experimentalGlobalEnabled: false, perCapabilityEnabled: "serve.3d-tiles-scene")
            .ShareSchemaWith(disabledPosture.SchemaOwner);
        await fixture.InitializeAsync();

        try
        {
            using var client = fixture.CreateClient();
            using var response = await client.GetAsync(path);

            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/operations/streaming/subscribers")]
    public async Task SharedStreamingOperations_WhenAlertsPreviewDisabled_RemainAvailable()
    {
        var fixture = disabledPosture.Share();
        await fixture.InitializeAsync();

        try
        {
            using var client = fixture.CreateAdminClient();
            using var response = await client.GetAsync("/api/v1/admin/operations/streaming/subscribers");

            response.StatusCode.Should().Be(HttpStatusCode.OK,
                "the GA streaming operations surface depends on alert-owned shared services");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/security/client-certificates/profiles")]
    public async Task ClientCertificatesEndpoint_WhenExperimentalDisabled_Returns404ExperimentalDisabled()
    {
        // The security.mtls capability is experimental, so the client-certificate trust-profile
        // admin group is gated Preview: with experimental OFF the capability-gate filter must
        // short-circuit with 404 honua:capability-experimental-disabled before any handler runs.
        var fixture = disabledPosture.Share();
        await fixture.InitializeAsync();

        try
        {
            using var client = fixture.CreateAdminClient();
            using var response = await client.GetAsync(
                "/api/v1/admin/security/client-certificates/profiles");

            await AssertExperimentalDisabledAsync(response);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/security/client-certificates/profiles")]
    public async Task ClientCertificatesEndpoint_WhenExperimentalEnabled_IsNotExperimentalGated()
    {
        // Opting the security.mtls capability in (per-capability override, global switch still
        // OFF) must open the gate — the request reaches the handler (subject to admin auth /
        // edition) instead of the 404 the capability-gate filter produces while disabled.
        var fixture = CreateFixture(experimentalGlobalEnabled: false, perCapabilityEnabled: "security.mtls");
        await fixture.InitializeAsync();

        try
        {
            using var client = fixture.CreateAdminClient();
            using var response = await client.GetAsync(
                "/api/v1/admin/security/client-certificates/profiles");

            await AssertNotExperimentalDisabledAsync(response);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/auth/config")]
    public async Task AdminAuthConfigEndpoint_WhenExperimentalDisabled_Returns200()
    {
        // HandleGetAuthConfig resolves IClientCertificateTrustStore via
        // [FromServices] to report trust-profile bootstrap hints. That store must stay
        // registered even while security.mtls is gated off, or this anonymous admin auth
        // bootstrap endpoint fails DI activation (500) instead of serving a clean 200 for
        // every OIDC/bearer-only deployment that has never opted into the experimental
        // capability (the production default).
        var fixture = disabledPosture.Share();
        await fixture.InitializeAsync();

        try
        {
            using var client = fixture.CreateClient();
            using var response = await client.GetAsync("/api/v1/admin/auth/config");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features/capabilities")]
    public async Task StreamingEndpoint_WhenPreviewDisabled_Returns404ExperimentalDisabled()
    {
        // realtime.feature-streams is Implemented (GA). The
        // streaming operations admin group must no longer short-circuit as
        // experimental-disabled even with the global experimental switch OFF — the request
        // reaches the handler (subject to admin auth).
        var fixture = disabledPosture.Share();
        await fixture.InitializeAsync();

        try
        {
            using var client = fixture.CreateAdminClient();
            using var response = await client.GetAsync("/api/v1/streaming/features/capabilities");

            await AssertExperimentalDisabledAsync(response);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/services/{serviceId}/replicas")]
    public async Task ReplicasEndpoint_WhenPreviewDisabled_IsNotMapped()
    {
        // sync.offline is Implemented (GA). The disconnected-sync
        // replica/conflict-review admin group must no longer short-circuit as
        // experimental-disabled even with the global experimental switch OFF — the request
        // reaches the handler (subject to admin auth / edition).
        var fixture = disabledPosture.Share();
        await fixture.InitializeAsync();

        try
        {
            using var client = fixture.CreateAdminClient();
            using var response = await client.GetAsync("/api/v1/admin/services/svc-experimental/replicas");

            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Theory]
    [Trait("Tier", "Integration")]
    [InlineData("GET", "/rest/services/0/ImageServer")]
    [InlineData("GET", "/rest/services/preview/ImageServer")]
    [InlineData("POST", "/services/preview/ImageServer")]
    [InlineData("GET", "/rest/services/0/ImageServer/WCS")]
    [InlineData("GET", "/rest/services/0/ImageServer/WMTS")]
    [InlineData("GET", "/rest/services/preview/ImageServer/WMTS/1.0.0/WMTSCapabilities.xml")]
    [InlineData("GET", "/rest/services/preview/MapServer/WMTS")]
    [InlineData("GET", "/rest/services/preview/MapServer/WMTS/1.0.0/WMTSCapabilities.xml")]
    [InlineData("GET", "/ogc/services/preview/wmts")]
    [InlineData("GET", "/ogc/coverages")]
    [InlineData("GET", "/edr")]
    // The ImageServer cases are GA since 2026-10-24 and must still serve by default (not 404).
    public async Task PreviewRasterRoutes_RetainTheirExistingAvailability(string method, string path)
    {
        var fixture = disabledPosture.Share();
        await fixture.InitializeAsync();
        try
        {
            using var client = fixture.CreateClient();
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            using var response = await client.SendAsync(request);
            if (path == "/edr")
            {
                await AssertExperimentalDisabledAsync(response);
            }
            else
            {
                await AssertNotExperimentalDisabledAsync(response);
            }
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static WebAppFixture CreateFixture(
        bool experimentalGlobalEnabled,
        string? perCapabilityEnabled = null)
    {
        var configuration = new Dictionary<string, string?>
        {
            ["MultiTenancy:DefaultTenantId"] = "tenant-experimental",
            // Production composition: lifecycle-disabled capabilities remain visible as unavailable.
            ["Capabilities:ManifestFromRegistry"] = "true",
            // Override the Test-environment default (Experimental:Enabled=true) so the
            // disabled posture — the production default — is exercised end-to-end.
            ["Capabilities:Experimental:Enabled"] = experimentalGlobalEnabled ? "true" : "false",
        };

        if (perCapabilityEnabled is not null)
        {
            configuration[$"Capabilities:Experimental:{perCapabilityEnabled}:Enabled"] = "true";
        }

        return new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
                builder.ConfigureAppConfiguration((_, configurationBuilder) =>
                    configurationBuilder.AddInMemoryCollection(configuration));
            });
    }

    // One host for the cases that run with every experimental capability off, the production
    // default. Those cases only read, so they share it.
    public sealed class DisabledPostureHost : IAsyncLifetime
    {
        private readonly WebAppFixture _fixture = CreateFixture(experimentalGlobalEnabled: false);

        public Task InitializeAsync() => _fixture.InitializeAsync();

        public Task DisposeAsync() => _fixture.DisposeAsync();

        internal WebAppFixture SchemaOwner => _fixture;

        internal SharedHost Share() => new(_fixture);
    }

    // A case's view of the shared host. A case keeps the start and dispose calls it makes on a
    // host of its own; here they do nothing, because the class fixture owns the host.
    internal sealed class SharedHost(WebAppFixture fixture)
    {
        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync() => Task.CompletedTask;

        public HttpClient CreateClient() => fixture.CreateClient();

        public HttpClient CreateAdminClient() => fixture.CreateAdminClient();
    }

    private static async Task AssertExperimentalDisabledAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(
            HttpStatusCode.NotFound,
            "a disabled-experimental capability is indistinguishable from an unmapped route");
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");

        using var document = await ReadDocumentAsync(response);
        document.RootElement.GetProperty("type").GetString()
            .Should().Be(CapabilityGateEndpointFilter.ExperimentalDisabledProblemType);
    }

    private static async Task AssertNotExperimentalDisabledAsync(HttpResponseMessage response)
    {
        // The gate is the ONLY producer of the experimental-disabled problem type, so its
        // absence proves the gate opened — regardless of whatever the handler then returns
        // for the (deliberately unseeded) service/layer.
        var payload = await response.Content.ReadAsStringAsync();
        if (response.StatusCode == HttpStatusCode.NotFound
            && response.Content.Headers.ContentType?.MediaType == "application/problem+json")
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.TryGetProperty("type", out var type))
            {
                type.GetString().Should().NotBe(
                    CapabilityGateEndpointFilter.ExperimentalDisabledProblemType,
                    "the opted-in capability's gate must have opened");
            }
        }
    }

    private static async Task<JsonDocument> ReadDocumentAsync(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync());

    private static bool HasCapability(JsonElement root, string capabilityId)
        => root.GetProperty("capabilities").EnumerateArray().Any(item =>
            string.Equals(item.GetProperty("id").GetString(), capabilityId, StringComparison.Ordinal));

    private static JsonElement GetCapability(JsonElement root, string capabilityId)
        => root.GetProperty("capabilities").EnumerateArray().Single(item =>
            string.Equals(item.GetProperty("id").GetString(), capabilityId, StringComparison.Ordinal));

    private static void AssertNotLifecycleDisabled(JsonElement capability)
    {
        if (capability.TryGetProperty("reasonCode", out var reasonCode))
        {
            reasonCode.GetString().Should().NotBe(
                "experimental-disabled",
                "the canonical per-capability opt-in must make the row runtime-eligible");
        }
    }
}

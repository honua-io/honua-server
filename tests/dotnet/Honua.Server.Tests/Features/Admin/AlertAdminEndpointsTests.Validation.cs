// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class AlertAdminEndpointsTests
{
    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/alerts/rules")]
    [Endpoint("PUT /api/v1/admin/alerts/rules/{ruleId}")]
    [Endpoint("POST /api/v1/admin/alerts/rules/test")]
    public async Task RuleServiceId_DifferentlyCasedAndUnknown_CanonicalizesMatchesRepositoryAndWarns()
    {
        var lowerService = $"roads-case-{Guid.NewGuid():N}";
        var zoneId = await CreateZoneAsync(lowerService);
        var createResponse = await _client.PostAsJsonAsync(
            "/api/v1/admin/alerts/rules",
            CreateEnterRulePayload(lowerService, zoneId, "Case Insensitive Lookup Rule"));
        createResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var repository = host.Fixture.GetService<IAlertRuleRepository>();
        var matched = await repository.GetActiveRulesAsync(lowerService.ToUpperInvariant(), 1);
        matched.Should().ContainSingle(rule => rule.RuleName == "Case Insensitive Lookup Rule");

        await AssertServiceIdCanonicalizationAndUnknownWarningAsync();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/alerts/zones")]
    [Endpoint("PUT /api/v1/admin/alerts/zones/{zoneId}")]
    public async Task ZoneWrite_MissingWkt_RejectsCreateAndPreservesExistingGeometryOnUpdate()
    {
        var serviceId = $"zones-geom-{Guid.NewGuid():N}";
        var createWithoutWkt = await _client.PostAsJsonAsync("/api/v1/admin/alerts/zones", new
        {
            serviceId,
            zoneName = "No Geometry Zone",
            wkt = (string?)null,
            srid = 4326,
            isActive = true
        });
        createWithoutWkt.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var createWithEmptyGeometry = await _client.PostAsJsonAsync("/api/v1/admin/alerts/zones", new
        {
            serviceId,
            zoneName = "Empty Geometry Zone",
            wkt = "POLYGON EMPTY",
            srid = 4326,
            isActive = true
        });
        createWithEmptyGeometry.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var zoneId = await CreateZoneAsync(serviceId);
        var updateWithoutWkt = await _client.PutAsJsonAsync($"/api/v1/admin/alerts/zones/{zoneId}", new
        {
            serviceId,
            zoneName = "Renamed Zone",
            wkt = (string?)null,
            srid = 4326,
            isActive = false
        });
        updateWithoutWkt.StatusCode.Should().Be(HttpStatusCode.OK);
        using var updatedDoc = JsonDocument.Parse(await updateWithoutWkt.Content.ReadAsStringAsync());
        updatedDoc.RootElement.GetProperty("data").GetProperty("wkt").GetString().Should().Contain("MULTIPOLYGON");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/alerts/rules")]
    [Endpoint("POST /api/v1/admin/alerts/rules/test")]
    public async Task ZoneRule_ZoneWithoutGeometry_ReturnsValidationError()
    {
        var store = new StubAlertAdminStore();
        store.Zones[77] = new AlertZoneDefinition
        {
            ZoneId = 77,
            ServiceId = "svc-nogeom",
            ZoneName = "Empty Geometry Zone",
            Geometry = null,
            GeometrySrid = 4326,
            IsActive = true
        };
        var fixture = CreateStubbedFixture(store, new CapturingAuditLog(), new StubAlertEventQuery());
        try
        {
            await fixture.InitializeAsync();
            using var client = fixture.CreateAdminClient();
            var rulePayload = CreateEnterRulePayload("svc-nogeom", 77L, "Enter Empty Zone");

            (await client.PostAsJsonAsync("/api/v1/admin/alerts/rules", rulePayload)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

            var testResponse = await client.PostAsJsonAsync("/api/v1/admin/alerts/rules/test", new { rule = rulePayload });
            testResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            using var testDoc = JsonDocument.Parse(await testResponse.Content.ReadAsStringAsync());
            var data = testDoc.RootElement.GetProperty("data");
            data.GetProperty("isValid").GetBoolean().Should().BeFalse();
            data.GetProperty("errors").EnumerateArray().Select(element => element.GetString() ?? string.Empty)
                .Should().Contain(error => error.Contains("geometry", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static async Task AssertServiceIdCanonicalizationAndUnknownWarningAsync()
    {
        var store = new StubAlertAdminStore();
        store.Zones[10] = new AlertZoneDefinition
        {
            ZoneId = 10,
            ServiceId = "Roads",
            ZoneName = "Roads Zone",
            Geometry = [0x01, 0x06, 0x00, 0x00, 0x00],
            GeometrySrid = 4326,
            IsActive = true
        };
        var fixture = CreateCatalogStubFixture(store, "Roads");
        try
        {
            await fixture.InitializeAsync();
            using var client = fixture.CreateAdminClient();
            var createdId = await AssertCanonicalRuleWriteAsync(client, (HttpMethod.Post, "/api/v1/admin/alerts/rules"), "roads");
            await AssertCanonicalRuleWriteAsync(client, (HttpMethod.Put, $"/api/v1/admin/alerts/rules/{createdId}"), "ROADS");
            await AssertUnknownServiceWarningAsync(client);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static WebAppFixture CreateCatalogStubFixture(StubAlertAdminStore store, string serviceName)
    {
        var graph = new MetadataV2Graph
        {
            Services = [new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-roads", Name = serviceName } }]
        };
        var graphProvider = new TestMetadataV2GraphProvider(graph);
        return CreateStubbedFixture(store, new CapturingAuditLog(), new StubAlertEventQuery())
            .ConfigureServices(services =>
            {
                services.RemoveAll<IMetadataV2GraphProvider>();
                services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
            });
    }

    private static async Task<long> AssertCanonicalRuleWriteAsync(
        HttpClient client, (HttpMethod Method, string Path) target, string serviceId)
    {
        var payload = CreateEnterRulePayload(serviceId, 10L, $"Canonicalized {serviceId}");
        using var response = target.Method == HttpMethod.Post
            ? await client.PostAsJsonAsync(target.Path, payload)
            : await client.PutAsJsonAsync(target.Path, payload);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("data").GetProperty("serviceId").GetString().Should().Be("Roads");
        return doc.RootElement.GetProperty("data").GetProperty("ruleId").GetInt64();
    }

    private static async Task AssertUnknownServiceWarningAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/v1/admin/alerts/rules/test", new
        {
            rule = new
            {
                serviceId = "unknown-service",
                layerId = 1,
                zoneId = (long?)null,
                ruleName = "Unknown Service Rule",
                triggerType = "threshold",
                conditionsJson = "{\"field\":\"speedKmh\",\"operator\":\">\",\"value\":30}",
                cooldownSeconds = 30,
                severity = "warning",
                editionRequired = "pro",
                channels = new[] { "webhook" },
                isActive = true
            }
        });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var warnings = doc.RootElement.GetProperty("data").GetProperty("warnings")
            .EnumerateArray().Select(element => element.GetString() ?? string.Empty).ToArray();
        warnings.Should().Contain(warning => warning.Contains("unknown-service", StringComparison.Ordinal));
    }

    private static object CreateEnterRulePayload(string serviceId, long zoneId, string ruleName) => new
    {
        serviceId,
        layerId = 1,
        zoneId,
        ruleName,
        triggerType = "enter",
        conditionsJson = "{}",
        cooldownSeconds = 30,
        severity = "warning",
        editionRequired = "pro",
        channels = new[] { "webhook" },
        isActive = true
    };
}

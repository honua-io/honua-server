// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Tests.Features.Alerts;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class AlertAdminEndpointsTests(AlertAdminEndpointsTests.WebhookHost host)
    : IClassFixture<AlertAdminEndpointsTests.WebhookHost>
{
    private readonly HttpClient _client = host.Fixture.CreateAdminClient();

    // Cases on the webhook-only policy scope every zone and rule to a fresh service id and probe
    // missing ids far above the sequence, so one application serves them all; each case still
    // creates its own client. Cases with other policies or stubbed stores build their own.
    public sealed class WebhookHost : IAsyncLifetime
    {
        public WebAppFixture Fixture { get; } = CreateFixture(
            allowedChannels: [AlertChannelType.Webhook],
            configuredChannels: [AlertChannelType.Webhook]);

        public Task InitializeAsync() => Fixture.InitializeAsync();

        public Task DisposeAsync() => Fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/alerts/zones")]
    public async Task ListZones_WithServiceFilter_ReturnsSuccessEnvelope()
    {
        var serviceId = $"zones-{Guid.NewGuid():N}";
        var response = await _client.GetAsync($"/api/v1/admin/alerts/zones?serviceId={serviceId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
        document.RootElement.GetProperty("data").ValueKind.Should().Be(JsonValueKind.Array);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/alerts/zones/{zoneId}")]
    [Endpoint("POST /api/v1/admin/alerts/zones")]
    [Endpoint("PUT /api/v1/admin/alerts/zones/{zoneId}")]
    [Endpoint("DELETE /api/v1/admin/alerts/zones/{zoneId}")]
    public async Task ZoneCrud_CreateUpdateDelete_CompletesLifecycle()
    {
        var serviceId = $"zones-{Guid.NewGuid():N}";
        var createPayload = new
        {
            serviceId,
            zoneName = "Honolulu Harbor",
            wkt = "POLYGON((-157.88 21.29,-157.88 21.31,-157.85 21.31,-157.85 21.29,-157.88 21.29))",
            srid = 4326,
            metadata = new Dictionary<string, string?> { ["owner"] = "operations" },
            isActive = true
        };

        var createResponse = await _client.PostAsJsonAsync("/api/v1/admin/alerts/zones", createPayload);
        createResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var createDocument = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync());
        createDocument.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();

        var createdZone = createDocument.RootElement.GetProperty("data");
        var zoneId = createdZone.GetProperty("zoneId").GetInt64();
        zoneId.Should().BeGreaterThan(0);
        createdZone.GetProperty("wkt").GetString().Should().Contain("MULTIPOLYGON");

        var getResponse = await _client.GetAsync($"/api/v1/admin/alerts/zones/{zoneId}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using (var getDocument = JsonDocument.Parse(await getResponse.Content.ReadAsStringAsync()))
        {
            getDocument.RootElement.GetProperty("data").GetProperty("zoneId").GetInt64().Should().Be(zoneId);
        }

        var updatePayload = new
        {
            serviceId,
            zoneName = "Honolulu Harbor Updated",
            wkt = "MULTIPOLYGON(((-157.88 21.29,-157.88 21.31,-157.85 21.31,-157.85 21.29,-157.88 21.29)))",
            srid = 4326,
            metadata = new Dictionary<string, string?> { ["owner"] = "ops-team" },
            isActive = false
        };

        var updateResponse = await _client.PutAsJsonAsync($"/api/v1/admin/alerts/zones/{zoneId}", updatePayload);
        updateResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var updateDocument = JsonDocument.Parse(await updateResponse.Content.ReadAsStringAsync());
        updateDocument.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
        var updatedZone = updateDocument.RootElement.GetProperty("data");
        updatedZone.GetProperty("zoneName").GetString().Should().Be("Honolulu Harbor Updated");
        updatedZone.GetProperty("isActive").GetBoolean().Should().BeFalse();

        var deleteResponse = await _client.DeleteAsync($"/api/v1/admin/alerts/zones/{zoneId}");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var deleteDocument = JsonDocument.Parse(await deleteResponse.Content.ReadAsStringAsync());
        deleteDocument.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/alerts/rules")]
    public async Task ListRules_WithServiceAndLayerFilter_ReturnsSuccessEnvelope()
    {
        var serviceId = $"rules-{Guid.NewGuid():N}";
        var response = await _client.GetAsync($"/api/v1/admin/alerts/rules?serviceId={serviceId}&layerId=1");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
        document.RootElement.GetProperty("data").ValueKind.Should().Be(JsonValueKind.Array);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/alerts/rules/{ruleId}")]
    [Endpoint("POST /api/v1/admin/alerts/rules")]
    [Endpoint("PUT /api/v1/admin/alerts/rules/{ruleId}")]
    [Endpoint("PUT /api/v1/admin/alerts/rules/{ruleId}/enabled")]
    [Endpoint("DELETE /api/v1/admin/alerts/rules/{ruleId}")]
    public async Task RuleCrud_CreateUpdateDelete_CompletesLifecycle()
    {
        var serviceId = $"rules-{Guid.NewGuid():N}";
        var zoneId = await CreateZoneAsync(serviceId);
        var createPayload = new
        {
            serviceId,
            layerId = 1,
            zoneId = (long?)zoneId,
            ruleName = "Harbor Entry",
            triggerType = "enter",
            conditionsJson = "{\"speedKmh\": 30}",
            cooldownSeconds = 60,
            severity = "warning",
            editionRequired = "pro",
            channels = new[] { "webhook" },
            isActive = true
        };

        var createResponse = await _client.PostAsJsonAsync("/api/v1/admin/alerts/rules", createPayload);
        createResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var createDocument = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync());
        createDocument.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
        var createdRule = createDocument.RootElement.GetProperty("data");
        var ruleId = createdRule.GetProperty("ruleId").GetInt64();
        ruleId.Should().BeGreaterThan(0);

        var getResponse = await _client.GetAsync($"/api/v1/admin/alerts/rules/{ruleId}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using (var getDocument = JsonDocument.Parse(await getResponse.Content.ReadAsStringAsync()))
        {
            getDocument.RootElement.GetProperty("data").GetProperty("ruleId").GetInt64().Should().Be(ruleId);
        }

        var updatePayload = new
        {
            serviceId,
            layerId = 1,
            zoneId = (long?)zoneId,
            ruleName = "Harbor Exit",
            triggerType = "exit",
            conditionsJson = "{\"speedKmh\": 20}",
            cooldownSeconds = 120,
            severity = "critical",
            editionRequired = "pro",
            channels = new[] { "webhook" },
            isActive = false
        };

        var updateResponse = await _client.PutAsJsonAsync($"/api/v1/admin/alerts/rules/{ruleId}", updatePayload);
        updateResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var updateDocument = JsonDocument.Parse(await updateResponse.Content.ReadAsStringAsync());
        updateDocument.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
        var updatedRule = updateDocument.RootElement.GetProperty("data");
        updatedRule.GetProperty("ruleName").GetString().Should().Be("Harbor Exit");
        updatedRule.GetProperty("triggerType").GetString().Should().Be("exit");
        updatedRule.GetProperty("isActive").GetBoolean().Should().BeFalse();

        var enableResponse = await _client.PutAsJsonAsync($"/api/v1/admin/alerts/rules/{ruleId}/enabled", new { enabled = true });
        enableResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using (var enableDocument = JsonDocument.Parse(await enableResponse.Content.ReadAsStringAsync()))
        {
            enableDocument.RootElement.GetProperty("data").GetProperty("isActive").GetBoolean().Should().BeTrue();
        }

        var deleteResponse = await _client.DeleteAsync($"/api/v1/admin/alerts/rules/{ruleId}");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var deleteDocument = JsonDocument.Parse(await deleteResponse.Content.ReadAsStringAsync());
        deleteDocument.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/alerts/rules")]
    public async Task CreateRule_WithUnconfiguredChannel_ReturnsBadRequest()
    {
        var fixture = CreateFixture(
            allowedChannels: [AlertChannelType.MicrosoftTeams],
            configuredChannels: []);

        try
        {
            await fixture.InitializeAsync();
            using var client = fixture.CreateAdminClient();

            var payload = new
            {
                serviceId = $"rules-{Guid.NewGuid():N}",
                layerId = 1,
                zoneId = (long?)null,
                ruleName = "Teams Alert",
                triggerType = "enter",
                conditionsJson = "{}",
                cooldownSeconds = 30,
                severity = "warning",
                editionRequired = "enterprise",
                channels = new[] { "microsoft_teams" },
                isActive = true
            };

            var response = await client.PostAsJsonAsync("/api/v1/admin/alerts/rules", payload);

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            document.RootElement.GetProperty("success").GetBoolean().Should().BeFalse();
            document.RootElement.GetProperty("message").GetString().Should().Contain("not configured");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/alerts/rules")]
    public async Task CreateRule_WithZoneIdOnThresholdRule_ReturnsBadRequestWithoutPersisting()
    {
        var serviceId = $"rules-{Guid.NewGuid():N}";
        var zoneId = await CreateZoneAsync(serviceId);
        var payload = new
        {
            serviceId,
            layerId = 1,
            zoneId = (long?)zoneId,
            ruleName = "Zone Scoped Threshold",
            triggerType = "threshold",
            conditionsJson = "{\"field\":\"speedKmh\",\"operator\":\">\",\"value\":30}",
            cooldownSeconds = 30,
            severity = "warning",
            editionRequired = "pro",
            channels = Array.Empty<string>(),
            isActive = true
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/alerts/rules", payload);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using (var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            document.RootElement.GetProperty("success").GetBoolean().Should().BeFalse();
            document.RootElement.GetProperty("message").GetString().Should().Contain("ZoneId");
        }

        var listResponse = await _client.GetAsync($"/api/v1/admin/alerts/rules?serviceId={serviceId}&layerId=1");
        using var listDocument = JsonDocument.Parse(await listResponse.Content.ReadAsStringAsync());
        listDocument.RootElement.GetProperty("data").GetArrayLength().Should().Be(0);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/alerts/zones/{zoneId}")]
    public async Task UpdateZone_NonexistentZoneId_Returns404()
    {
        var updatePayload = new
        {
            serviceId = $"zones-{Guid.NewGuid():N}",
            zoneName = "Ghost Zone",
            wkt = "POLYGON((-157.88 21.29,-157.88 21.31,-157.85 21.31,-157.85 21.29,-157.88 21.29))",
            srid = 4326,
            isActive = true
        };

        var response = await _client.PutAsJsonAsync("/api/v1/admin/alerts/zones/999999999", updatePayload);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/alerts/zones/{zoneId}")]
    public async Task DeleteZone_NonexistentZoneId_Returns404()
    {
        var response = await _client.DeleteAsync("/api/v1/admin/alerts/zones/999999999");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/alerts/zones")]
    public async Task CreateZone_InvalidWkt_Returns400()
    {
        var payload = new
        {
            serviceId = $"zones-{Guid.NewGuid():N}",
            zoneName = "Bad WKT Zone",
            wkt = "NOT_A_VALID_WKT_STRING",
            srid = 4326,
            isActive = true
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/alerts/zones", payload);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/alerts/rules/{ruleId}")]
    public async Task UpdateRule_NonexistentRuleId_Returns404()
    {
        var updatePayload = new
        {
            serviceId = $"rules-{Guid.NewGuid():N}",
            layerId = 1,
            ruleName = "Ghost Rule",
            triggerType = "threshold",
            conditionsJson = "{\"field\":\"speedKmh\",\"operator\":\">\",\"value\":30}",
            cooldownSeconds = 60,
            severity = "warning",
            editionRequired = "pro",
            channels = new[] { "webhook" },
            isActive = true
        };

        var response = await _client.PutAsJsonAsync("/api/v1/admin/alerts/rules/999999999", updatePayload);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/alerts/rules/{ruleId}")]
    public async Task DeleteRule_NonexistentRuleId_Returns404()
    {
        var response = await _client.DeleteAsync("/api/v1/admin/alerts/rules/999999999");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/alerts/rules/test")]
    public async Task TestRule_WithDraftZoneAndDisabledRule_ReturnsValidationStatesWithoutPersisting()
    {
        var serviceId = $"rule-test-{Guid.NewGuid():N}";
        var payload = new
        {
            rule = new
            {
                serviceId,
                layerId = 1,
                zoneId = (long?)null,
                ruleName = "Draft Entry",
                triggerType = "enter",
                conditionsJson = "{}",
                cooldownSeconds = 30,
                severity = "warning",
                editionRequired = "pro",
                channels = new[] { "webhook" },
                isActive = false
            },
            zone = new
            {
                serviceId,
                zoneName = "Draft Zone",
                wkt = "POLYGON((-157.88 21.29,-157.88 21.31,-157.85 21.31,-157.85 21.29,-157.88 21.29))",
                srid = 4326,
                isActive = true
            }
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/alerts/rules/test", payload);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = document.RootElement.GetProperty("data");
        data.GetProperty("isValid").GetBoolean().Should().BeTrue();
        data.GetProperty("deliveryChannels")[0].GetProperty("status").GetString().Should().Be("disabled");

        var listResponse = await _client.GetAsync($"/api/v1/admin/alerts/rules?serviceId={serviceId}&layerId=1");
        using var listDocument = JsonDocument.Parse(await listResponse.Content.ReadAsStringAsync());
        listDocument.RootElement.GetProperty("data").GetArrayLength().Should().Be(0);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/alerts/rules/test")]
    public async Task TestRule_WithInvalidThresholdExpression_ReturnsValidationError()
    {
        var payload = new
        {
            rule = new
            {
                serviceId = $"rule-test-{Guid.NewGuid():N}",
                layerId = 1,
                zoneId = (long?)null,
                ruleName = "Draft Threshold",
                triggerType = "threshold",
                conditionsJson = "{\"field\":\"speedKmh\",\"operator\":\"between\",\"value\":30}",
                cooldownSeconds = 30,
                severity = "warning",
                editionRequired = "pro",
                channels = Array.Empty<string>(),
                isActive = true
            }
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/alerts/rules/test", payload);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = document.RootElement.GetProperty("data");
        data.GetProperty("isValid").GetBoolean().Should().BeFalse();
        data.GetProperty("errors")[0].GetString().Should().Contain("operator");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/alerts/rules/test")]
    public async Task TestRule_WithUnauthorizedChannel_ReturnsChannelState()
    {
        var fixture = CreateFixture(
            allowedChannels: [],
            configuredChannels: [AlertChannelType.Webhook]);

        try
        {
            await fixture.InitializeAsync();
            using var client = fixture.CreateAdminClient();

            var payload = new
            {
                rule = new
                {
                    serviceId = $"rule-test-{Guid.NewGuid():N}",
                    layerId = 1,
                    zoneId = (long?)null,
                    ruleName = "Draft Threshold",
                    triggerType = "threshold",
                    conditionsJson = "{\"field\":\"speedKmh\",\"operator\":\">\",\"value\":30}",
                    cooldownSeconds = 30,
                    severity = "warning",
                    editionRequired = "pro",
                    channels = new[] { "webhook" },
                    isActive = true
                }
            };

            var response = await client.PostAsJsonAsync("/api/v1/admin/alerts/rules/test", payload);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var data = document.RootElement.GetProperty("data");
            data.GetProperty("isValid").GetBoolean().Should().BeFalse();
            data.GetProperty("deliveryChannels")[0].GetProperty("status").GetString().Should().Be("unauthorized");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/alerts/rules/test")]
    public async Task TestRule_WithZoneIdOnThresholdRule_ReturnsValidationError()
    {
        var payload = new
        {
            rule = new
            {
                serviceId = $"rule-test-{Guid.NewGuid():N}",
                layerId = 1,
                zoneId = (long?)999999999,
                ruleName = "Draft Zone Scoped Threshold",
                triggerType = "threshold",
                conditionsJson = "{\"field\":\"speedKmh\",\"operator\":\">\",\"value\":30}",
                cooldownSeconds = 30,
                severity = "warning",
                editionRequired = "pro",
                channels = Array.Empty<string>(),
                isActive = true
            }
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/alerts/rules/test", payload);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = document.RootElement.GetProperty("data");
        data.GetProperty("isValid").GetBoolean().Should().BeFalse();
        data.GetProperty("errors")[0].GetString().Should().Contain("ZoneId");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/alerts/rules")]
    public async Task CreateRule_RecordsAuditEvidence()
    {
        var audit = new CapturingAuditLog();
        var store = new StubAlertAdminStore();
        var fixture = CreateStubbedFixture(store, audit, new StubAlertEventQuery());

        try
        {
            await fixture.InitializeAsync();
            using var client = fixture.CreateAdminClient();

            var payload = new
            {
                serviceId = $"audit-{Guid.NewGuid():N}",
                layerId = 1,
                ruleName = "Audit Threshold",
                triggerType = "threshold",
                conditionsJson = "{\"field\":\"speedKmh\",\"operator\":\">\",\"value\":30}",
                cooldownSeconds = 30,
                severity = "warning",
                editionRequired = "pro",
                channels = Array.Empty<string>(),
                isActive = true
            };

            var response = await client.PostAsJsonAsync("/api/v1/admin/alerts/rules", payload);

            response.StatusCode.Should().Be(HttpStatusCode.OK);

            // The shared AuditLogMiddleware also records a request-level "admin.post" event for
            // the HTTP request itself, so the capturing sink holds that AND the domain event.
            // Assert on the domain-specific alert_rule.create audit event rather than the total
            // count; the middleware auditing is correct.
            var ruleAudits = audit.Recorded.Where(e => e.Action == "alert_rule.create").ToList();
            ruleAudits.Should().ContainSingle();
            ruleAudits[0].ResourceType.Should().Be("alert_rule");
            ruleAudits[0].CorrelationId.Should().NotBeNullOrWhiteSpace();
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/alerts/rules/{ruleId}/health")]
    public async Task GetRuleHealth_WithRateLimitedDelivery_ReturnsChannelState()
    {
        var store = new StubAlertAdminStore();
        store.Rules[42] = new AlertRuleDefinition
        {
            RuleId = 42,
            ServiceId = "svc",
            LayerId = 1,
            RuleName = "Webhook Rule",
            TriggerType = AlertTriggerType.Threshold,
            ConditionsJson = "{\"field\":\"speedKmh\",\"operator\":\">\",\"value\":30}",
            CooldownSeconds = 30,
            Severity = AlertSeverity.Warning,
            EditionRequired = AlertEdition.Pro,
            Channels = ImmutableArray.Create(AlertChannelType.Webhook),
            IsActive = true
        };
        store.Health = new AlertRuleHealthSnapshot
        {
            RuleId = 42,
            ActiveIncidentCount = 1,
            RecentTriggerCount = 1,
            CoolingDownFeatureCount = 0,
            DeliveryFailureCount = 1,
            DeadLetterCount = 0,
            LinkedEventIds = ImmutableArray.Create(101L),
            DeliveryChannels = ImmutableArray.Create(new AlertRuleDeliveryHealth
            {
                ChannelType = AlertChannelType.Webhook,
                PendingCount = 0,
                ProcessingCount = 0,
                DeliveredCount = 0,
                FailedCount = 1,
                DeadLetterCount = 0,
                LastError = "Webhook responded with 429."
            })
        };

        var query = new StubAlertEventQuery
        {
            Page = new AlertEventPage
            {
                Items = new[]
                {
                    new AlertEventSummary
                    {
                        EventId = 101,
                        RuleId = 42,
                        ServiceId = "svc",
                        LayerId = 1,
                        ObjectId = 5,
                        TriggerType = AlertTriggerType.Threshold,
                        Severity = AlertSeverity.Warning,
                        OccurredAt = DateTimeOffset.UtcNow,
                        IncidentStatus = AlertIncidentStatus.Started,
                        IncidentDurationMs = 0,
                        LifecycleStatus = AlertLifecycleStatus.Open
                    }
                }
            }
        };

        var fixture = CreateStubbedFixture(store, new CapturingAuditLog(), query);

        try
        {
            await fixture.InitializeAsync();
            using var client = fixture.CreateAdminClient();

            var response = await client.GetAsync("/api/v1/admin/alerts/rules/42/health");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var data = document.RootElement.GetProperty("data");
            data.GetProperty("activeIncidentCount").GetInt32().Should().Be(1);
            var deliveryChannel = data.GetProperty("deliveryChannels")[0];
            deliveryChannel.GetProperty("status").GetString().Should().Be("rate_limited");
            deliveryChannel.GetProperty("lastError").GetString().Should().Be(AlertDeliveryErrorSummaries.RateLimited);
            data.GetProperty("recentTriggers")[0].GetProperty("resourceRef").GetString().Should().Be("alert/101");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/alerts/rules/{ruleId}/health")]
    public async Task GetRuleHealth_WithUnavailableDeliveryChannel_ReturnsPolicyState()
    {
        await AssertHealthChannelStatusAsync(
            allowedChannels: [],
            configuredChannels: [AlertChannelType.Webhook],
            expectedStatus: "unauthorized");

        await AssertHealthChannelStatusAsync(
            allowedChannels: [AlertChannelType.Webhook],
            configuredChannels: [],
            expectedStatus: "unconfigured");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/alerts/rules/{ruleId}/events")]
    public async Task ListRuleEvents_WithStatusAndLimit_ReturnsPagedTriggersAndPassesFilter()
    {
        var store = new StubAlertAdminStore();
        store.Rules[77] = new AlertRuleDefinition
        {
            RuleId = 77,
            ServiceId = "svc",
            LayerId = 1,
            RuleName = "Webhook Rule",
            TriggerType = AlertTriggerType.Threshold,
            ConditionsJson = "{\"field\":\"speedKmh\",\"operator\":\">\",\"value\":30}",
            CooldownSeconds = 30,
            Severity = AlertSeverity.Warning,
            EditionRequired = AlertEdition.Pro,
            Channels = ImmutableArray.Create(AlertChannelType.Webhook),
            IsActive = true
        };

        var query = new StubAlertEventQuery
        {
            Page = new AlertEventPage
            {
                Items = new[]
                {
                    new AlertEventSummary
                    {
                        EventId = 202,
                        RuleId = 77,
                        ServiceId = "svc",
                        LayerId = 1,
                        ObjectId = 9,
                        TriggerType = AlertTriggerType.Threshold,
                        Severity = AlertSeverity.Warning,
                        OccurredAt = DateTimeOffset.UtcNow,
                        IncidentStatus = AlertIncidentStatus.Started,
                        IncidentDurationMs = 0,
                        LifecycleStatus = AlertLifecycleStatus.Acknowledged
                    }
                },
                NextCursor = "cursor-next"
            }
        };

        var fixture = CreateStubbedFixture(store, new CapturingAuditLog(), query);

        try
        {
            await fixture.InitializeAsync();
            using var client = fixture.CreateAdminClient();

            var response = await client.GetAsync(
                "/api/v1/admin/alerts/rules/77/events?status=acknowledged&limit=5&before=cursor-prev");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var data = document.RootElement.GetProperty("data");
            data.GetProperty("ruleId").GetInt64().Should().Be(77);
            data.GetProperty("nextCursor").GetString().Should().Be("cursor-next");
            var items = data.GetProperty("items");
            items.GetArrayLength().Should().Be(1);
            items[0].GetProperty("eventId").GetInt64().Should().Be(202);
            items[0].GetProperty("lifecycleStatus").GetString().Should().Be("acknowledged");
            items[0].GetProperty("resourceRef").GetString().Should().Be("alert/202");

            query.LastFilter.Should().NotBeNull();
            query.LastFilter!.RuleId.Should().Be(77);
            query.LastFilter.PageSize.Should().Be(5);
            query.LastFilter.Cursor.Should().Be("cursor-prev");
            query.LastFilter.LifecycleStatuses.Should().ContainSingle()
                .Which.Should().Be(AlertLifecycleStatus.Acknowledged);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/alerts/rules/{ruleId}/events")]
    public async Task ListRuleEvents_WithUnknownStatus_Returns400()
    {
        var store = new StubAlertAdminStore();
        store.Rules[78] = new AlertRuleDefinition
        {
            RuleId = 78,
            ServiceId = "svc",
            LayerId = 1,
            RuleName = "Webhook Rule",
            TriggerType = AlertTriggerType.Threshold,
            ConditionsJson = "{\"field\":\"speedKmh\",\"operator\":\">\",\"value\":30}",
            CooldownSeconds = 30,
            Severity = AlertSeverity.Warning,
            EditionRequired = AlertEdition.Pro,
            Channels = ImmutableArray.Create(AlertChannelType.Webhook),
            IsActive = true
        };

        var fixture = CreateStubbedFixture(store, new CapturingAuditLog(), new StubAlertEventQuery());

        try
        {
            await fixture.InitializeAsync();
            using var client = fixture.CreateAdminClient();

            var response = await client.GetAsync("/api/v1/admin/alerts/rules/78/events?status=bogus");

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            document.RootElement.GetProperty("success").GetBoolean().Should().BeFalse();
            document.RootElement.GetProperty("message").GetString().Should().Contain("bogus");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/alerts/rules/{ruleId}/events")]
    public async Task ListRuleEvents_NonexistentRuleId_Returns404()
    {
        var response = await _client.GetAsync("/api/v1/admin/alerts/rules/999999999/events");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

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

    private static async Task AssertServiceIdCanonicalizationAndUnknownWarningAsync()
    {
        var store = new StubAlertAdminStore();
        store.Zones[10] = new AlertZoneDefinition
        {
            ZoneId = 10, ServiceId = "Roads", ZoneName = "Roads Zone",
            Geometry = [0x01, 0x06, 0x00, 0x00, 0x00], GeometrySrid = 4326, IsActive = true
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
        var graphProvider = Substitute.For<IMetadataV2GraphProvider>();
        graphProvider.GetCurrentAsync(Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new MetadataV2GraphSnapshot(graph, "1", DateTimeOffset.UtcNow)));
        return CreateStubbedFixture(store, new CapturingAuditLog(), new StubAlertEventQuery())
            .ConfigureServices(services =>
            {
                services.RemoveAll<IMetadataV2GraphProvider>();
                services.AddSingleton(graphProvider);
            });
    }

    private static async Task<long> AssertCanonicalRuleWriteAsync(HttpClient client, (HttpMethod Method, string Path) target, string serviceId)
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
                serviceId = "unknown-service", layerId = 1, zoneId = (long?)null,
                ruleName = "Unknown Service Rule", triggerType = "threshold",
                conditionsJson = "{\"field\":\"speedKmh\",\"operator\":\">\",\"value\":30}",
                cooldownSeconds = 30, severity = "warning", editionRequired = "pro",
                channels = new[] { "webhook" }, isActive = true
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
        serviceId, layerId = 1, zoneId, ruleName, triggerType = "enter",
        conditionsJson = "{}", cooldownSeconds = 30, severity = "warning",
        editionRequired = "pro", channels = new[] { "webhook" }, isActive = true
    };

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/alerts/zones")]
    [Endpoint("PUT /api/v1/admin/alerts/zones/{zoneId}")]
    public async Task ZoneWrite_MissingWkt_RejectsCreateAndPreservesExistingGeometryOnUpdate()
    {
        var serviceId = $"zones-geom-{Guid.NewGuid():N}";
        var createWithoutWkt = await _client.PostAsJsonAsync("/api/v1/admin/alerts/zones", new
        {
            serviceId, zoneName = "No Geometry Zone", wkt = (string?)null, srid = 4326, isActive = true
        });
        createWithoutWkt.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var zoneId = await CreateZoneAsync(serviceId);
        var updateWithoutWkt = await _client.PutAsJsonAsync($"/api/v1/admin/alerts/zones/{zoneId}", new
        {
            serviceId, zoneName = "Renamed Zone", wkt = (string?)null, srid = 4326, isActive = false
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
            ZoneId = 77, ServiceId = "svc-nogeom", ZoneName = "Empty Geometry Zone",
            Geometry = null, GeometrySrid = 4326, IsActive = true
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

    private async Task<long> CreateZoneAsync(string serviceId)
    {
        var payload = new
        {
            serviceId,
            zoneName = "Test Zone",
            wkt = "POLYGON((-157.88 21.29,-157.88 21.31,-157.85 21.31,-157.85 21.29,-157.88 21.29))",
            srid = 4326,
            isActive = true
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/alerts/zones", payload);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("data").GetProperty("zoneId").GetInt64();
    }

    private static WebAppFixture CreateFixture(
        IReadOnlyCollection<AlertChannelType> allowedChannels,
        IReadOnlyCollection<AlertChannelType> configuredChannels)
    {
        // Rule mutations/evaluation are entitlement-gated; grant Enterprise so these
        // tests keep exercising the stubbed IAlertEditionPolicy paths past the license gate.
        // The license gate itself is covered by AlertEntitlementGateTests.
        return new WebAppFixture()
            .WithTestLicense(Honua.Core.Features.Licensing.Domain.HonuaEdition.Enterprise)
            .ReplaceService<IAlertEditionPolicy>(
                new TestAlertEditionPolicy(allowedChannels, configuredChannels));
    }

    private static WebAppFixture CreateStubbedFixture(
        IAlertAdminStore store,
        IAuditLog auditLog,
        IAlertEventQuery eventQuery,
        IReadOnlyCollection<AlertChannelType>? allowedChannels = null,
        IReadOnlyCollection<AlertChannelType>? configuredChannels = null)
    {
        return new WebAppFixture()
            .WithTestLicense(Honua.Core.Features.Licensing.Domain.HonuaEdition.Enterprise)
            .ConfigureServices(services =>
            {
                services.RemoveAll<IDatabaseMigrationRunner>();
                services.AddSingleton<IDatabaseMigrationRunner>(new NoopMigrationRunner());

                services.RemoveAll<IAlertAdminStore>();
                services.RemoveAll<IAuditLog>();
                services.RemoveAll<IAlertEventQuery>();
                services.AddSingleton(store);
                services.AddSingleton(auditLog);
                services.AddSingleton(eventQuery);
            })
            .ReplaceService<IAlertEditionPolicy>(
                new TestAlertEditionPolicy(
                    allowedChannels ?? [AlertChannelType.Webhook],
                    configuredChannels ?? [AlertChannelType.Webhook]));
    }

    private static async Task AssertHealthChannelStatusAsync(
        IReadOnlyCollection<AlertChannelType> allowedChannels,
        IReadOnlyCollection<AlertChannelType> configuredChannels,
        string expectedStatus)
    {
        var store = new StubAlertAdminStore();
        store.Rules[43] = new AlertRuleDefinition
        {
            RuleId = 43,
            ServiceId = "svc",
            LayerId = 1,
            RuleName = "Webhook Rule",
            TriggerType = AlertTriggerType.Threshold,
            ConditionsJson = "{\"field\":\"speedKmh\",\"operator\":\">\",\"value\":30}",
            CooldownSeconds = 30,
            Severity = AlertSeverity.Warning,
            EditionRequired = AlertEdition.Pro,
            Channels = ImmutableArray.Create(AlertChannelType.Webhook),
            IsActive = true
        };
        store.Health = new AlertRuleHealthSnapshot
        {
            RuleId = 43,
            ActiveIncidentCount = 0,
            RecentTriggerCount = 0,
            CoolingDownFeatureCount = 0,
            DeliveryFailureCount = 0,
            DeadLetterCount = 0,
            DeliveryChannels = ImmutableArray.Create(new AlertRuleDeliveryHealth
            {
                ChannelType = AlertChannelType.Webhook,
                PendingCount = 0,
                ProcessingCount = 0,
                DeliveredCount = 0,
                FailedCount = 0,
                DeadLetterCount = 0
            })
        };

        var fixture = CreateStubbedFixture(
            store,
            new CapturingAuditLog(),
            new StubAlertEventQuery(),
            allowedChannels,
            configuredChannels);

        try
        {
            await fixture.InitializeAsync();
            using var client = fixture.CreateAdminClient();

            var response = await client.GetAsync("/api/v1/admin/alerts/rules/43/health");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            document.RootElement
                .GetProperty("data")
                .GetProperty("deliveryChannels")[0]
                .GetProperty("status")
                .GetString()
                .Should()
                .Be(expectedStatus);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private sealed class TestAlertEditionPolicy : IAlertEditionPolicy
    {
        private readonly HashSet<AlertChannelType> _allowedChannels;
        private readonly HashSet<AlertChannelType> _configuredChannels;

        public TestAlertEditionPolicy(
            IReadOnlyCollection<AlertChannelType> allowedChannels,
            IReadOnlyCollection<AlertChannelType> configuredChannels)
        {
            _allowedChannels = allowedChannels.ToHashSet();
            _configuredChannels = configuredChannels.ToHashSet();
        }

        public bool IsRuleAllowed(AlertRuleDefinition rule) => true;

        public AlertEvaluationScope? GetEvaluationScope() => AlertEvaluationScopes.EveryRule;

        public bool IsTriggerAllowed(AlertTriggerType triggerType) => true;

        public bool IsChannelAllowed(AlertChannelType channelType) => _allowedChannels.Contains(channelType);

        public bool IsChannelConfigured(AlertChannelType channelType) => _configuredChannels.Contains(channelType);

        public AlertEditionDenialReason GetEntitlementDenialReason(string entitlementKey)
            => AlertEditionDenialReason.None;

        // These fixtures model "the license does not grant the channel", which is the shape that
        // yields the unauthorized channel status and the 402 entitlement denial.
        public AlertEditionDenialReason GetChannelDenialReason(AlertChannelType channelType)
            => _allowedChannels.Contains(channelType)
                ? AlertEditionDenialReason.None
                : AlertEditionDenialReason.MissingEntitlement;
    }

    private sealed class StubAlertAdminStore : IAlertAdminStore
    {
        private long _nextRuleId = 100;

        public Dictionary<long, AlertRuleDefinition> Rules { get; } = new();

        public Dictionary<long, AlertZoneDefinition> Zones { get; } = new();

        public AlertRuleHealthSnapshot? Health { get; set; }

        public Task<IReadOnlyList<AlertZoneDefinition>> ListZonesAsync(string? serviceId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AlertZoneDefinition>>(Zones.Values.ToArray());

        public Task<AlertZoneDefinition?> GetZoneAsync(long zoneId, CancellationToken cancellationToken = default)
        {
            Zones.TryGetValue(zoneId, out var zone);
            return Task.FromResult(zone);
        }

        public Task<AlertZoneDefinition> CreateZoneAsync(AlertZoneDefinition zone, CancellationToken cancellationToken = default)
            => Task.FromResult(zone with { ZoneId = zone.ZoneId == 0 ? 1 : zone.ZoneId });

        public Task<AlertZoneDefinition?> UpdateZoneAsync(AlertZoneDefinition zone, CancellationToken cancellationToken = default)
            => Task.FromResult<AlertZoneDefinition?>(zone);

        public Task<bool> DeleteZoneAsync(long zoneId, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<IReadOnlyList<AlertRuleDefinition>> ListRulesAsync(string? serviceId, int? layerId, CancellationToken cancellationToken = default)
        {
            var results = Rules.Values
                .Where(rule => string.IsNullOrWhiteSpace(serviceId) || string.Equals(rule.ServiceId, serviceId, StringComparison.Ordinal))
                .Where(rule => !layerId.HasValue || rule.LayerId == layerId.Value)
                .ToArray();

            return Task.FromResult<IReadOnlyList<AlertRuleDefinition>>(results);
        }

        public Task<AlertRuleDefinition?> GetRuleAsync(long ruleId, CancellationToken cancellationToken = default)
        {
            Rules.TryGetValue(ruleId, out var rule);
            return Task.FromResult(rule);
        }

        public Task<AlertRuleDefinition> CreateRuleAsync(AlertRuleDefinition rule, CancellationToken cancellationToken = default)
        {
            var created = rule with { RuleId = _nextRuleId++ };
            Rules[created.RuleId] = created;
            return Task.FromResult(created);
        }

        public Task<AlertRuleDefinition?> UpdateRuleAsync(AlertRuleDefinition rule, CancellationToken cancellationToken = default)
        {
            if (!Rules.ContainsKey(rule.RuleId))
            {
                return Task.FromResult<AlertRuleDefinition?>(null);
            }

            Rules[rule.RuleId] = rule;
            return Task.FromResult<AlertRuleDefinition?>(rule);
        }

        public Task<bool> DeleteRuleAsync(long ruleId, CancellationToken cancellationToken = default)
            => Task.FromResult(Rules.Remove(ruleId));

        public Task<AlertRuleHealthSnapshot?> GetRuleHealthAsync(long ruleId, int recentTriggerLimit, CancellationToken cancellationToken = default)
            => Task.FromResult(Health);
    }

    private sealed class StubAlertEventQuery : IAlertEventQuery
    {
        public AlertEventPage Page { get; set; } = new() { Items = Array.Empty<AlertEventSummary>() };

        public AlertEventFilter? LastFilter { get; private set; }

        public Task<AlertEventPage> ListAsync(AlertEventFilter filter, CancellationToken cancellationToken = default)
        {
            LastFilter = filter;
            return Task.FromResult(Page);
        }

        public Task<AlertEventSummary?> GetAsync(long eventId, CancellationToken cancellationToken = default)
            => Task.FromResult<AlertEventSummary?>(Page.Items.FirstOrDefault(item => item.EventId == eventId));
    }

    private sealed class CapturingAuditLog : IAuditLog
    {
        public List<AuditEvent> Recorded { get; } = new();

        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            Recorded.Add(auditEvent);
            return Task.FromResult<string?>("audit-test");
        }
    }

    private sealed class NoopMigrationRunner : IDatabaseMigrationRunner
    {
        public Task<DatabaseMigrationPlan> PlanMigrationsAsync(string connectionString,
            System.Reflection.Assembly migrationsAssembly, CancellationToken cancellationToken = default)
            => Task.FromResult(DatabaseMigrationPlan.Succeeded());

        public Task<DatabaseMigrationResult> RunMigrationsAsync(string connectionString,
            System.Reflection.Assembly migrationsAssembly, CancellationToken cancellationToken = default)
            => Task.FromResult(DatabaseMigrationResult.Succeeded());
    }
}

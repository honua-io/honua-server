// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.StudioAi;

public sealed partial class StudioAiProxyEndpointsTests
{
    [IntegrationTest]
    [Endpoint("GET /api/v1/studio/ai/capabilities")]
    [Endpoint("POST /api/v1/studio/ai/chat")]
    public async Task UnapprovedDisclosure_ReportsUnconfiguredCapabilityAndReturns400WithDisclosureDeniedCode()
    {
        var audit = new CapturingAuditLog();
        var fixture = CreateUnapprovedBedrockFixture(audit);
        try
        {
            await fixture.InitializeAsync();
            var client = fixture.CreateAdminClient();

            var capabilitiesResponse = await client.GetAsync("/api/v1/studio/ai/capabilities");
            capabilitiesResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            using var capsDoc = JsonDocument.Parse(await capabilitiesResponse.Content.ReadAsStringAsync());
            var bedrock = capsDoc.RootElement.GetProperty("data").GetProperty("providers").EnumerateArray()
                .Single(p => p.GetProperty("provider").GetString() == "bedrock");
            bedrock.GetProperty("configured").GetBoolean().Should().BeFalse();

            var response = await client.PostAsJsonAsync("/api/v1/studio/ai/chat", new
            {
                provider = "bedrock",
                messages = new[] { new { role = "user", content = "aloha" } }
            });

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            document.RootElement.GetProperty("code").GetString().Should().Be("studio_ai/disclosure_denied");
            document.RootElement.GetProperty("detail").GetString().Should().Contain("disclosure");
            audit.Recorded.Should().NotContain(e => e.Action == "studio_ai.chat",
                because: "disclosure refusal occurs before provider invocation");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/studio/ai/chat")]
    public async Task DisallowedModelOverride_Returns400WithModelNotAllowedCode()
    {
        var audit = new CapturingAuditLog();
        var fixture = CreateAllowedModelsFixture(audit);
        try
        {
            await fixture.InitializeAsync();
            var client = fixture.CreateAdminClient();

            var response = await client.PostAsJsonAsync("/api/v1/studio/ai/chat", new
            {
                model = "disallowed-model",
                messages = new[] { new { role = "user", content = "aloha" } }
            });

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            document.RootElement.GetProperty("code").GetString().Should().Be("studio_ai/model_not_allowed");
            document.RootElement.GetProperty("detail").GetString().Should().Contain("not allowed");
            audit.Recorded.Should().NotContain(e => e.Action == "studio_ai.chat",
                because: "model allowlist refusal occurs before provider invocation");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static WebAppFixture CreateAllowedModelsFixture(CapturingAuditLog audit)
        => new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IAuditLog>();
                services.AddSingleton<IAuditLog>(audit);
            })
            .ConfigureWebHost(builder =>
            {
                ConfigureHost(builder, endUserAuthorizationEnabled: false);
                builder.ConfigureAppConfiguration((_, configBuilder) =>
                {
                    configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        [$"StudioAiProxy:Providers:{ProviderName}:AllowedModels:0"] = "test-model",
                    });
                });
            });

    private static WebAppFixture CreateUnapprovedBedrockFixture(CapturingAuditLog audit)
        => new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IAuditLog>();
                services.AddSingleton<IAuditLog>(audit);
            })
            .ConfigureWebHost(builder =>
            {
                ConfigureHost(builder, endUserAuthorizationEnabled: false);
                builder.ConfigureAppConfiguration((_, configBuilder) =>
                {
                    configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["StudioAiProxy:DefaultProvider"] = "bedrock",
                        ["StudioAiProxy:Providers:bedrock:Kind"] = "bedrock",
                        ["StudioAiProxy:Providers:bedrock:Model"] = "us.anthropic.claude-sonnet-4-6",
                        ["StudioAiProxy:Providers:bedrock:Region"] = "us-east-1",
                    });
                });
            });
}

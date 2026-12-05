// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Services;
using Honua.Core.Features.Publishing.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Operations;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsRedisOff;

[Collection("Database")]
[Protocol(TestProtocols.Mcp)]
[Operation(Operations.Create)]
public sealed class RedisOffDirectPublishHostTests : IAsyncLifetime
{
    private const string JsonMediaType = "application/json";

    // Production enforces a complex bootstrap admin password.
    private const string AdminPassword = "Synthetic-RedisOff-Publish-5813!";

    private readonly ILayerPublishingService _publishing = Substitute.For<ILayerPublishingService>();
    private readonly WebAppFixture _fixture = new();

    public async Task InitializeAsync()
    {
        _publishing
            .ValidateTableForPublishAsync(Arg.Any<string>(), Arg.Any<TablePublishValidationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new TablePublishValidationResult
            {
                IsValid = true,
                Status = "valid",
                Schema = "public",
                Table = "parcels",
                ServiceName = "default",
            });
        _publishing
            .PublishLayerAsync(Arg.Any<string>(), Arg.Any<LayerPublishRequest>(), Arg.Any<CancellationToken>())
            .Returns(new PublishedLayerSummary
            {
                StorageLayerId = 321,
                LayerName = "Parcels",
                Schema = "public",
                Table = "parcels",
                GeometryType = "Polygon",
                Srid = 4326,
                ServiceName = "default",
            });
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns("Host=localhost;Database=test");
        resolver.ResolveConnectionStringAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns("Host=localhost;Database=test");

        _fixture
            .UseEnvironment(Environments.Production)
            .UseInProcessTestKeyCustody()
            .ConfigureWebHost(builder =>
            {
                // Deliberately no ConnectionStrings:redis.
                builder.UseSetting("Licensing:Mode", "Disabled");
                builder.UseSetting("Public:BaseUrl", "https://localhost");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
                // Production defaults MCP off; opt in explicitly because this suite exercises POST /mcp.
                builder.UseSetting("Mcp:Enabled", "true");

                // Operator rules, so the test does not depend on the Production built-in defaults.
                builder.UseSetting("Operations:Policy:Enabled", "true");
                builder.UseSetting("Operations:Policy:DefaultDecision", "Deny");
                builder.UseSetting("Operations:Policy:Rules:0:Role", "admin");
                builder.UseSetting("Operations:Policy:Rules:0:Decision", "Allow");
                builder.UseSetting("Operations:Policy:Rules:1:Role", "scoped-admin-key");
                builder.UseSetting("Operations:Policy:Rules:1:Decision", "Allow");
            })
            .ReplaceService(_publishing)
            .ReplaceService(resolver)
            .ReplaceService(Substitute.For<IPublishedServiceStore>())
            .ReplaceService<IMetadataV2GraphProvider>(PublishedLayerGraphProvider());
        await _fixture.InitializeAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("POST /mcp tools/call honua_publish_service")]
    public async Task RedisOffProduction_AdminKeyPublish_CompletesWithCanonicalHandle()
    {
        _fixture.Services.GetRequiredService<IHostEnvironment>().EnvironmentName.Should().Be(Environments.Production);
        UnavailableOperationProposalStore.IsDurable(_fixture.Services.GetService<IOperationProposalStore>())
            .Should().BeTrue("the system database carries the control plane");

        var key = await CreateKeyAsync("redis-off-admin", ["admin:*"]);
        using var admin = ApiKeyClient(key);
        var output = await CallSuccessfulToolAsync(admin, PublishArguments("admin-parcels"));

        await AssertApprovedPublishAsync(output);
    }

    [IntegrationTest]
    [Endpoint("POST /mcp tools/call honua_publish_service")]
    public async Task RedisOffProduction_AdminWriteKeyPublish_CompletesWithCanonicalHandle()
    {
        var key = await CreateKeyAsync("redis-off-operator", ["admin:write"]);
        using var operatorClient = ApiKeyClient(key);

        var output = await CallSuccessfulToolAsync(operatorClient, PublishArguments("operator-parcels"));

        await AssertApprovedPublishAsync(output);
    }

    [IntegrationTest]
    [Endpoint("POST /mcp tools/call honua_publish_service")]
    public async Task Production_BootstrapPublish_IsDeniedWithoutPublishing()
    {
        using var admin = ApiKeyClient(AdminPassword);
        var result = await CallToolAsync(admin, PublishArguments("bootstrap-parcels"));
        result.GetProperty("isError").GetBoolean().Should().BeTrue(result.GetRawText());
        var output = result.GetProperty("structuredContent");

        output.GetProperty("status").GetString().Should().Be("Denied", output.GetRawText());
        output.GetProperty("message").GetString().Should().Contain("/api/v1/admin/api-keys");
        output.TryGetProperty("proposalId", out _).Should().BeFalse();
        await _publishing.DidNotReceive().PublishLayerAsync(
            Arg.Any<string>(), Arg.Any<LayerPublishRequest>(), Arg.Any<CancellationToken>());
    }

    [IntegrationTest]
    [Endpoint("POST /mcp tools/call honua_publish_service")]
    public async Task RedisOffProduction_LayerWriteKeyPublish_IsRefusedWithoutPublishing()
    {
        var key = await CreateKeyAsync("redis-off-layer-writer", ["write:*"]);
        using var writer = ApiKeyClient(key);

        var (status, payload) = await PostToolCallAsync(writer, PublishArguments("writer-parcels"));

        if (status == HttpStatusCode.OK)
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            var refused = root.TryGetProperty("error", out _)
                || (root.GetProperty("result").TryGetProperty("isError", out var isError) && isError.GetBoolean())
                || root.GetProperty("result").GetProperty("structuredContent").GetProperty("status").GetString() == "Denied";
            refused.Should().BeTrue($"a layer write key must not publish: {payload}");
        }
        else
        {
            status.Should().BeOneOf([HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden], payload);
        }

        await _publishing.DidNotReceive().PublishLayerAsync(
            Arg.Any<string>(),
            Arg.Is<LayerPublishRequest>(request => request.LayerName == "writer-parcels"),
            Arg.Any<CancellationToken>());
    }

    private static TestMetadataV2GraphProvider PublishedLayerGraphProvider() => new TestMetadataV2GraphBuilder()
        .AddResource("res-parcels", "Parcels")
        .AddStorageBinding("bind-parcels", "res-parcels", "public.parcels", storageLayerId: 321)
        .AddService("svc-parcels", "default")
        .AddPublication("pub-parcels", "svc-parcels", "res-parcels",
            layerIndex: 3, storageBindingId: "bind-parcels",
            publicationType: MetadataV2LayerType.EsriFeatureLayer)
        .BuildProvider();

    private async Task AssertApprovedPublishAsync(JsonElement proposal)
    {
        proposal.GetProperty("status").GetString().Should().Be("RequiresApproval", proposal.GetRawText());
        await _publishing.DidNotReceive().PublishLayerAsync(
            Arg.Any<string>(), Arg.Any<LayerPublishRequest>(), Arg.Any<CancellationToken>());
        var output = await HumanApprovedOperation.ApproveAndReadHandleAsync(
            _fixture, proposal.GetProperty("proposalId").GetString()!);
        await _publishing.Received(1).PublishLayerAsync(
            Arg.Any<string>(), Arg.Any<LayerPublishRequest>(), Arg.Any<CancellationToken>());
        AssertCanonicalPublish(output);
    }

    private static void AssertCanonicalPublish(JsonElement output)
    {
        output.GetProperty("status").GetString().Should().Be("Completed", output.GetRawText());
        output.GetProperty("operationId").GetString().Should().Be(ServicePublishOperation.OperationId);
        var operationInstanceId = output.GetProperty("operationInstanceId").GetString();
        operationInstanceId.Should().StartWith("opinst-");
        output.GetProperty("handleId").GetString().Should().Be(operationInstanceId);
        output.GetProperty("correlationId").GetString().Should().NotBeNullOrWhiteSpace();
        output.GetProperty("auditId").GetString().Should().NotBeNullOrWhiteSpace();
        output.GetProperty("policyDecision").GetString().Should().Be("Allow");
        output.GetProperty("authorizationOutcome").GetString().Should().NotBeNullOrWhiteSpace();
        output.GetProperty("evidenceRefs").EnumerateArray().Select(item => item.GetString())
            .Should().NotContain(NonDurableDirectOperationInstanceStore.NonDurableEvidenceRef);
        var details = output.GetProperty("result").GetProperty("details");
        details.GetProperty("storageLayerId").GetString().Should().Be("321");
        details.TryGetProperty("serviceLayerIndex", out var serviceLayerIndex).Should().BeTrue(output.GetRawText());
        serviceLayerIndex.GetString().Should().Be("3");
        details.TryGetProperty("layerId", out _).Should().BeFalse();
    }

    private static string PublishArguments(string layerName)
        => $$"""{"connectionId":"11111111-1111-1111-1111-111111111111","schema":"public","table":"parcels","layerName":"{{layerName}}","serviceName":"default"}""";

    private async Task<string> CreateKeyAsync(string name, IReadOnlyList<string> permissions)
    {
        var store = _fixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var created = await store.CreateAsync(name, permissions, DateTimeOffset.UtcNow.AddMinutes(10), "redis-off-test", CancellationToken.None);
        return created.Key;
    }

    private HttpClient ApiKeyClient(string key)
        => _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", key));

    private static async Task<JsonElement> CallSuccessfulToolAsync(HttpClient client, string argumentsJson)
    {
        var result = await CallToolAsync(client, argumentsJson);
        result.GetProperty("isError").GetBoolean().Should().BeFalse(result.GetRawText());
        return result.GetProperty("structuredContent");
    }

    private static async Task<JsonElement> CallToolAsync(HttpClient client, string argumentsJson)
    {
        var (status, payload) = await PostToolCallAsync(client, argumentsJson);
        status.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        root.TryGetProperty("error", out _).Should().BeFalse(payload);
        return root.GetProperty("result").Clone();
    }

    private static async Task<(HttpStatusCode Status, string Payload)> PostToolCallAsync(HttpClient client, string argumentsJson)
    {
        var body = $$$"""{"jsonrpc":"2.0","id":"publish","method":"tools/call","params":{"name":"honua_publish_service","arguments":{{{argumentsJson}}}}}""";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(body, Encoding.UTF8) { Headers = { ContentType = new MediaTypeHeaderValue(JsonMediaType) } },
        };
        using var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }
}

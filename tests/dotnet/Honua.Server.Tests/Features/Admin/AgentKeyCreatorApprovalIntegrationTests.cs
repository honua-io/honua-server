// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

// A person signs in, creates an agent key over the admin API and hands it to an agent; the agent's change
// then waits for an approver. The setting under test decides whether that person may be the approver.
[Collection("Database")]
[SecurityTest]
[Protocol(TestProtocols.Admin, TestProtocols.Mcp)]
[Operation(Operations.ApprovalManagement)]
public sealed class AgentKeyCreatorApprovalIntegrationTests : IAsyncLifetime
{
    private const string Tenant = "public";
    private const string ServiceName = "test";

    private readonly AdminAuthEndpointsTests.StubHttpClientFactory _identity = AdminAuthEndpointsTests.CreateStubFactory();
    private WebAppFixture? _fixture;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        using var identity = _identity;
        if (_fixture is not null)
        {
            await _fixture.DisposeAsync();
        }
    }

    [IntegrationTheory]
    [InlineData("rest")]
    [InlineData("mcp")]
    [Endpoint("POST /api/v1/admin/api-keys")]
    [Endpoint("POST /api/v1/admin/api-keys/{id}/rotate")]
    [Endpoint("POST /api/v1/operations/{id}/submit")]
    [Endpoint("POST /mcp tools/call honua_admin_services_access_policy_set")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    public async Task Approve_SelfApprovalOff_RefusesThePeopleWhoReceivedTheKeyAndAcceptsAnotherApprover(string channel)
    {
        var fixture = await StartAsync(allowSelfApproval: false);
        using var creator = await HumanApprovalHttpClient.AuthenticateAsync(fixture, _identity, "key-creator", Tenant);
        using var rotator = await HumanApprovalHttpClient.AuthenticateAsync(fixture, _identity, "key-rotator", Tenant);
        using var another = await HumanApprovalHttpClient.AuthenticateAsync(fixture, _identity, "another-approver", Tenant);
        var created = await ReadKeyAsync(await creator.Client.PostAsJsonAsync("/api/v1/admin/api-keys", AgentKeyRequest));
        var rotated = await ReadKeyAsync(await rotator.Client.PostAsync($"/api/v1/admin/api-keys/{created.Id}/rotate", content: null));
        var proposalId = await ProposeAsync(fixture, rotated.Key, channel);

        foreach (var holder in new[] { creator, rotator })
        {
            using var refused = await holder.ApproveAsync(proposalId);
            var refusal = await refused.Content.ReadAsStringAsync();
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, refusal);
            refusal.Should().Contain("requires a second person").And.Contain("API key that you created or rotated")
                .And.NotContain("key-creator").And.NotContain("key-rotator").And.NotContain(created.Id);
        }

        (await StatusAsync(fixture, proposalId)).Should().Be(OperationProposalStatus.AwaitingApproval);
        using var accepted = await another.ApproveAsync(proposalId);

        accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
        (await StatusAsync(fixture, proposalId)).Should().Be(OperationProposalStatus.Succeeded);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/api-keys")]
    [Endpoint("POST /api/v1/operations/{id}/submit")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    public async Task Approve_SelfApprovalOn_AcceptsTheCreatorOfTheRequestingKey()
    {
        var fixture = await StartAsync(allowSelfApproval: true);
        using var creator = await HumanApprovalHttpClient.AuthenticateAsync(fixture, _identity, "key-creator", Tenant);
        var created = await ReadKeyAsync(await creator.Client.PostAsJsonAsync("/api/v1/admin/api-keys", AgentKeyRequest));
        var proposalId = await ProposeAsync(fixture, created.Key, "rest");

        using var accepted = await creator.ApproveAsync(proposalId);

        accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
        (await StatusAsync(fixture, proposalId)).Should().Be(OperationProposalStatus.Succeeded);
    }

    private static object AgentKeyRequest => new { name = "agent", kind = "agent", permissions = new[] { "admin:read", "admin:write" } };

    private async Task<WebAppFixture> StartAsync(bool allowSelfApproval)
    {
        _fixture = new WebAppFixture().WithProductionJobSubstrate().UsePrivateDatabase();
        HumanApprovalHttpClient.ConfigureKestrel(_fixture, _identity).ConfigureWebHost(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("Licensing:DevGrantEdition", "Pro");
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            builder.UseSetting("Operations:Approval:AllowSelfApproval", allowSelfApproval ? "true" : "false");
        });
        await _fixture.InitializeAsync();
        await _fixture.Postgres.DataSource.ClearJobSubstrateAsync();
        return _fixture;
    }

    private static async Task<(string Id, string Key)> ReadKeyAsync(HttpResponseMessage response)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            response.IsSuccessStatusCode.Should().BeTrue(body);
            using var document = JsonDocument.Parse(body);
            var data = document.RootElement.GetProperty("data");
            return (data.GetProperty("apiKey").GetProperty("id").GetString()!, data.GetProperty("key").GetString()!);
        }
    }

    private static async Task<string> ProposeAsync(WebAppFixture fixture, string key, string channel)
    {
        using var agent = fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", key));
        using var response = channel == "rest"
            ? await agent.PostAsJsonAsync("/api/v1/operations/admin.services.access-policy.set/submit", new
            {
                serviceName = ServiceName,
                parameters = new { serviceName = ServiceName, allowAnonymous = "false" },
            })
            : await agent.PostAsync("/mcp", new StringContent(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new
                {
                    name = "honua_admin_services_access_policy_set",
                    arguments = new { serviceName = ServiceName, allowAnonymous = false },
                },
            }), Encoding.UTF8, "application/json"));
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        var handle = channel == "rest"
            ? document.RootElement.GetProperty("data")
            : document.RootElement.GetProperty("result").GetProperty("structuredContent");
        handle.GetProperty("status").GetString().Should().Be("RequiresApproval", body);
        return handle.GetProperty("proposalId").GetString()!;
    }

    private static async Task<OperationProposalStatus> StatusAsync(WebAppFixture fixture, string proposalId)
        => (await fixture.Services.GetRequiredService<IOperationProposalStore>().GetAsync(proposalId, CancellationToken.None))!.Status;
}

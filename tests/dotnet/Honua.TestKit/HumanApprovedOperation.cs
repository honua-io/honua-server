// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Infrastructure.Authentication;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.TestKit;

internal static class HumanApprovedOperation
{
    internal static Task<HttpClient> CreateProposerClientAsync(WebAppFixture fixture)
        => CreateKeyClientAsync(fixture, ["admin:write"]);

    internal static Task<HttpClient> CreateAgentClientAsync(WebAppFixture fixture)
        => CreateKeyClientAsync(fixture, ["admin:write", "agent"]);

    internal static async Task<HttpClient> CreateKeyClientAsync(WebAppFixture fixture, string[] permissions)
    {
        var keys = fixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var key = await keys.CreateAsync($"approval-proposer-{Guid.NewGuid():N}", permissions,
            DateTimeOffset.UtcNow.AddMinutes(30), "approval-contract-test", CancellationToken.None);
        var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Add("X-API-Key", key.Key);
        return client;
    }

    internal static async Task<JsonElement> ApproveAndReadHandleAsync(
        WebAppFixture fixture, string proposalId, string expectedApprovalStatus = "Succeeded")
    {
        using var human = await EmulatedHumanApprovalSession.CreateClientAsync(fixture.Services, () => fixture.CreateClient());
        (await ApproveAsync(human, proposalId)).Should().Be(expectedApprovalStatus);
        return await ReadHandleAsync(fixture, human, proposalId);
    }

    internal static async Task<JsonElement> ApproveAndReadHandleAsync(
        WebAppFixture fixture, string proposalId, Func<HttpClient> createClient)
    {
        using var human = await EmulatedHumanApprovalSession.CreateClientAsync(fixture.Services, createClient);
        (await ApproveAsync(human, proposalId)).Should().Be("Succeeded");
        return await ReadHandleAsync(fixture, human, proposalId);
    }

    private static async Task<JsonElement> ReadHandleAsync(WebAppFixture fixture, HttpClient human, string proposalId)
    {
        var proposal = await fixture.Services.GetRequiredService<IOperationProposalStore>().GetAsync(proposalId);
        var operationId = proposal!.Audit.OperationInstanceId;
        operationId.Should().NotBeNullOrWhiteSpace();
        using var readback = await human.GetAsync($"/api/v1/operations/handles/{operationId}");
        readback.EnsureSuccessStatusCode();
        using var handle = JsonDocument.Parse(await readback.Content.ReadAsStringAsync());
        return handle.RootElement.GetProperty("data").Clone();
    }

    internal static async Task<string> ApproveAsync(WebAppFixture fixture, string proposalId)
    {
        using var human = await EmulatedHumanApprovalSession.CreateClientAsync(fixture.Services, () => fixture.CreateClient());
        return await ApproveAsync(human, proposalId);
    }

    private static async Task<string> ApproveAsync(HttpClient human, string proposalId)
    {
        using var review = await human.GetAsync($"/api/v1/admin/proposals/{proposalId}/approval-review");
        review.IsSuccessStatusCode.Should().BeTrue(await review.Content.ReadAsStringAsync());
        using var snapshot = JsonDocument.Parse(await review.Content.ReadAsStringAsync());
        var capability = snapshot.RootElement.GetProperty("review").GetProperty("capability").GetString();
        using var decision = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/proposals/{proposalId}/approve");
        decision.Headers.Add("X-Honua-Approval-Capability", capability);
        using var approved = await human.SendAsync(decision);
        var body = await approved.Content.ReadAsStringAsync();
        approved.IsSuccessStatusCode.Should().BeTrue(body);
        using var approval = JsonDocument.Parse(body);
        return approval.RootElement.GetProperty("status").GetString()!;
    }
}

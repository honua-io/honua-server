// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

// The approver sees the agent key's name and the deciding person's name, not raw principal ids.
public sealed partial class ProposalEndpointsTests
{
    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/api-keys")]
    [Endpoint("GET /api/v1/admin/proposals")]
    [Endpoint("GET /api/v1/admin/proposals/{id}")]
    public async Task Proposals_RequestedByApiKey_ShowTheKeyName()
    {
        var key = await CreateApiKeyAsync("parcel-loader-agent", ["admin:read"]);
        var requester = $"apikey:api-key:{key.ApiKey.Id:D}";
        var proposal = await SeedProposalAsync(requestedBy: requester);

        using var listed = await _client.GetAsync("/api/v1/admin/proposals");
        listed.StatusCode.Should().Be(HttpStatusCode.OK);
        using var list = JsonDocument.Parse(await listed.Content.ReadAsStringAsync());
        var summary = list.RootElement.GetProperty("proposals").EnumerateArray()
            .Single(item => item.GetProperty("proposalId").GetString() == proposal.ProposalId);
        summary.GetProperty("requestedBy").GetString().Should().Be(requester);
        summary.GetProperty("requestedByName").GetString().Should().Be("parcel-loader-agent");

        using var read = await _client.GetAsync($"/api/v1/admin/proposals/{proposal.ProposalId}");
        using var detail = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        detail.RootElement.GetProperty("requestedByName").GetString().Should().Be("parcel-loader-agent");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    public async Task ApproveProposal_PersonApproves_RecordsAndShowsTheApproverName()
    {
        var proposal = await SeedProposalAsync(requestedBy: "agent:proposer");
        using var human = await SignInAsync("dana.approver");

        using var approved = await human.ApproveAsync(proposal.ProposalId);
        var payload = await approved.Content.ReadAsStringAsync();
        approved.StatusCode.Should().Be(HttpStatusCode.OK, payload);

        using var detail = JsonDocument.Parse(payload);
        detail.RootElement.GetProperty("resolvedBy").GetString().Should().Be(human.ActorId);
        detail.RootElement.GetProperty("resolvedByName").GetString().Should().Be("dana.approver");
        (await _proposalStore.GetAsync(proposal.ProposalId))!.HumanApproval!.ActorDisplayName.Should().Be("dana.approver");
    }
}

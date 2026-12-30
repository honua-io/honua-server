// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class AgentProposalReplayIntegrationTests
{
    private static readonly TimeSpan ExportTimeout = TimeSpan.FromMinutes(2);

    [IntegrationTest]
    [Protocol(TestProtocols.Admin, TestProtocols.Mcp)]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_admin_exports_create")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [Endpoint("POST /api/v1/admin/exports")]
    public async Task Export_AgentProposalApprovedByPerson_BecomesReady()
    {
        var exportId = $"agent-{Guid.NewGuid():N}"[..24];
        using var agent = ApiKeyClient(await CreateKeyAsync(["agent", "admin:read", "admin:write", "read:*"]));

        var proposalId = await SubmitExportAsync(agent, exportId);

        await ApproveAndAssertStartedAsync(proposalId);
        (await WaitForExportAsync(exportId)).Should().Be("ready");
        await AssertReplayedWithServerMintedCredentialAsync(proposalId);
    }

    private Task<string> SubmitExportAsync(HttpClient agent, string exportId)
        => SubmitMcpAsync(agent, "honua_admin_exports_create", ExportArguments(exportId));

    private static object ExportArguments(string exportId) => new
    {
        source = new { kind = "layer", serviceId = WebAppFixture.TestServiceId, layerId = WebAppFixture.TestLayerId },
        exportId,
        identityField = "name",
        minZoom = 0,
        maxZoom = 1,
    };

    private async Task ApproveAndAssertStartedAsync(string proposalId)
    {
        using var response = await _approver.ApproveAsync(proposalId);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var proposal = (await _proposals.GetAsync(proposalId, CancellationToken.None))!;
        proposal.Status.Should().NotBe(Honua.Core.Features.ControlPlane.Domain.OperationProposalStatus.Failed, proposal.ResolutionReason);
    }

    private async Task<string?> WaitForExportAsync(string exportId)
    {
        using var admin = ApiKeyClient(WebAppFixture.SharedAdminPassword);
        var deadline = DateTimeOffset.UtcNow + ExportTimeout;
        string? status = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var response = await admin.GetAsync($"/api/v1/admin/exports/{exportId}");
            if (response.StatusCode == HttpStatusCode.OK)
            {
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                status = document.RootElement.GetProperty("data").GetProperty("status").GetString();
                if (status is "ready" or "failed") return status;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }

        return status;
    }
}

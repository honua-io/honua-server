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
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.OperationsToolset;

// The rows of a proposed import are for its proposer and for a full administrator. Every reader sees what
// the import changes, and the approved call runs with the rows as they were proposed.
[Collection(WebAppFixtureJobSubstrateExtensions.JobSubstrateCollection)]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class ProposalContentAccessTests
{
    private const string FirstRow = "first-row-value";
    private const string LastRow = "last-row-value";
    private const int RowCount = 120;

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [Endpoint("GET /api/v1/admin/proposals/{id}")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    public async Task ProposedImport_NamesItsRowsBySizeAndDigest_AndRunsWithTheExactRows()
    {
        await using var host = await AgentJourneyHost.StartAsync();
        using var agent = await HumanApprovedOperation.CreateAgentClientAsync(host.Fixture);
        using var admin = host.Fixture.CreateAdminClient();
        var proposalId = await ProposeAsync(agent);

        (await ReadAsync(admin, proposalId)).Should().Contain(FirstRow).And.Contain(LastRow);
        foreach (var grant in new[] { "admin:read", "admin:approve" })
        {
            using var reader = await HumanApprovedOperation.CreateKeyClientAsync(host.Fixture, [grant]);
            AssertDescribesRows(await ReadAsync(reader, proposalId));
            AssertDescribesRows(await ReadResourceAsync(reader, proposalId));
        }

        await host.ApproveCompletedAsync(proposalId);
        var imported = await new McpJsonRpcClient(agent).ReadApprovedResourceIdsAsync(proposalId);
        imported["rowCount"].Should().Be($"{RowCount}");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/proposals/{id}")]
    public async Task ProposedImport_RowsAreForItsProposer()
    {
        await using var host = await AgentJourneyHost.StartAsync();
        using var agent = await HumanApprovedOperation.CreateAgentClientAsync(host.Fixture);
        using var proposer = await HumanApprovedOperation.CreateKeyClientAsync(host.Fixture, ["admin:read"]);
        var store = host.Fixture.Services.GetRequiredService<IOperationProposalStore>();
        var proposal = await store.GetAsync(await ProposeAsync(agent));
        var own = proposal! with { ProposalId = $"proposal-{Guid.NewGuid():N}", RequestedBy = await ReadActorIdAsync(proposer), Version = 0 };
        (await store.TryCreateAsync(own)).Should().BeTrue();

        (await ReadAsync(proposer, own.ProposalId)).Should().Contain(LastRow);
        (await ReadAsync(proposer, proposal!.ProposalId)).Should().NotContain(LastRow);
        (await ReadResourceAsync(proposer, own.ProposalId)).Should().Contain(FirstRow);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/proposals/{id}")]
    public async Task FailedImport_ReasonNamesNoRowToAReader()
    {
        await using var host = await AgentJourneyHost.StartAsync();
        using var agent = await HumanApprovedOperation.CreateAgentClientAsync(host.Fixture);
        using var admin = host.Fixture.CreateAdminClient();
        using var reader = await HumanApprovedOperation.CreateKeyClientAsync(host.Fixture, ["admin:read"]);
        var store = host.Fixture.Services.GetRequiredService<IOperationProposalStore>();
        var proposal = await store.GetAsync(await ProposeAsync(agent));
        var failed = proposal! with
        {
            ProposalId = $"proposal-{Guid.NewGuid():N}",
            Status = OperationProposalStatus.Failed,
            ResolutionReason = $"Row 2: Column 'name' holds '{LastRow}'.",
            Version = 0,
        };
        (await store.TryCreateAsync(failed)).Should().BeTrue();

        (await ReadReasonAsync(admin, failed.ProposalId)).Should().Contain(LastRow);
        (await ReadReasonAsync(reader, failed.ProposalId)).Should().Be("Import failed.");
        (await ReadResourceAsync(reader, failed.ProposalId)).Should().Contain("Import failed.").And.NotContain(LastRow);
    }

    private static void AssertDescribesRows(string body)
        => body.Should().Contain($"{RowCount} rows").And.Contain("sha256").And.Contain("a full administrator can open the content")
            .And.NotContain(FirstRow).And.NotContain(LastRow);

    private static async Task<string> ProposeAsync(HttpClient agent)
    {
        var rows = Enumerable.Range(2, RowCount - 2).Select(static id => $"{id},inspection site {id},-157.8,21.3");
        var csv = string.Join('\n', ["id,name,longitude,latitude", $"1,{FirstRow},-157.8,21.3", .. rows, $"{RowCount},{LastRow},-157.8,21.3"]);
        Encoding.UTF8.GetByteCount(csv).Should().BeGreaterThan(1024);
        var proposed = await new McpJsonRpcClient(agent).CallToolAsync("honua_ingest_dataset", JsonSerializer.SerializeToElement(
            new { format = "csv", data = csv, datasetName = $"inspections{Guid.NewGuid():N}" }));
        AgentJourneyAssertions.ShouldBeProposal(proposed);
        return proposed.GetProperty("proposalId").GetString()!;
    }

    private static async Task<string> ReadActorIdAsync(HttpClient caller)
    {
        using var response = await caller.PostAsJsonAsync(
            "/api/v1/operations/admin.import.limits/submit", new { parameters = new Dictionary<string, string>() });
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("data").GetProperty("submittedBy").GetString()!;
    }

    private static async Task<string?> ReadReasonAsync(HttpClient caller, string proposalId)
    {
        using var json = JsonDocument.Parse(await ReadAsync(caller, proposalId));
        return json.RootElement.GetProperty("resolutionReason").GetString();
    }

    private static async Task<string> ReadResourceAsync(HttpClient caller, string proposalId)
        => (await new McpJsonRpcClient(caller).ReadResourceAsync($"honua://proposals/{proposalId}")).GetRawText();

    private static async Task<string> ReadAsync(HttpClient caller, string proposalId)
    {
        using var response = await caller.GetAsync($"/api/v1/admin/proposals/{proposalId}");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }
}

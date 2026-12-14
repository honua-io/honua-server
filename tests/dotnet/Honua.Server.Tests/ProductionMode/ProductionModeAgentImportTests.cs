// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Server.Tests.Features.OperationsToolset;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.ProductionMode;

// An agent key imports and publishes on an installed server: Production denies every operation no
// rule allows, so only the one human approval lets the agent's import and publish run.
[Protocol(TestProtocols.Mcp)]
[Operation(Operations.Import)]
public sealed class ProductionModeAgentImportTests
{
    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    [SecurityTest]
    public async Task IngestDataset_UnderProductionDefaults_ApprovedAgentKeyImportSucceeds()
    {
        await using var host = await AgentJourneyHost.StartInProductionModeAsync();
        using var agent = await HumanApprovedOperation.CreateAgentClientAsync(host.Fixture);
        var mcp = new McpJsonRpcClient(agent);
        var proposalId = await AgentAnalysisToLayerJourneyTests.ProposeIngestAsync(mcp, $"prodagentingest{Guid.NewGuid():N}");

        await host.ApproveCompletedAsync(proposalId);

        var result = await mcp.ReadApprovedResourceIdsAsync(proposalId);
        result["rowCount"].Should().Be("1");
        (await host.CountTablesNamedAsync(result["table"])).Should().Be(1);
        var proposal = await host.Fixture.Services.GetRequiredService<IOperationProposalStore>().GetAsync(proposalId);
        (await CountCompletedOperationAuditsAsync(host, proposal!.Audit.OperationInstanceId!))
            .Should().Be(1, "the approved import's completion is recorded in the persisted audit log");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    [SecurityTest]
    public async Task PublishService_UnderProductionDefaults_ApprovedLayerIsQueryable()
    {
        await using var host = await AgentJourneyHost.StartInProductionModeAsync();
        using var agent = await HumanApprovedOperation.CreateAgentClientAsync(host.Fixture);
        var mcp = new McpJsonRpcClient(agent);
        var ingestProposalId = await AgentAnalysisToLayerJourneyTests.ProposeIngestAsync(mcp, $"prodagentpublish{Guid.NewGuid():N}");
        await host.ApproveCompletedAsync(ingestProposalId);
        var ingested = await mcp.ReadApprovedResourceIdsAsync(ingestProposalId);

        var publish = await mcp.CallToolAsync("honua_publish_service", JsonElement.Parse(
            $$"""{"connectionId":"{{host.CatalogConnection}}","schema":"{{ingested["schema"]}}","table":"{{ingested["table"]}}","layerName":"Agent table","serviceName":"agent-table-{{Guid.NewGuid():N}}"}"""));
        AgentJourneyAssertions.ShouldBeProposal(publish);
        var publishProposalId = publish.GetProperty("proposalId").GetString()!;
        await host.ApproveCompletedAsync(publishProposalId);

        var published = await mcp.ReadApprovedResourceIdsAsync(publishProposalId);
        var layer = await mcp.CallToolAsync("honua_query_features", JsonElement.Parse(
            $$"""{"serviceId":"{{published["serviceName"]}}","serviceLayerIndex":{{int.Parse(published["serviceLayerIndex"], CultureInfo.InvariantCulture)}},"outSrid":4326}"""));
        layer.GetProperty("features").EnumerateArray().Should().ContainSingle();
    }

    private static async Task<long> CountCompletedOperationAuditsAsync(AgentJourneyHost host, string operationInstanceId)
    {
        await using var command = host.Fixture.Postgres.DataSource.CreateCommand(
            "SELECT count(*) FROM honua.audit_log WHERE resource_type = 'operation_instance' AND action = 'operation.completed' AND resource_id = $1");
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = operationInstanceId });
        return (long)(await command.ExecuteScalarAsync())!;
    }
}

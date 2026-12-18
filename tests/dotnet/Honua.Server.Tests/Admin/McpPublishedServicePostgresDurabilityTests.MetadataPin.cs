// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Admin;

public sealed partial class McpPublishedServicePostgresDurabilityTests
{
    // An agent's publication proposal is pinned to the service it publishes into. When that service's
    // access changes before a person approves, the system rejects the proposal for re-proposal and no
    // layer is created.
    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp")]
    public async Task ApprovedPublish_AfterTheMetadataBaseChanged_IsRefusedWithoutALayer()
    {
        var first = await PublishAsync(_firstTable, "first layer", "Succeeded");
        first.GetProperty("status").GetString().Should().Be("Completed", first.GetRawText());
        _publishedLayerIds.Add(int.Parse(
            first.GetProperty("result").GetProperty("details").GetProperty("storageLayerId").GetString()!,
            System.Globalization.CultureInfo.InvariantCulture));
        var proposalId = await ProposeAsync(_secondTable, "second layer");

        using var humanAdmin = _fixture.CreateAdminClient();
        using var change = await humanAdmin.PutAsJsonAsync(
            $"/api/v1/admin/services/{_serviceName}/access-policy", new { allowAnonymous = false });
        change.IsSuccessStatusCode.Should().BeTrue(await change.Content.ReadAsStringAsync());

        using var human = await EmulatedHumanApprovalSession.CreateClientAsync(_fixture.Services, () => _fixture.CreateClient());
        using var review = await human.GetAsync($"/api/v1/admin/proposals/{proposalId}/approval-review");
        review.StatusCode.Should().Be(HttpStatusCode.Conflict, await review.Content.ReadAsStringAsync());
        var proposal = await _fixture.Services.GetRequiredService<IOperationProposalStore>().GetAsync(proposalId);
        proposal!.Status.Should().Be(OperationProposalStatus.Rejected);
        proposal.ResolutionReason.Should().Be(LayerPublicationBaseChanged.ProposalReason);
        (await PublishedLayerCountAsync(_secondTable)).Should().Be(0);
    }

    private async Task<string> ProposeAsync(string table, string layerName)
    {
        using var response = await _client.PostAsJsonAsync("/mcp", new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new
            {
                name = "honua_publish_service",
                arguments = new
                {
                    connectionId = _connectionId.ToString("D"),
                    schema = "public",
                    table,
                    layerName,
                    serviceName = _serviceName,
                    geometryColumn = "geom",
                    geometryType = "Point",
                    srid = 4326,
                    primaryKey = "id",
                    fields = new[] { "id", "name" },
                },
            },
        });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        var proposal = document.RootElement.GetProperty("result").GetProperty("structuredContent");
        proposal.GetProperty("status").GetString().Should().Be("RequiresApproval", body);
        return proposal.GetProperty("proposalId").GetString()!;
    }

    private async Task<long> PublishedLayerCountAsync(string table)
    {
        await using var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM honua.layers WHERE table_schema = 'public' AND table_name = @table";
        command.Parameters.AddWithValue("table", table);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class AgentProposalReplayIntegrationTests
{
    [IntegrationTest]
    [Protocol(TestProtocols.Admin, TestProtocols.Mcp)]
    [Operation(Operations.Delete)]
    [Endpoint("POST /mcp tools/call honua_admin_connections_tables_delete")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/tables/{schema}/{table}")]
    public async Task TableDelete_ConnectionNameWithSpace_DropsTheTableAfterApproval()
    {
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var connectionName = $"Imported data {suffix}";
        var connectionId = await CreateConnectionAsync(connectionName);
        try
        {
            var (schema, table) = await ImportPointsAsync($"agent_delete_{suffix}");
            using var agent = await CreateCallerAsync("operator-bearer-mcp");

            var proposalId = await SubmitMcpAsync(agent, "honua_admin_connections_tables_delete", new { id = connectionName, schema, table });
            (await ImportedTableExistsAsync(schema, table)).Should().BeTrue("an agent's delete waits for a person");
            await ApproveAndAssertSucceededAsync(proposalId);

            (await ImportedTableExistsAsync(schema, table)).Should().BeFalse("the approved delete was replayed");
            await AssertReplayedWithServerMintedCredentialAsync(proposalId);
        }
        finally
        {
            using var scope = _fixture.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ISecureConnectionRegistry>().DeleteConnectionAsync(connectionId);
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin, TestProtocols.Mcp)]
    [Operation(Operations.Delete)]
    [Endpoint("POST /mcp tools/call honua_admin_connections_tables_delete")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/tables/{schema}/{table}")]
    public async Task TableDelete_TableInUse_NamesTheUseWhenItIsAskedForAndWhenTheApprovedChangeFails()
    {
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var connectionName = $"Imported data {suffix}";
        var connectionId = await CreateConnectionAsync(connectionName);
        try
        {
            var (schema, table) = await ImportPointsAsync($"agent_delete_{suffix}");
            var delete = new { id = connectionName, schema, table };
            var refusal = $"Table '{schema}.{table}' is still used by view or table '{schema}.{table}_names'.";
            using var agent = await CreateCallerAsync("operator-bearer-mcp");
            var filedWhileUnused = await SubmitMcpAsync(agent, "honua_admin_connections_tables_delete", delete);
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"CREATE VIEW {schema}.{table}_names AS SELECT name FROM {schema}.{table};");

            using var otherAgent = ApiKeyClient(await CreateKeyAsync(ReaderAgent));
            (await CallMcpAsync(otherAgent, "honua_admin_connections_tables_delete", delete)).Replace("\\u0027", "'", StringComparison.Ordinal).Should().Contain(refusal);
            (await _proposals.ListActiveAsync()).Where(proposal => proposal.Plan!.ExecutionPayload!.Contains(table, StringComparison.Ordinal))
                .Should().ContainSingle("nobody is asked to approve the second one").Which.ProposalId.Should().Be(filedWhileUnused);

            using var approval = await _approver.ApproveAsync(filedWhileUnused);
            var failed = (await _proposals.GetAsync(filedWhileUnused, CancellationToken.None))!;
            failed.Status.Should().Be(OperationProposalStatus.Failed);
            failed.ResolutionReason.Should().Contain(refusal);
            (await ImportedTableExistsAsync(schema, table)).Should().BeTrue();
        }
        finally
        {
            using var scope = _fixture.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ISecureConnectionRegistry>().DeleteConnectionAsync(connectionId);
        }
    }

    private async Task<(string Schema, string Table)> ImportPointsAsync(string tableName)
    {
        using var admin = ApiKeyClient(WebAppFixture.SharedAdminPassword);
        using var form = new MultipartFormDataContent();
        using var file = new StringContent("""
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[0,0]},"properties":{"name":"Alpha"}}
            ]}
            """);
        using var name = new StringContent(tableName);
        using var targetSrid = new StringContent("4326");
        form.Add(file, "File", "points.geojson");
        form.Add(name, "TableName");
        form.Add(targetSrid, "TargetSrid");
        using var response = await admin.PostAsync("/api/v1/admin/import/upload", form);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        var result = document.RootElement.TryGetProperty("data", out var data) ? data : document.RootElement;
        return (result.GetProperty("schema").GetString()!, result.GetProperty("physicalTableName").GetString()!);
    }

    private async Task<bool> ImportedTableExistsAsync(string schema, string table)
    {
        await using var command = _fixture.Postgres.DataSource.CreateCommand("SELECT to_regclass(format('%I.%I', @schema, @table)) IS NOT NULL");
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("table", table);
        return await command.ExecuteScalarAsync() is true;
    }
}

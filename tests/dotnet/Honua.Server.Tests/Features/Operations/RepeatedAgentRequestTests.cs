// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Operations;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Honua.Server.Tests.Features.OperationsToolset;

// An agent that files the same change again, because it missed the answer, must not get it done twice.
[Collection(WebAppFixtureJobSubstrateExtensions.JobSubstrateCollection)]
[Protocol(TestProtocols.Mcp)]
[Operation(Operations.Import)]
public sealed class RepeatedAgentRequestTests : IAsyncLifetime
{
    private const string BufferInputs =
        """{"wkb":"AQEAAAAAAAAAAAAAAAAAAAAAAAAA","srid":"32610","distance":"500","geodesic":"false"}""";

    private const string StartBuffer = """{"processId":"geometry.buffer","inputs":""" + BufferInputs + "}";

    private const string ExecuteBuffer =
        """{"plan":{"planId":"repeated-buffer","steps":[{"stepId":"buffer","kind":"Geoprocess","processId":"geometry.buffer","inputs":"""
        + BufferInputs + ""","dependsOn":[]}],"outputs":["FeatureLayer"]}}""";

    private readonly string _dataset = $"benches{Guid.NewGuid():N}";
    private AgentJourneyHost _host = null!;
    private HttpClient _agent = null!;
    private McpJsonRpcClient _mcp = null!;

    public async Task InitializeAsync()
    {
        _host = await AgentJourneyHost.StartAsync();
        _agent = await HumanApprovedOperation.CreateProposerClientAsync(_host.Fixture);
        _mcp = new McpJsonRpcClient(_agent);
    }

    public async Task DisposeAsync()
    {
        _agent.Dispose();
        await _host.DisposeAsync();
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    public async Task AppendFiledTwice_StoresOneRequestAndAddsTheRowsOnce()
    {
        var created = await FileAsync("createOnly");
        await _host.ApproveCompletedAsync(ProposalId(created));
        var table = (await _mcp.ReadApprovedResourceIdsAsync(ProposalId(created)))["table"];

        var first = await FileAsync("append");
        var second = await FileAsync("append");

        ProposalId(second).Should().Be(ProposalId(first));
        second.GetRawText().Should().Contain("already filed");
        first.GetRawText().Should().NotContain("already filed");
        await ApproveEveryOpenRequestAsync();
        (await CountRowsAsync(table)).Should().Be(10);

        var again = await FileAsync("append");

        ProposalId(again).Should().NotBe(ProposalId(first), "the first request has ended, so this one is on purpose");
        await ApproveEveryOpenRequestAsync();
        (await CountRowsAsync(table)).Should().Be(15);
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    public async Task SameRequest_FromSeveralCallsAtOnce_IsStoredOnce()
    {
        var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => FileAsync("createOnly")));

        answers.Select(ProposalId).Distinct().Should().ContainSingle();
        (await OpenProposalIdsAsync()).Should().ContainSingle();
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    public async Task SameKeyRevocation_FromSeveralCallsAtOnce_IsStoredOnce()
    {
        var key = await _host.Fixture.Services.GetRequiredService<IAdminApiKeyStore>().CreateAsync(
            "revoked-twice", ["admin:read"], DateTimeOffset.UtcNow.AddMinutes(30), nameof(RepeatedAgentRequestTests), CancellationToken.None);

        var answers = await FileAtOnceAsync("honua_admin_api_key_revoke", $$"""{"id":"{{key.Record.Id}}"}""");

        answers.Select(ProposalId).Distinct().Should().ContainSingle();
    }

    [IntegrationTheory]
    [InlineData("honua_execute_plan", ExecuteBuffer)]
    [InlineData("honua_start_process", StartBuffer)]
    [Endpoint("POST /mcp")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    public async Task SamePlan_FromSeveralCallsAtOnce_IsStoredOnceUntilItHasEnded(string tool, string arguments)
    {
        var answers = await FileAtOnceAsync(tool, arguments);

        var proposalId = answers.Select(ProposalId).Distinct().Should().ContainSingle().Subject;
        answers.Count(static answer => answer.GetRawText().Contains("already filed", StringComparison.Ordinal)).Should().Be(answers.Length - 1);

        var keyed = await FileAsync(tool, arguments.Insert(1, "\"idempotencyKey\":\"on-purpose\","));
        var otherDistance = await FileAsync(tool, arguments.Replace("\"500\"", "\"250\"", StringComparison.Ordinal));
        using var otherAgent = await HumanApprovedOperation.CreateProposerClientAsync(_host.Fixture);
        var fromOtherKey = await new McpJsonRpcClient(otherAgent).CallToolAsync(tool, JsonElement.Parse(arguments));
        new[] { proposalId, ProposalId(keyed), ProposalId(otherDistance), ProposalId(fromOtherKey) }.Should().OnlyHaveUniqueItems();

        await _host.ApproveAsync(proposalId);
        (await _mcp.WaitForJobAsync(await _mcp.ReadApprovedJobIdAsync(proposalId))).Should().Be("Succeeded");
        await ReconcileUntilEndedAsync(proposalId);
        ProposalId(await FileAsync(tool, arguments)).Should().NotBe(proposalId, "the first request has ended");
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    public async Task SameRequest_FromAnotherKeyOrWithOtherArguments_IsARequestOfItsOwn()
    {
        var first = await FileAsync("createOnly");
        using var otherAgent = await HumanApprovedOperation.CreateProposerClientAsync(_host.Fixture);

        var fromOtherKey = await FileAsync(new McpJsonRpcClient(otherAgent), "createOnly");
        var withOtherMode = await FileAsync("replace");

        new[] { first, fromOtherKey, withOtherMode }.Select(ProposalId).Should().OnlyHaveUniqueItems();
    }

    private Task<JsonElement> FileAsync(string loadMode) => FileAsync(_mcp, loadMode);

    private async Task<JsonElement> FileAsync(McpJsonRpcClient mcp, string loadMode)
    {
        var features = string.Join(',', Enumerable.Range(1, 5).Select(static number =>
            $$$"""{"type":"Feature","properties":{"number":{{{number}}}},"geometry":{"type":"Point","coordinates":[-157.86,21.31]}}"""));
        var data = JsonSerializer.Serialize($$"""{"type":"FeatureCollection","features":[{{features}}]}""");
        var answer = await mcp.CallToolAsync("honua_ingest_dataset", JsonElement.Parse(
            $$"""{"format":"geojson","data":{{data}},"datasetName":"{{_dataset}}","loadMode":"{{loadMode}}"}"""));
        AgentJourneyAssertions.ShouldBeProposal(answer);
        return answer;
    }

    private async Task<JsonElement> FileAsync(string tool, string arguments)
    {
        var answer = await _mcp.CallToolAsync(tool, JsonElement.Parse(arguments));
        AgentJourneyAssertions.ShouldBeProposal(answer);
        return answer;
    }

    private Task<JsonElement[]> FileAtOnceAsync(string tool, string arguments)
        => Task.WhenAll(Enumerable.Range(0, 4).Select(_ => FileAsync(tool, arguments)));

    private static string ProposalId(JsonElement answer) => answer.GetProperty("proposalId").GetString()!;

    private async Task ApproveEveryOpenRequestAsync()
    {
        foreach (var proposalId in await OpenProposalIdsAsync())
        {
            await _host.ApproveCompletedAsync(proposalId);
        }
    }

    // The server settles a finished job's proposal on a timer; the test runs those sweeps itself.
    private async Task ReconcileUntilEndedAsync(string proposalId)
    {
        var services = _host.Fixture.Services;
        using var operations = ActivatorUtilities.CreateInstance<QueuedOperationReconciler>(services);
        using var approvals = ActivatorUtilities.CreateInstance<PlannedProposalReconciler>(services);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (!OperationProposalStatuses.HasEnded((await services.GetRequiredService<IOperationProposalStore>().GetAsync(proposalId))!.Status))
        {
            DateTimeOffset.UtcNow.Should().BeBefore(deadline, "the finished job ends its proposal");
            await operations.SweepOnceAsync();
            await approvals.SweepOnceAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }

    private async Task<string[]> OpenProposalIdsAsync()
    {
        var active = await _host.Fixture.Services.GetRequiredService<IOperationProposalStore>().ListActiveAsync();
        return [.. active.Where(proposal => proposal.Plan.ExecutionPayload?.Contains(_dataset, StringComparison.Ordinal) == true)
            .Select(static proposal => proposal.ProposalId)];
    }

    private async Task<long> CountRowsAsync(string table)
    {
        await using var connection = await _host.Fixture.Postgres.GetConnectionAsync();
        await using var schema = new NpgsqlCommand("SELECT table_schema FROM information_schema.tables WHERE table_name = @table", connection);
        schema.Parameters.AddWithValue("table", table);
        var schemaName = (string)(await schema.ExecuteScalarAsync())!;
        await using var count = new NpgsqlCommand($"SELECT count(*) FROM \"{schemaName}\".\"{table}\"", connection);
        return Convert.ToInt64(await count.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
}

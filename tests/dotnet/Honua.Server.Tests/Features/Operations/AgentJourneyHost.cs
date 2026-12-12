// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Core.Features.Operations.Services;
using Honua.Server.Features.Operations;
using Honua.TestKit;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Server.Tests.Features.OperationsToolset;

internal static class AgentJourneyAssertions
{
    public static void ShouldBeProposal(JsonElement structured)
    {
        var text = structured.GetRawText();
        structured.TryGetProperty("isError", out _).Should().BeFalse(text);
        structured.GetProperty("proposalId").GetString().Should().NotBeNullOrWhiteSpace(text);
        structured.GetProperty("status").GetString().Should().BeOneOf(["AwaitingApproval", "RequiresApproval"], text);
    }
}

internal sealed record PublishedLayer(string ServiceName, int LayerIndex);

internal sealed class AgentJourneyHost : IAsyncDisposable
{
    // Ceilings live in the shared system schema under this host's process-local keys; a later
    // host in the same database cannot decrypt them and fails every agent authority read.
    private readonly List<(string? TenantId, string PrincipalId)> _limitedProposers = [];

    private AgentJourneyHost(WebAppFixture fixture, Guid catalogConnection)
    {
        Fixture = fixture;
        CatalogConnection = catalogConnection;
    }

    public WebAppFixture Fixture { get; }

    public Guid CatalogConnection { get; }

    public static Task<AgentJourneyHost> StartAsync() => StartAsync(new Dictionary<string, string>());

    public static Task<AgentJourneyHost> StartAsync(IReadOnlyDictionary<string, string> settings)
        => StartCoreAsync(settings, configureServices: null);

    public static Task<AgentJourneyHost> StartWithProductionPolicyAsync(IReadOnlyDictionary<string, string> settings)
        => StartCoreAsync(settings, ConfigureProductionOperationPolicy);

    private static void ConfigureProductionOperationPolicy(IServiceCollection services)
    {
        services.RemoveAll<IOperationPolicyDecisionPoint>();
        services.AddSingleton<IOperationPolicyDecisionPoint>(sp =>
        {
            var initiation = sp.GetService<OperationInitiationResolver>();
            return new CanonicalOperationPolicyDecisionPoint(
                new CanonicalOperationPolicyConfiguration(sp.GetRequiredService<IOptions<OperationPolicyOptions>>(), true),
                sp.GetRequiredService<IGuardrailLadder>(),
                initiation is null ? null : initiation.ResolveAsync);
        });
    }

    private static async Task<AgentJourneyHost> StartCoreAsync(
        IReadOnlyDictionary<string, string> settings,
        Action<IServiceCollection>? configureServices)
    {
        var fixture = new WebAppFixture().WithProductionJobSubstrate()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureWebHost(builder =>
            {
                foreach (var (key, value) in settings)
                {
                    builder.UseSetting(key, value);
                }

                builder.UseSetting("Public:BaseUrl", "http://localhost");
                builder.UseSetting("Licensing:DevGrantEdition", "Pro");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            })
            .ConfigureServices(services =>
            {
                services.AddJobWorker();
                configureServices?.Invoke(services);
            });
        await PostgresJobHost.StartAsync(fixture);
        await JobArtifactImportReceipts.InstallAsync(fixture);
        await Honua.Server.Tests.Admin.McpPublicationFixtureSetup.InstallPromotionStoresAsync(fixture);
        return new AgentJourneyHost(fixture, await CatalogPublishConnection.CreateAsync(fixture, nameof(AgentJourneyHost)));
    }

    public async Task<long> CountJobsAsync()
    {
        var store = Fixture.Services.GetRequiredService<IExecutionJobStore>();
        var page = await store.QueryAsync(new ExecutionJobQuery());
        return page.Items.Count;
    }

    public async Task<int> CountProposalsAsync()
    {
        var proposals = await Fixture.Services.GetRequiredService<IOperationProposalStore>().ListActiveAsync();
        return proposals.Count;
    }

    public async Task ApproveAsync(string proposalId)
        => (await HumanApprovedOperation.ApproveAsync(Fixture, proposalId)).Should().BeOneOf("Submitted", "Succeeded");

    public async Task ApproveCompletedAsync(string proposalId)
    {
        var status = await HumanApprovedOperation.ApproveAsync(Fixture, proposalId);
        var proposal = await Fixture.Services.GetRequiredService<IOperationProposalStore>().GetAsync(proposalId);
        status.Should().Be("Succeeded", JsonSerializer.Serialize(proposal));
    }

    public async Task ApproveRefusedAsync(string proposalId, string refusalSubject)
    {
        var status = await HumanApprovedOperation.ApproveAsync(Fixture, proposalId);
        var proposal = JsonSerializer.Serialize(
            await Fixture.Services.GetRequiredService<IOperationProposalStore>().GetAsync(proposalId));
        status.Should().Be("Failed", proposal);
        proposal.Should().Contain(refusalSubject, "the refusal names what the agent may not do");
    }

    // Narrows the proposing agent to the listed operations after it proposed, before anyone approves.
    public async Task LimitProposerAsync(string proposalId, IReadOnlyList<string> allowedOperationIds)
    {
        var proposal = await Fixture.Services.GetRequiredService<IOperationProposalStore>().GetAsync(proposalId);
        _limitedProposers.Add((proposal!.TenantId, proposal.RequestedBy!));
        await Fixture.Services.GetRequiredService<IAgentAuthorityStore>().SetAsync(new AgentAuthorityCeiling
        {
            TenantId = proposal.TenantId,
            PrincipalId = proposal.RequestedBy!,
            AllowedOperationIds = allowedOperationIds,
            MaximumBlastRadius = Enum.GetValues<OperationBlastRadiusClass>().Max(),
            MaximumSideEffect = Enum.GetValues<OperationSideEffectClass>().Max(),
        });
    }

    public Task<long> CountTablesNamedAsync(string name)
        => CountAsync("SELECT count(*) FROM information_schema.tables WHERE table_name ILIKE '%' || @name || '%'",
            new NpgsqlParameter("name", name));

    public Task<long> CountResultImportsAsync()
    {
        var schema = Fixture.Services.GetRequiredService<IConfiguration>()["Database:Schema"] ?? "honua";
        return CountAsync($"SELECT count(*) FROM \"{schema}\".job_artifact_import_receipt");
    }

    private async Task<long> CountAsync(string sql, params NpgsqlParameter[] parameters)
    {
        await using var connection = new NpgsqlConnection(Fixture.Postgres.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public async Task<string> ReadLayerAnonymouslyAsync(PublishedLayer layer)
    {
        using var anonymous = Fixture.CreateClient();
        using var response = await anonymous.GetAsync(
            $"/rest/services/{layer.ServiceName}/FeatureServer/{layer.LayerIndex}/query?where=1%3D1&returnGeometry=true&f=json");
        return $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}";
    }

    public async Task<string> SubmitOgcBufferAsync(HttpClient owner, string wkb)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/ogc/processes/processes/geometry.buffer/execution");
        request.Headers.Add("Prefer", "respond-async");
        request.Content = new StringContent(
            $$$"""{"response":"document","inputs":{"wkb":"{{{wkb}}}","srid":4326,"distance":0.001}}""",
            Encoding.UTF8, "application/json");
        using var submit = await owner.SendAsync(request);
        var body = await submit.Content.ReadAsStringAsync();
        submit.StatusCode.Should().Be(HttpStatusCode.Created, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("jobID").GetString()!;
    }

    public async ValueTask DisposeAsync()
    {
        var authority = Fixture.Services.GetRequiredService<IAgentAuthorityStore>();
        foreach (var (tenantId, principalId) in _limitedProposers)
        {
            await authority.DeleteAsync(tenantId, principalId);
        }

        await CatalogPublishConnection.DeleteAsync(Fixture, CatalogConnection);
        await Fixture.DisposeAsync();
    }
}

internal sealed class McpJsonRpcClient(HttpClient client)
{
    private int _nextId;

    public async Task<JsonElement> CallToolAsync(string name, JsonElement arguments)
    {
        var root = await SendAsync("tools/call", new { name, arguments });
        var result = root.GetProperty("result");
        var structured = result.GetProperty("structuredContent").Clone();
        if (result.TryGetProperty("isError", out var isError) && isError.GetBoolean())
        {
            throw new Xunit.Sdk.XunitException($"{name} returned an error: {result.GetRawText()}");
        }

        return structured;
    }

    public async Task<JsonElement> ReadResourceAsync(string uri)
    {
        var root = await SendAsync("resources/read", new { uri });
        var text = root.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString()!;
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    public async Task<string> ReadApprovedJobIdAsync(string proposalId)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (true)
        {
            var proposal = await ReadResourceAsync($"honua://proposals/{proposalId}");
            if (proposal.TryGetProperty("executionOperationId", out var jobId) && jobId.GetString() is { Length: > 0 } id)
            {
                return id;
            }

            DateTimeOffset.UtcNow.Should().BeBefore(deadline, proposal.GetRawText());
            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }

    public async Task<IReadOnlyDictionary<string, string>> ReadApprovedResourceIdsAsync(string proposalId)
    {
        var proposal = await ReadResourceAsync($"honua://proposals/{proposalId}");
        proposal.GetProperty("status").GetString().Should().Be("Succeeded", proposal.GetRawText());
        proposal.TryGetProperty("resourceIds", out var resourceIds).Should().BeTrue(proposal.GetRawText());
        resourceIds.ValueKind.Should().Be(JsonValueKind.Object, proposal.GetRawText());
        return resourceIds.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.GetString()!);
    }

    public async Task<string> WaitForJobAsync(string jobId)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (true)
        {
            var job = await ReadResourceAsync($"honua://jobs/{jobId}");
            var status = job.GetProperty("status").GetString()!;
            if (status is "Succeeded" or "Failed" or "Cancelled" || DateTimeOffset.UtcNow > deadline)
            {
                return status;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }

    private async Task<JsonElement> SendAsync(string method, object parameters)
    {
        var payload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = Interlocked.Increment(ref _nextId),
            method,
            @params = parameters,
        });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/mcp", content);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse(body);
        return document.RootElement.Clone();
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Identity.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Db.Postgres.Features.Identity;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Features.Infrastructure.Authentication;
using Honua.Server.Features.Operations;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class AgentProposalReplayIntegrationTests
{
    private const string ExportIdentityField = "name";
    private static readonly TimeSpan ExportTimeout = TimeSpan.FromMinutes(2);

    [IntegrationTheory]
    [InlineData("agent-reader-key")]
    [InlineData("operator-bearer-mcp")]
    [InlineData("oidc-admin-mcp")]
    [Protocol(TestProtocols.Admin, TestProtocols.Mcp)]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_admin_exports_create")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [Endpoint("POST /api/v1/admin/exports")]
    public async Task Export_AgentProposalApprovedByPerson_BecomesReady(string caller)
    {
        var exportId = NewExportId();
        using var agent = caller == "agent-reader-key" ? ApiKeyClient(await CreateKeyAsync(ReaderAgent)) : await CreateCallerAsync(caller);

        var proposalId = await SubmitMcpAsync(agent, "honua_admin_exports_create", ExportArguments(exportId));
        (await FindExportAsync(exportId)).Should().BeNull("an agent's Export waits for a person");

        await ApproveAndAssertAcceptedAsync(proposalId);
        (await WaitForExportAsync(exportId)).Should().Be(ExportResponse.Ready);
        await AssertReplayedWithServerMintedCredentialAsync(proposalId);
    }

    [IntegrationTheory]
    [InlineData("the Layer does not exist", ExportProposalAuthorization.RequesterRefused)]
    [InlineData("the Service does not exist", ExportProposalAuthorization.RequesterRefused)]
    [InlineData("the key may not change administration settings", "Caller is not authorized to invoke admin operations.")]
    [Protocol(TestProtocols.Admin, TestProtocols.Mcp)]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_admin_exports_create")]
    public async Task Export_RequesterThatMayNotExportTheLayer_IsRefusedBeforeAPersonIsAsked(string reason, string refusal)
    {
        var exportId = NewExportId();
        var sourceIsMissing = reason.EndsWith("does not exist", StringComparison.Ordinal);
        using var agent = ApiKeyClient(await CreateKeyAsync(sourceIsMissing ? ReaderAgent : ["agent", "ops:propose", "read:*"]));
        var layerId = reason == "the Layer does not exist" ? WebAppFixture.TestLayerId + 1000 : WebAppFixture.TestLayerId;
        var serviceId = reason == "the Service does not exist" ? "svc-missing" : WebAppFixture.TestServiceId;

        var answer = await CallMcpAsync(agent, "honua_admin_exports_create", ExportArguments(exportId, layerId, serviceId));

        answer.Should().Contain(refusal, reason);
        (await _proposals.ListActiveAsync()).Should().NotContain(
            proposal => proposal.Plan!.ExecutionPayload!.Contains(exportId, StringComparison.Ordinal), "nobody is asked to approve it");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin, TestProtocols.Mcp)]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_admin_exports_create")]
    public async Task Export_AdministratorWithoutAccessToTheLayer_IsRefusedBeforeAPersonIsAsked()
    {
        var exportId = NewExportId();
        using var agent = ApiKeyClient(await CreateKeyAsync(ReaderAgent));
        _layerAccess.IsRefused = static caller => ApiKeyActorOf(caller) is not null;

        var answer = await CallMcpAsync(agent, "honua_admin_exports_create", ExportArguments(exportId));

        answer.Should().Contain(ExportProposalAuthorization.RequesterRefused);
        (await _proposals.ListActiveAsync()).Should().NotContain(
            proposal => proposal.Plan!.ExecutionPayload!.Contains(exportId, StringComparison.Ordinal), "nobody is asked to approve it");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin, TestProtocols.Mcp)]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_admin_exports_create")]
    public async Task Export_RequesterWithATokenExchangedForAKey_IsRefusedBeforeAPersonIsAsked()
    {
        var exportId = NewExportId();
        var token = await ExchangeForPortalTokenAsync(await CreateKeyAsync(["admin:*"]));
        using var agent = _fixture.CreateClient(
            client => client.DefaultRequestHeaders.Add(PortalTokenAuthenticationHandler.GeoServicesAuthorizationHeader, $"Bearer {token}"));

        var answer = await CallMcpAsync(agent, "honua_admin_exports_create", ExportArguments(exportId));

        answer.Should().Contain(ApprovedOperationRequester.ExchangedTokenRefused);
        (await _proposals.ListActiveAsync()).Should().NotContain(
            proposal => proposal.Plan!.ExecutionPayload!.Contains(exportId, StringComparison.Ordinal), "nobody is asked to approve it");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin, TestProtocols.Mcp)]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [Endpoint("POST /api/v1/admin/exports")]
    public async Task Export_RequesterThatLostAccessToTheLayerAfterFiling_IsNotRun()
    {
        var exportId = NewExportId();
        using var agent = ApiKeyClient(await CreateKeyAsync(ReaderAgent));
        var proposalId = await SubmitMcpAsync(agent, "honua_admin_exports_create", ExportArguments(exportId));
        var requester = (await _proposals.GetAsync(proposalId, CancellationToken.None))!.RequestedBy;
        _layerAccess.IsRefused = caller => ApiKeyActorOf(caller) == requester;

        using var response = await _approver.ApproveAsync(proposalId);

        (await _proposals.GetAsync(proposalId, CancellationToken.None))!.Status.Should().Be(
            OperationProposalStatus.Failed, "the key is valid and administers the server, but may not export this Layer now");
        (await FindExportAsync(exportId)).Should().BeNull();
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin, TestProtocols.Mcp)]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [Endpoint("POST /api/v1/admin/exports")]
    public async Task Export_RequesterKeyRevokedBeforeApproval_IsNotRun()
    {
        var exportId = NewExportId();
        var key = await CreateKeyAsync(ReaderAgent);
        using var agent = ApiKeyClient(key);
        var proposalId = await SubmitMcpAsync(agent, "honua_admin_exports_create", ExportArguments(exportId));

        await RevokeRequesterKeyAsync(proposalId);
        using var response = await _approver.ApproveAsync(proposalId);

        var proposal = (await _proposals.GetAsync(proposalId, CancellationToken.None))!;
        response.IsSuccessStatusCode.Should().BeFalse("the approval itself is refused");
        proposal.Status.Should().Be(OperationProposalStatus.AwaitingApproval, "the approver may export the Layer, but the requester no longer may");
        (await FindExportAsync(exportId)).Should().BeNull();
    }

    [IntegrationTheory]
    [InlineData("lost the administrator role")]
    [InlineData("deactivated")]
    [Protocol(TestProtocols.Admin, TestProtocols.Mcp)]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [Endpoint("POST /api/v1/admin/exports")]
    public async Task Export_SignedInRequesterNoLongerAnActiveAdministrator_IsNotRun(string change)
    {
        var exportId = NewExportId();
        using var agent = await CreateCallerAsync("oidc-admin-mcp");
        var proposalId = await SubmitMcpAsync(agent, "honua_admin_exports_create", ExportArguments(exportId));

        await _fixture.Services.GetRequiredService<PostgresUserStore>().SeedAsync(new ManagedUser
        {
            UserId = $"requester-{exportId}",
            ExternalId = "oidc-agent-administrator",
            ExternalIssuer = Issuer,
            DisplayName = "Former administrator",
            ProvisioningSource = "oidc",
            Roles = [change == "deactivated" ? "admin" : "viewer"],
            IsActive = change != "deactivated",
        });
        using var response = await _approver.ApproveAsync(proposalId);

        (await _proposals.GetAsync(proposalId, CancellationToken.None))!.Status.Should().Be(OperationProposalStatus.Failed);
        (await FindExportAsync(exportId)).Should().BeNull();
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/exports")]
    public async Task Export_ApprovedOperationCredentialWithoutItsRunningProposal_IsRefused()
    {
        var exportId = NewExportId();
        using var agent = ApiKeyClient(await CreateKeyAsync(ReaderAgent));
        var proposalId = await SubmitMcpAsync(agent, "honua_admin_exports_create", ExportArguments(exportId));
        using var credential = ApiKeyClient(await CreateKeyAsync(
        [
            .. AdminApiKeyPermission.CreateApprovedOperationGrants("POST", "/api/v1/admin/exports", Tenant),
            FolderOperationCredential.ProposalGrant(proposalId),
        ]));
        credential.DefaultRequestHeaders.Add(OperationLineageHeaders.ProposalId, proposalId);

        using var content = new StringContent(JsonSerializer.Serialize(ExportArguments(exportId)), Encoding.UTF8, "application/json");
        using var response = await credential.PostAsync("/api/v1/admin/exports", content);

        var refusal = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, refusal);
        refusal.Should().Contain(ApprovedOperationRequester.RightsUnavailable);
        (await FindExportAsync(exportId)).Should().BeNull();
    }

    [IntegrationTheory]
    [InlineData("rows")]
    [InlineData("field")]
    [Protocol(TestProtocols.Admin, TestProtocols.Mcp)]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/exports")]
    [Endpoint("GET /api/v1/exports/{exportId}/{version}/{fileName}")]
    public async Task Export_RequesterWithAReadRule_GetsTheFilesOnlyWithoutTheRule(string restriction)
    {
        var exportId = NewExportId();
        using var agent = ApiKeyClient(await CreateKeyAsync(ReaderAgent));
        await using var scope = _fixture.Services.CreateAsyncScope();
        await ApproveAndAssertAcceptedAsync(await SubmitMcpAsync(agent, "honua_admin_exports_create", ExportArguments(exportId)));
        (await WaitForExportAsync(exportId)).Should().Be(ExportResponse.Ready);
        var file = await ParquetRouteAsync(exportId);
        var policyId = await RestrictAgentsAsync(scope.ServiceProvider, restriction);
        try
        {
            (await StatusOfAsync(agent, file)).Should().Be(HttpStatusCode.Forbidden, "the files hold what the rule keeps from the requester");
        }
        finally
        {
            await RemoveRestrictionAsync(scope.ServiceProvider, (restriction, policyId));
        }

        (await StatusOfAsync(agent, file)).Should().Be(HttpStatusCode.OK, "nothing is kept from the requester now");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin, TestProtocols.Mcp)]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/exports")]
    public async Task Export_RequesterThatMayReadNoRow_FailsAndSaysSo()
    {
        var exportId = NewExportId();
        using var agent = ApiKeyClient(await CreateKeyAsync(ReaderAgent));
        await using var scope = _fixture.Services.CreateAsyncScope();
        var policyId = await RestrictAgentsAsync(scope.ServiceProvider, "rows");
        try
        {
            await ApproveAndAssertAcceptedAsync(await SubmitMcpAsync(agent, "honua_admin_exports_create", ExportArguments(exportId)));

            (await WaitForExportAsync(exportId)).Should().Contain("may read no feature");
            var export = (await FindExportAsync(exportId))!.Value;
            (export.TryGetProperty("currentVersion", out var version) ? version.GetString() : null).Should().BeNull();
        }
        finally
        {
            await RemoveRestrictionAsync(scope.ServiceProvider, ("rows", policyId));
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin, TestProtocols.Mcp)]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/exports")]
    [Endpoint("GET /api/v1/admin/exports/{exportId}")]
    [Endpoint("POST /mcp tools/call honua_diagnose_job")]
    public async Task Export_PublishedColumnIsGone_NamesTheColumnInTheExportAndInTheDiagnosis()
    {
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var table = $"agent_replay_{suffix}";
        var exportId = NewExportId();
        var connectionId = await CreateConnectionAsync($"agent-replay-{suffix}");
        await CreatePointTableAsync(table);
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"ALTER TABLE public.{table} RENAME COLUMN name TO survey_mark;");
        try
        {
            using var publisher = await CreateCallerAsync("operator-bearer-mcp");
            await ApproveAndAssertSucceededAsync(await SubmitLayerPublishAsync(publisher, connectionId, table, "survey_mark"));
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"ALTER TABLE public.{table} RENAME COLUMN survey_mark TO former_mark;");

            using var admin = ApiKeyClient(WebAppFixture.SharedAdminPassword);
            using var started = await admin.PostAsJsonAsync("/api/v1/admin/exports", new
            {
                source = new { kind = "layer", serviceId = table, layerId = await ServiceLayerIndexAsync(table) },
                exportId,
            });
            started.StatusCode.Should().Be(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync());

            (await WaitForExportAsync(exportId)).Should().Contain("survey_mark");
            var jobId = (await FindExportAsync(exportId))!.Value.GetProperty("jobId").GetString();
            (await CallMcpAsync(admin, "honua_diagnose_job", new { jobId })).Should().Contain("survey_mark");
        }
        finally
        {
            await RemovePublishedLayerAsync(connectionId, table, table);
        }
    }

    private async Task<int> ServiceLayerIndexAsync(string service)
    {
        var snapshot = await _fixture.Services.GetRequiredService<IMetadataV2GraphProvider>().GetCurrentAsync(CancellationToken.None);
        var serviceId = snapshot.Graph.Services.First(candidate => candidate.Metadata.Name == service).Metadata.Id;
        return snapshot.Graph.Publications.First(layer => layer.ServiceId == serviceId).LayerIndex!.Value;
    }

    private static string[] ReaderAgent => ["agent", "admin:read", "admin:write", "read:*"];

    private static string? ApiKeyActorOf(ClaimsPrincipal caller)
        => CanonicalSecurityActor.Resolve(caller)?.ActorId is { } actor && actor.Contains(":api-key:", StringComparison.Ordinal)
            ? actor
            : null;

    private static string NewExportId() => $"agent-{Guid.NewGuid():N}"[..24];

    private static object ExportArguments(
        string exportId, int layerId = WebAppFixture.TestLayerId, string serviceId = WebAppFixture.TestServiceId) => new
    {
        source = new { kind = "layer", serviceId, layerId },
        exportId,
        identityField = ExportIdentityField,
        minZoom = 0,
        maxZoom = 1,
    };

    private static async Task<string> CallMcpAsync(HttpClient agent, string tool, object arguments)
    {
        var request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = tool, arguments },
        });
        using var content = new StringContent(request, Encoding.UTF8, "application/json");
        using var response = await agent.PostAsync("/mcp", content);
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<string> ExchangeForPortalTokenAsync(string key)
    {
        using var client = _fixture.CreateClient();
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = "export-requester",
            ["password"] = key,
            ["client"] = "requestip",
            ["f"] = "json",
        });
        using var response = await client.PostAsync("/sharing/rest/generateToken", form);
        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        json.RootElement.TryGetProperty("token", out var token).Should().BeTrue(body);
        return token.GetString()!;
    }

    private async Task ApproveAndAssertAcceptedAsync(string proposalId)
    {
        using var response = await _approver.ApproveAsync(proposalId);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var proposal = (await _proposals.GetAsync(proposalId, CancellationToken.None))!;
        proposal.Status.Should().NotBe(OperationProposalStatus.Failed, proposal.ResolutionReason);
    }

    private async Task RevokeRequesterKeyAsync(string proposalId)
    {
        var requester = (await _proposals.GetAsync(proposalId, CancellationToken.None))!.RequestedBy!;
        using var scope = _fixture.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IAdminApiKeyStore>().RevokeAsync(Guid.Parse(requester[^36..]), CancellationToken.None))
            .Should().NotBeNull();
    }

    private async Task<Guid> RestrictAgentsAsync(IServiceProvider services, string restriction)
    {
        var layer = _fixture.GetCurrentV2GraphSnapshot().Index.ResourcesByStorageLayerId[WebAppFixture.TestLayerId].Metadata.Name;
        var policyId = Guid.NewGuid();
        if (restriction == "rows")
        {
            await services.GetRequiredService<IRlsPolicyStore>().CreatePolicyAsync(new RlsPolicy
            {
                PolicyId = policyId,
                Role = ApiKeyRole.For(ReaderAgent),
                Service = "*",
                Layer = layer,
                Attribute = ExportIdentityField,
                ClaimType = "export-test-missing-claim",
            });
        }
        else
        {
            await services.GetRequiredService<IFieldMaskPolicyStore>().CreatePolicyAsync(new FieldMaskPolicy
            {
                PolicyId = policyId,
                Role = ApiKeyRole.For(ReaderAgent),
                Service = "*",
                Layer = layer,
                Attribute = ExportIdentityField,
            });
        }

        return policyId;
    }

    private static Task<bool> RemoveRestrictionAsync(IServiceProvider services, (string Restriction, Guid PolicyId) policy)
        => policy.Restriction == "rows"
            ? services.GetRequiredService<IRlsPolicyStore>().DeletePolicyAsync(policy.PolicyId)
            : services.GetRequiredService<IFieldMaskPolicyStore>().DeletePolicyAsync(policy.PolicyId);

    private static async Task<HttpStatusCode> StatusOfAsync(HttpClient client, string route)
    {
        using var response = await client.GetAsync(route);
        return response.StatusCode;
    }

    private async Task<string> ParquetRouteAsync(string exportId)
    {
        var export = (await FindExportAsync(exportId))!.Value;
        return $"/api/v1/exports/{exportId}/{export.GetProperty("currentVersion").GetString()}/{exportId}.parquet";
    }

    private async Task<JsonElement?> FindExportAsync(string exportId)
    {
        using var admin = ApiKeyClient(WebAppFixture.SharedAdminPassword);
        using var response = await admin.GetAsync($"/api/v1/admin/exports/{exportId}");
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("data").Clone();
    }

    private async Task<string?> WaitForExportAsync(string exportId)
    {
        var deadline = DateTimeOffset.UtcNow + ExportTimeout;
        string? status = null;
        JsonElement? export = null;
        while (DateTimeOffset.UtcNow < deadline && status is not (ExportResponse.Ready or ExportResponse.Failed))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250));
            export = await FindExportAsync(exportId);
            status = export?.GetProperty("status").GetString();
        }

        return status == ExportResponse.Failed ? export.ToString() : status;
    }
}

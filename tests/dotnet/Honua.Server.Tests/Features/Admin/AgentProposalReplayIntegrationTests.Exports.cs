// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Identity.Domain;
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
using Microsoft.AspNetCore.Http;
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

    [IntegrationTest]
    [Protocol(TestProtocols.Admin, TestProtocols.Mcp)]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_admin_exports_create")]
    public async Task Export_RequesterThatMayNotExportTheLayer_IsRefusedBeforeAPersonIsAsked()
    {
        using var agent = ApiKeyClient(await CreateKeyAsync(ReaderAgent));
        var plan = (await _proposals.GetAsync(
            await SubmitMcpAsync(agent, "honua_admin_exports_create", ExportArguments(NewExportId())), CancellationToken.None))!.Plan;

        (await FilingRefusalAsync(plan, ["agent", $"read:{WebAppFixture.TestServiceId}/{WebAppFixture.TestLayerId + 1000}"]))
            .Should().Be(ExportProposalAuthorization.RequesterRefused);
        (await FilingRefusalAsync(plan, ReaderAgent)).Should().BeNull();
        var missingLayer = plan! with
        {
            ExecutionPayload = plan.ExecutionPayload!.Replace(WebAppFixture.TestServiceId, "no-such-service", StringComparison.Ordinal),
        };
        (await FilingRefusalAsync(missingLayer, ReaderAgent)).Should().Be(ExportProposalAuthorization.RequesterRefused, "a hidden Layer looks missing");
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
        proposal.Status.Should().NotBe(OperationProposalStatus.Succeeded, "the approver may export the Layer, but the requester no longer may");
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

    // The export job runs without a caller, so a row rule on the Layer leaves it no rows to write.
    [IntegrationTest]
    [Protocol(TestProtocols.Admin, TestProtocols.Mcp)]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/exports")]
    public async Task Export_LayerWithARowRule_FailsWithoutWritingFiles()
    {
        var exportId = NewExportId();
        using var agent = ApiKeyClient(await CreateKeyAsync(ReaderAgent));
        await using var scope = _fixture.Services.CreateAsyncScope();
        var policyId = await RestrictAgentsAsync(scope.ServiceProvider, "rows");
        try
        {
            await ApproveAndAssertAcceptedAsync(await SubmitMcpAsync(agent, "honua_admin_exports_create", ExportArguments(exportId)));

            (await WaitForExportAsync(exportId)).Should().Contain("at least one feature");
            var export = (await FindExportAsync(exportId))!.Value;
            (export.TryGetProperty("currentVersion", out var version) ? version.GetString() : null).Should().BeNull();
        }
        finally
        {
            await RemoveRestrictionAsync(scope.ServiceProvider, ("rows", policyId));
        }
    }

    private static string[] ReaderAgent => ["agent", "admin:read", "admin:write", "read:*"];

    private static string NewExportId() => $"agent-{Guid.NewGuid():N}"[..24];

    private static object ExportArguments(string exportId) => new
    {
        source = new { kind = "layer", serviceId = WebAppFixture.TestServiceId, layerId = WebAppFixture.TestLayerId },
        exportId,
        identityField = ExportIdentityField,
        minZoom = 0,
        maxZoom = 1,
    };

    private static async Task<string> CallMcpAsync(HttpClient agent, object arguments)
    {
        var request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = "honua_admin_exports_create", arguments },
        });
        using var content = new StringContent(request, Encoding.UTF8, "application/json");
        using var response = await agent.PostAsync("/mcp", content);
        return await response.Content.ReadAsStringAsync();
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

    private async Task<string?> FilingRefusalAsync(OperationProposalPlan? plan, IReadOnlyList<string> permissions)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var issued = await scope.ServiceProvider.GetRequiredService<IAdminApiKeyStore>().CreateAsync(
            $"agent-filing-{Guid.NewGuid():N}", permissions, DateTimeOffset.UtcNow.AddHours(1), "test", CancellationToken.None);
        var context = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = ApiKeyAuthenticationHandler.CreatePrincipal(issued.Record)!,
        };
        var request = new OperationGatewayRequest
        {
            Kind = OperationClass.AdminConfigChange,
            OperationId = "admin.exports.create",
            Plan = plan,
            RequestedBy = CanonicalSecurityActor.Resolve(context.User)!.ActorId,
        };
        return await ExportProposalAuthorization.RefusalAsync(request, context, CancellationToken.None);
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

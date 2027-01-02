// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Features.Admin.Services;
using Honua.Server.Features.Admin.TileOperations;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class AgentProposalReplayIntegrationTests
{
    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/exports")]
    public async Task Export_RequesterThatLostAccessToTheLayerBeforeTheJobRuns_Fails()
    {
        var exportId = NewExportId();
        await using var scope = _fixture.Services.CreateAsyncScope();
        var key = await scope.ServiceProvider.GetRequiredService<IAdminApiKeyStore>().CreateAsync(
            exportId, ReaderAgent, DateTimeOffset.UtcNow.AddHours(1), "test", CancellationToken.None);
        _layerAccess.IsRefused = static _ => true;

        await _fixture.Services.GetRequiredService<ITileCacheJobService>().SubmitAsync(
            new TileOperationSubmission(LayerExport(exportId), exportId)
            {
                Requester = JobSecurityContextCapture.Capture(ApiKeyAuthenticationHandler.CreatePrincipal(key.Record)!, new RbacOptions())
            });

        (await WaitForExportAsync(exportId)).Should().Contain(ExportRequester.AccessLost);
    }

    private static TileOperationStartRequest LayerExport(string exportId) => new()
    {
        Operation = TileCacheExecutionSpecBuilder.ExportOperation,
        ExportId = exportId,
        ServiceId = WebAppFixture.TestServiceId,
        LayerId = WebAppFixture.TestLayerId,
        TileMatrixSetId = "WebMercatorQuad",
        MinZoom = 0,
        MaxZoom = 1,
    };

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
}

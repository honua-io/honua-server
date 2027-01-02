// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Operations;
using Honua.Server.Features.Styling;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class AgentProposalReplayIntegrationTests
{
    private const string StyleSetTool = "honua_admin_layer_style_set";
    private const string SldImportTool = "honua_admin_layer_style_import_sld";

    [IntegrationTheory]
    [InlineData(StyleSetTool, "full-admin-agent-key")]
    [InlineData(StyleSetTool, "operator-bearer-mcp")]
    [InlineData(StyleSetTool, "oidc-admin-mcp")]
    [InlineData(SldImportTool, "full-admin-agent-key")]
    [InlineData(SldImportTool, "oidc-admin-mcp")]
    [Protocol(TestProtocols.Admin, TestProtocols.Mcp)]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/style")]
    [Endpoint("POST /api/v1/admin/metadata/layers/{storageLayerId}/style/import-sld")]
    public async Task LayerStyle_AgentProposalApprovedByPerson_ChangesTheStyle(string tool, string caller)
    {
        var color = NewColor();
        using var agent = caller == "full-admin-agent-key" ? ApiKeyClient(await CreateKeyAsync(FullAdminAgent)) : await CreateCallerAsync(caller);

        var proposalId = await SubmitMcpAsync(agent, tool, StyleArguments(tool, color));
        (await ReadStyleAsync()).Should().NotContain(color, "an agent's change waits for a person");
        await ApproveAndAssertSucceededAsync(proposalId);

        (await ReadStyleAsync()).Should().Contain(color, "the approved change was made");
        await AssertReplayedWithServerMintedCredentialAsync(proposalId);
    }

    [IntegrationTheory]
    [InlineData(StyleSetTool, "the Layer is closed to the requester")]
    [InlineData(SldImportTool, "the Layer is closed to the requester")]
    [InlineData(StyleSetTool, "the Layer does not exist")]
    [Protocol(TestProtocols.Admin, TestProtocols.Mcp)]
    [Operation(Operations.Update)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/style")]
    public async Task LayerStyle_RequesterThatMayNotAdministerTheLayer_IsRefusedBeforeAPersonIsAsked(string tool, string reason)
    {
        var color = NewColor();
        var layerIsMissing = reason == "the Layer does not exist";
        using var agent = ApiKeyClient(await CreateKeyAsync(FullAdminAgent));
        _layerAccess.IsRefused = _ => !layerIsMissing;
        var layerId = layerIsMissing ? WebAppFixture.TestLayerId + 1000 : WebAppFixture.TestLayerId;

        var answer = await CallMcpAsync(agent, tool, StyleArguments(tool, color, layerId));

        answer.Should().Contain("may not change its style", reason);
        (await _proposals.ListActiveAsync()).Should().NotContain(
            proposal => proposal.Plan!.ExecutionPayload!.Contains(color, StringComparison.Ordinal), "nobody is asked to approve it");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin, TestProtocols.Mcp)]
    [Operation(Operations.Update)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/style")]
    public async Task LayerStyle_RequesterWithATokenExchangedForAKey_IsRefusedBeforeAPersonIsAsked()
    {
        var token = await ExchangeForPortalTokenAsync(await CreateKeyAsync(["admin:*"]));
        using var agent = _fixture.CreateClient(
            client => client.DefaultRequestHeaders.Add(PortalTokenAuthenticationHandler.GeoServicesAuthorizationHeader, $"Bearer {token}"));

        var answer = await CallMcpAsync(agent, StyleSetTool, StyleArguments(StyleSetTool, NewColor()));

        answer.Should().Contain(ApprovedOperationRequester.ExchangedTokenRefused);
    }

    [IntegrationTheory]
    [InlineData(StyleSetTool)]
    [InlineData(SldImportTool)]
    [Protocol(TestProtocols.Admin, TestProtocols.Mcp)]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/style")]
    public async Task LayerStyle_RequesterKeyRevokedBeforeApproval_IsNotChanged(string tool)
    {
        var color = NewColor();
        using var agent = ApiKeyClient(await CreateKeyAsync(FullAdminAgent));
        var proposalId = await SubmitMcpAsync(agent, tool, StyleArguments(tool, color));

        await RevokeRequesterKeyAsync(proposalId);
        using var response = await _approver.ApproveAsync(proposalId);

        (await _proposals.GetAsync(proposalId, CancellationToken.None))!.Status.Should().NotBe(
            OperationProposalStatus.Succeeded, "the approver may change the style, but the requester no longer may");
        (await ReadStyleAsync()).Should().NotContain(color);
    }

    private static string[] FullAdminAgent => ["agent", "admin"];

    private static string NewColor() => $"#{Guid.NewGuid():N}"[..7];

    [IntegrationTheory]
    [InlineData(StyleSetTool)]
    [InlineData(SldImportTool)]
    [Protocol(TestProtocols.Admin, TestProtocols.Mcp)]
    [Operation(Operations.Update)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/style")]
    public async Task LayerStyle_KeyThatMayNotChangeAdministrationSettings_IsRefusedBeforeAPersonIsAsked(string tool)
    {
        var color = NewColor();
        using var agent = ApiKeyClient(await CreateKeyAsync(["agent", "ops:propose", "read:*"]));

        (await CallMcpAsync(agent, tool, StyleArguments(tool, color))).Should().Contain("Caller is not authorized to invoke admin operations.");
        (await _proposals.ListActiveAsync()).Should().NotContain(
            proposal => proposal.Plan!.ExecutionPayload!.Contains(color, StringComparison.Ordinal), "nobody is asked to approve it");
    }

    private static object StyleArguments(string tool, string color, int layerId = WebAppFixture.TestLayerId)
        => tool == StyleSetTool
            ? new
            {
                storageLayerId = layerId,
                mapLibreStyle = new
                {
                    version = 8,
                    layers = new object[]
                    {
                        new Dictionary<string, object>
                        {
                            ["id"] = "points",
                            ["type"] = "circle",
                            ["source"] = $"layer-{layerId}",
                            ["source-layer"] = StyleDefaults.SourceLayerName,
                            ["paint"] = new Dictionary<string, object> { ["circle-color"] = color },
                        },
                    },
                },
                changeSummary = "Recolored",
            }
            : new { storageLayerId = layerId, body = PointSld(color) };

    private static string PointSld(string color) => $"""
        <StyledLayerDescriptor version="1.0.0" xmlns="http://www.opengis.net/sld">
          <NamedLayer>
            <Name>points</Name>
            <UserStyle>
              <FeatureTypeStyle>
                <Rule>
                  <PointSymbolizer>
                    <Graphic>
                      <Mark><WellKnownName>circle</WellKnownName><Fill><CssParameter name="fill">{color}</CssParameter></Fill></Mark>
                      <Size>8</Size>
                    </Graphic>
                  </PointSymbolizer>
                </Rule>
              </FeatureTypeStyle>
            </UserStyle>
          </NamedLayer>
        </StyledLayerDescriptor>
        """;

    private async Task<string> ReadStyleAsync()
    {
        using var admin = ApiKeyClient(WebAppFixture.SharedAdminPassword);
        using var response = await admin.GetAsync($"/api/v1/admin/metadata/layers/{WebAppFixture.TestLayerId}/style");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }
}

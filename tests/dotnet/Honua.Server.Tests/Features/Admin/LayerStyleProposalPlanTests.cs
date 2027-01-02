// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Features.Admin;

public sealed class LayerStyleProposalPlanTests
{
    private const string ApprovedStyle = """{"version":8,"layers":[]}""";
    private const string ApprovedSld = "<StyledLayerDescriptor/>";

    [UnitTheory]
    [InlineData("""{"version":8,"layers":[{}]}""", "Recolored")]
    [InlineData("""{"version":8,"layers":[]}""", "Another summary")]
    [InlineData(null, "Recolored")]
    public void MatchesStylePlan_StyleThatWasNotApproved_IsRefused(string? style, string changeSummary)
        => MatchesRecoloredPlan(style, changeSummary).Should().BeFalse();

    [UnitTest]
    public void MatchesStylePlan_ApprovedStyleInAnotherLayout_IsAccepted()
        => MatchesRecoloredPlan("""{ "layers": [], "version": 8 }""", "Recolored").Should().BeTrue();

    [UnitTest]
    public void MatchesStylePlan_DrawingInfoThatWasNotApproved_IsRefused()
        => LayerStyleProposalAuthorization.MatchesStylePlan(
            Invocation(new LayerStyleUpdateRequest { MapLibreStyle = ReadJson(ApprovedStyle), DrawingInfo = ReadJson("{}") }),
            Plan(new() { ["mapLibreStyle"] = ApprovedStyle })).Should().BeFalse();

    [UnitTheory]
    [InlineData("<Another/>")]
    [InlineData(null)]
    public void MatchesSldPlan_DocumentThatWasNotApproved_IsRefused(string? received)
        => MatchesApprovedSld(received).Should().BeFalse();

    [UnitTest]
    public void MatchesSldPlan_ApprovedDocument_IsAccepted()
        => MatchesApprovedSld(ApprovedSld).Should().BeTrue();

    private static bool MatchesRecoloredPlan(string? style, string changeSummary)
        => LayerStyleProposalAuthorization.MatchesStylePlan(
            Invocation(new LayerStyleUpdateRequest { MapLibreStyle = ReadJson(style), ChangeSummary = changeSummary }),
            Plan(new()
            {
                ["storageLayerId"] = "1",
                ["mapLibreStyle"] = ApprovedStyle,
                ["drawingInfo"] = "null",
                ["changeSummary"] = "Recolored",
            }));

    private static bool MatchesApprovedSld(string? received)
        => LayerStyleProposalAuthorization.MatchesSldPlan(
            Invocation(new SldImportBody(received)), Plan(new() { ["body"] = $"\uFEFF{ApprovedSld}" }));

    private static JsonElement? ReadJson(string? json) => json is null ? null : JsonSerializer.Deserialize<JsonElement>(json);

    private static EndpointFilterInvocationContext Invocation(object argument)
        => EndpointFilterInvocationContext.Create(new DefaultHttpContext(), argument);

    private static OperationProposalPlan Plan(Dictionary<string, string?> parameters) => new()
    {
        Summary = "style",
        ExecutionPayload = JsonSerializer.Serialize(
            new AdminApiOperationApprovalPayload { OperationId = LayerStyleProposalAuthorization.SetOperationId, Parameters = parameters },
            AdminApiOperationApprovalJsonContext.Default.AdminApiOperationApprovalPayload),
    };
}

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
    [InlineData("""{ "layers": [], "version": 8 }""", "Recolored", true)]
    [InlineData("""{"version":8,"layers":[{}]}""", "Recolored", false)]
    [InlineData("""{"version":8,"layers":[]}""", "Another summary", false)]
    [InlineData(null, "Recolored", false)]
    public void MatchesStylePlan_ReceivedStyle_MustBeTheApprovedOne(string? style, string changeSummary, bool matches)
    {
        var received = new LayerStyleUpdateRequest { MapLibreStyle = ReadJson(style), ChangeSummary = changeSummary };

        LayerStyleProposalAuthorization.MatchesStylePlan(Invocation(received), Plan(new()
        {
            ["storageLayerId"] = "1",
            ["mapLibreStyle"] = ApprovedStyle,
            ["drawingInfo"] = "null",
            ["changeSummary"] = "Recolored",
        })).Should().Be(matches);
    }

    [UnitTest]
    public void MatchesStylePlan_DrawingInfoThatWasNotApproved_IsRefused()
        => LayerStyleProposalAuthorization.MatchesStylePlan(
            Invocation(new LayerStyleUpdateRequest { MapLibreStyle = ReadJson(ApprovedStyle), DrawingInfo = ReadJson("{}") }),
            Plan(new() { ["mapLibreStyle"] = ApprovedStyle })).Should().BeFalse();

    [UnitTheory]
    [InlineData(ApprovedSld, true)]
    [InlineData("<Another/>", false)]
    [InlineData(null, false)]
    public void MatchesSldPlan_ReceivedDocument_MustBeTheApprovedOne(string? received, bool matches)
        => LayerStyleProposalAuthorization.MatchesSldPlan(
            Invocation(new SldImportBody(received)), Plan(new() { ["body"] = $"\uFEFF{ApprovedSld}" })).Should().Be(matches);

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

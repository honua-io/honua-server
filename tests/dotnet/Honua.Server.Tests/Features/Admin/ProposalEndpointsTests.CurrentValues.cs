// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class ProposalEndpointsTests
{
    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/proposals/{id}")]
    [Endpoint("GET /api/v1/admin/proposals/{id}/approval-review")]
    public async Task OpenApprovalReview_BrowserSession_ShowsCurrentValuesBesideNewOnes()
    {
        var payload = new AdminApiOperationApprovalPayload
        {
            OperationId = "admin.layer.display.set",
            Parameters = new Dictionary<string, string?>(StringComparer.Ordinal) { ["storageLayerId"] = "0", ["minScale"] = "12345" },
        };
        var proposal = await SeedProposalAsync(
            executionPayload: JsonSerializer.Serialize(payload, AdminApiOperationApprovalJsonContext.Default.AdminApiOperationApprovalPayload),
            operationId: payload.OperationId);
        using var human = await SignInAsync();
        human.Client.DefaultRequestHeaders.Add(LocalPortFilter.Header, "5000");

        using var detail = JsonDocument.Parse(await human.Client.GetStringAsync($"/api/v1/admin/proposals/{proposal.ProposalId}"));
        using var review = JsonDocument.Parse(
            await human.Client.GetStringAsync($"/api/v1/admin/proposals/{proposal.ProposalId}/approval-review"));

        AssertCurrentMinScaleIsShown(detail.RootElement);
        AssertCurrentMinScaleIsShown(review.RootElement.GetProperty("proposal"));
    }

    private static void AssertCurrentMinScaleIsShown(JsonElement proposal)
    {
        var diff = proposal.GetProperty("diff").EnumerateArray().Select(static line => line.GetString()!).ToArray();
        diff.Should().NotContain(AdminOperationChangeComparison.UnavailableHeader);
        diff.Should().ContainSingle(line => line.StartsWith("\"minScale\": current ", StringComparison.Ordinal))
            .Which.Should().EndWith("-> new 12345");
    }

    // The in-memory host has no port of its own, and the review reads current values only from a host that listens on one.
    private sealed class LocalPortFilter : IStartupFilter
    {
        internal const string Header = "X-Test-Local-Port";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => application =>
        {
            application.Use((HttpContext context, RequestDelegate continueRequest) =>
            {
                if (int.TryParse(context.Request.Headers[Header], out var port))
                {
                    context.Connection.LocalPort = port;
                }

                return continueRequest(context);
            });
            next(application);
        };
    }
}

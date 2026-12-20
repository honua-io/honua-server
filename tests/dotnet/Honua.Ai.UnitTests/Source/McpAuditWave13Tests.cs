// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Domain;
using Honua.Geoprocessing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class McpAuditWave13Tests
{
    [UnitTest]
    [Operation(Operations.Query)]
    public async Task SearchStacCatalogTool_MalformedItemFields_HandlesWithoutCrashing()
    {
        const string stacJson = """
            {
              "features": [
                {
                  "id": 12345,
                  "collection": { "nested": true },
                  "bbox": [0, null, 1, 1],
                  "properties": { "datetime": "2026-01-01T00:00:00Z", "eo:cloud_cover": null },
                  "links": [
                    { "rel": 42, "href": "https://stac.example.test/bad" },
                    { "rel": "self", "href": "https://stac.example.test/items/1" }
                  ],
                  "assets": {}
                }
              ]
            }
            """;
        var tool = CreateStacTool(stacJson);
        var context = McpTestFactory.AuthenticatedHttpContext();
        using var args = JsonDocument.Parse("""{"bbox":[-1,-1,1,1],"datetime":"2026-01-01T00:00:00Z/2026-01-02T00:00:00Z"}""");

        var result = await tool.InvokeAsync(context, args.RootElement.Clone(), CancellationToken.None);

        result.IsError.Should().BeFalse();
        var item = result.StructuredContent!.Value.GetProperty("items")[0];
        item.GetProperty("id").GetString().Should().BeEmpty();
        item.TryGetProperty("collection", out _).Should().BeFalse();
        item.TryGetProperty("cloudCover", out _).Should().BeFalse();
        item.TryGetProperty("bbox", out _).Should().BeFalse();
        item.GetProperty("selfHref").GetString().Should().Be("https://stac.example.test/items/1");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void ToDomainPlan_UndefinedNumericEnums_ThrowsValidationException()
    {
        var badOutput = new McpPlanInput { PlanId = "p1", IntentId = "i1", Outputs = ["999"] };
        var badStep = new McpPlanInput
        {
            PlanId = "p1",
            IntentId = "i1",
            Steps = [new McpPlanStepInput { StepId = "s1", Kind = "999" }]
        };

        var actOutput = () => McpToolHelpers.ToDomainPlan(badOutput);
        var actStep = () => McpToolHelpers.ToDomainPlan(badStep);

        actOutput.Should().Throw<GeoprocessingValidationException>();
        actStep.Should().Throw<GeoprocessingValidationException>();
    }

    [UnitTest]
    [Operation(Operations.JobResults)]
    public void JobResultFeatureSummary_OutOfRangeJoinCount_DoesNotThrowFormatException()
    {
        const string geoJson = """
            {
              "type": "FeatureCollection",
              "processId": "analytics.spatial-join",
              "features": [
                { "type": "Feature", "geometry": null, "properties": { "JOIN_COUNT": 1e500 } }
              ]
            }
            """;
        var artifact = new McpArtifactRef
        {
            ArtifactId = "a1",
            Kind = "FeatureLayer",
            Label = "join",
            Uri = JobResultFeatureSummary.GeoJsonDataUriPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(geoJson))
        };
        var request = new JobResultFeatureSummary.PreviewRequest(
            new JobResultFeatureSummary.RowWindow(0, 10),
            JobResultFeatureSummary.ResponsePreviewBytes,
            JobResultFeatureSummary.MaxEncodedPreviewLength);

        var act = () => JobResultFeatureSummary.AttachSummary(artifact, request, CancellationToken.None);

        act.Should().NotThrow();
        artifact.FeatureSummary.Should().NotBeNull();
        artifact.FeatureSummary!.MatchedFeatureCount.Should().Be(0);
    }

    private static SearchStacCatalogTool CreateStacTool(string responseJson)
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.EnsureCallerAuthorizedAsync(
            Arg.Any<ClaimsPrincipal>(), OperatorResourceType.Process, OperatorOperation.Read, Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var options = Substitute.For<IOptionsMonitor<GpuPacksOptions>>();
        options.CurrentValue.Returns(new GpuPacksOptions
        {
            Enabled = true,
            AllowedStacHosts = ["stac.example.test"]
        });
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(SearchStacCatalogTool.HttpClientName)
            .Returns(_ => new HttpClient(new StaticJsonHandler(responseJson)));
        return new SearchStacCatalogTool(jobService, options, factory, NullLogger<SearchStacCatalogTool>.Instance);
    }

    private sealed class StaticJsonHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
    }
}

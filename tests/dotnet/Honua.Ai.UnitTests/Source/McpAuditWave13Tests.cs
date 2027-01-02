// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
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

    [UnitTheory]
    [InlineData("not-a-date")]
    [InlineData("../..")]
    [InlineData("2026-01-01")]
    [InlineData("2026-01-02T00:00:00Z/2026-01-01T00:00:00Z")]
    [InlineData("2026-01-01T00:00:00Z/2026-01-02T00:00:00Z/2026-01-03T00:00:00Z")]
    public async Task SearchStacCatalogTool_InvalidDatetime_RejectsBeforeSendingHttpRequest(string datetime)
    {
        var calls = 0;
        var tool = CreateStacTool(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        });
        var context = McpTestFactory.AuthenticatedHttpContext();
        using var args = JsonDocument.Parse(JsonSerializer.Serialize(new { bbox = new[] { -1, -1, 1, 1 }, datetime }));

        var act = () => tool.InvokeAsync(context, args.RootElement.Clone(), CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingValidationException>();
        calls.Should().Be(0);
    }

    [UnitTheory]
    [InlineData("2026-01-01T00:00:00Z")]
    [InlineData("2026-01-01T00:00:00Z/..")]
    [InlineData("../2026-01-01T00:00:00Z")]
    public async Task SearchStacCatalogTool_ValidDatetimeForms_Succeed(string datetime)
    {
        var tool = CreateStacTool("""{"features":[]}""");
        var context = McpTestFactory.AuthenticatedHttpContext();
        using var args = JsonDocument.Parse(JsonSerializer.Serialize(new { bbox = new[] { -1, -1, 1, 1 }, datetime }));

        var result = await tool.InvokeAsync(context, args.RootElement.Clone(), CancellationToken.None);

        result.IsError.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("http503", "Service Unavailable")]
    [InlineData("timeout", "timed out")]
    [InlineData("network", "NameResolutionError")]
    public async Task SearchStacCatalogTool_TransientFailure_NamesHostReasonAndIsRetryable(
        string mode, string expectedReason)
    {
        var tool = CreateStacTool(_ => mode switch
        {
            "http503" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { ReasonPhrase = "Service Unavailable" },
            "timeout" => throw new TaskCanceledException("timeout"),
            _ => throw new HttpRequestException(HttpRequestError.NameResolutionError, "dns failed")
        });
        var context = McpTestFactory.AuthenticatedHttpContext();
        using var args = JsonDocument.Parse("""{"bbox":[-1,-1,1,1],"datetime":"2026-01-01T00:00:00Z"}""");

        var ex = await Assert.ThrowsAsync<StacCatalogRequestException>(() =>
            tool.InvokeAsync(context, args.RootElement.Clone(), CancellationToken.None));

        ex.Message.Should().Contain("stac.example.test").And.Contain(expectedReason);
        var mapped = McpErrorMapper.Map(ex);
        mapped.Data!.Code.Should().Be(McpErrorMapper.Codes.Unavailable);
        mapped.Data.Retryable.Should().BeTrue();
        mapped.Message.Should().Contain("stac.example.test").And.Contain(expectedReason);
    }

    [UnitTheory]
    [InlineData("http404", "Not Found")]
    [InlineData("badjson", "invalid JSON")]
    public async Task SearchStacCatalogTool_PermanentFailure_NamesHostReasonAndIsNotRetryable(
        string mode, string expectedReason)
    {
        var tool = CreateStacTool(_ => mode switch
        {
            "http404" => new HttpResponseMessage(HttpStatusCode.NotFound) { ReasonPhrase = "Not Found" },
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{bad", Encoding.UTF8, "application/json") }
        });
        var context = McpTestFactory.AuthenticatedHttpContext();
        using var args = JsonDocument.Parse("""{"bbox":[-1,-1,1,1],"datetime":"2026-01-01T00:00:00Z"}""");

        var ex = await Assert.ThrowsAsync<StacCatalogRequestException>(() =>
            tool.InvokeAsync(context, args.RootElement.Clone(), CancellationToken.None));

        ex.Message.Should().Contain("stac.example.test").And.Contain(expectedReason);
        var mapped = McpErrorMapper.Map(ex);
        mapped.Data!.Code.Should().Be(McpErrorMapper.Codes.Unavailable);
        mapped.Data.Retryable.Should().BeFalse();
        mapped.Message.Should().Contain("stac.example.test").And.Contain(expectedReason);
    }

    [UnitTheory]
    [InlineData("""{"bbox":[-1,-1,1,1],"datetime":"2026-01-01T00:00:00Z","limit":0}""")]
    [InlineData("""{"bbox":[-1,-1,1,1],"datetime":"2026-01-01T00:00:00Z","limit":21}""")]
    [InlineData("""{"bbox":[-1,-1,1,1],"datetime":"2026-01-01T00:00:00Z","collections":["c1","c2","c3","c4","c5","c6","c7","c8","c9","c10","c11"]}""")]
    public async Task SearchStacCatalogTool_OutOfRangeLimitOrCollections_ThrowsValidationException(string argumentsJson)
    {
        var calls = 0;
        var tool = CreateStacTool(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"features":[]}""", Encoding.UTF8, "application/json")
            };
        });
        var context = McpTestFactory.AuthenticatedHttpContext();
        using var args = JsonDocument.Parse(argumentsJson);

        var act = () => tool.InvokeAsync(context, args.RootElement.Clone(), CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingValidationException>();
        calls.Should().Be(0);
    }

    [UnitTest]
    public async Task SearchStacCatalogTool_StalledResponseBody_TimesOutAsTransientError()
    {
        var tool = CreateStacTool(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StalledHttpContent()
        });
        var context = McpTestFactory.AuthenticatedHttpContext();
        using var args = JsonDocument.Parse("""{"bbox":[-1,-1,1,1],"datetime":"2026-01-01T00:00:00Z"}""");

        var ex = await Assert.ThrowsAsync<StacCatalogRequestException>(() =>
            tool.InvokeAsync(context, args.RootElement.Clone(), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(17)));

        ex.Retryable.Should().BeTrue();
        ex.Message.Should().Contain("timed out");
    }

    private sealed class StalledHttpContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.CompletedTask;

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
            => Task.FromResult<Stream>(new StalledReadStream());

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class StalledReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    private static SearchStacCatalogTool CreateStacTool(string responseJson)
        => CreateStacTool(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
        });

    private static SearchStacCatalogTool CreateStacTool(Func<HttpRequestMessage, HttpResponseMessage> handler)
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
            .Returns(_ => new HttpClient(new DelegateJsonHandler(handler)));
        return new SearchStacCatalogTool(jobService, options, factory, NullLogger<SearchStacCatalogTool>.Instance);
    }

    private sealed class DelegateJsonHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Honua.Geoprocessing;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Resources;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class McpPaginationTests
{
    [UnitTest]
    public void DefaultSurfaceLimits_AreBounded()
    {
        McpPagination.DefaultListPageSize.Should().Be(12);
        McpPagination.DefaultMaxResourceReadChars.Should().Be(64_000);
        McpPagination.MaxResourceReadChars.Should().Be(1_000_000);
    }

    [UnitTest]
    public void Page_WhenMoreRemain_ReturnsFirstPageAndOpaqueNextCursor()
    {
        var items = Enumerable.Range(0, 10).ToList();

        var page = McpPagination.Page(items, cursor: null, pageSize: 4, out var nextCursor);

        page.Should().Equal(0, 1, 2, 3);
        nextCursor.Should().NotBeNullOrWhiteSpace();
        // Cursors are opaque tokens, not the raw offset.
        nextCursor.Should().NotBe("4");
    }

    [UnitTest]
    public void Page_SecondCall_ResumesFromCursor()
    {
        var items = Enumerable.Range(0, 10).ToList();

        var first = McpPagination.Page(items, cursor: null, pageSize: 4, out var firstCursor);
        var second = McpPagination.Page(items, firstCursor, pageSize: 4, out var secondCursor);
        var third = McpPagination.Page(items, secondCursor, pageSize: 4, out var thirdCursor);

        first.Should().Equal(0, 1, 2, 3);
        second.Should().Equal(4, 5, 6, 7);
        third.Should().Equal(8, 9);
        // The final page omits the cursor.
        thirdCursor.Should().BeNull();
    }

    [UnitTest]
    public void Page_WhenAllFitInOnePage_OmitsNextCursor()
    {
        var items = Enumerable.Range(0, 3).ToList();

        var page = McpPagination.Page(items, cursor: null, pageSize: 50, out var nextCursor);

        page.Should().Equal(0, 1, 2);
        nextCursor.Should().BeNull();
    }

    [UnitTest]
    public void Page_WithMalformedCursor_ThrowsValidation()
    {
        var items = Enumerable.Range(0, 10).ToList();

        var act = () => McpPagination.Page(items, cursor: "not-a-real-cursor", pageSize: 4, out _);

        act.Should().Throw<GeoprocessingValidationException>();
    }

    [UnitTest]
    public void Page_WithMaxPageSizeAndPositiveOffset_DoesNotOverflowOrAllocateHugeList()
    {
        var items = Enumerable.Range(0, 3).ToList();
        var cursor = Convert.ToBase64String(Encoding.UTF8.GetBytes("l1:1")).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        var page = McpPagination.Page(items, cursor, int.MaxValue, out var nextCursor);

        page.Should().Equal(1, 2);
        nextCursor.Should().BeNull();
    }

    [UnitTest]
    public async Task ToolsList_DefaultWorkflowViewWithValidOffsetCursor_DoesNotOverflow()
    {
        var surface = new McpDataAccessSurface(
            tools: [new StubTool("honua_list_layers"), new StubTool("honua_describe_layer"), new StubTool("honua_query_features")],
            resources: [],
            logger: NullLogger<McpDataAccessSurface>.Instance);
        var cursor = Convert.ToBase64String(Encoding.UTF8.GetBytes("l1:1")).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        var response = await DispatchAsync(
            surface,
            "{\"jsonrpc\":\"2.0\",\"id\":\"t1\",\"method\":\"tools/list\",\"params\":{\"cursor\":\"" + cursor + "\"}}",
            McpTestFactory.AuthenticatedHttpContext());

        response.Should().NotBeNull();
        response!.Error.Should().BeNull();
    }

    [UnitTest]
    public void WorkflowViewAndRequestKey_WithLoneSurrogateString_FailCleanly()
    {
        using var doc = JsonDocument.Parse("{\"view\":\"\\uD800\"}");
        Honua.Ai.Protocols.Mcp.Views.McpWorkflowViewNegotiation
            .TryReadRequestedView(doc.RootElement, out var view, out var error)
            .Should().BeFalse();
        view.Should().BeNull();
        error.Should().NotBeNullOrWhiteSpace();

        McpSessionManager.TryRequestKey(doc.RootElement.GetProperty("view"), out var key).Should().BeFalse();
        key.Should().BeEmpty();
    }

    [UnitTest]
    public void Chunk_BinaryContentIsAtomicAndBounded()
    {
        IReadOnlyList<McpResourceContent> contents =
        [new McpResourceContent { Uri = "/temp/map.png", MimeType = "image/png", Blob = "YWJjZA==" }];
        McpPagination.Chunk(contents, null, 8, out var cursor).Should().BeSameAs(contents);
        cursor.Should().BeNull();
        var tooSmall = () => McpPagination.Chunk(contents, null, 7, out _);
        tooSmall.Should().Throw<GeoprocessingValidationException>().WithMessage("*maxChars*");
        var resume = () => McpPagination.Chunk(contents, "r1:any", 8, out _);
        resume.Should().Throw<GeoprocessingValidationException>().WithMessage("*cursor*");
    }

    [UnitTest]
    public void Chunk_WhenDocumentFitsBudget_ReturnsVerbatimWithoutCursor()
    {
        IReadOnlyList<McpResourceContent> contents =
        [
            new McpResourceContent { Uri = "honua://catalog/x", MimeType = "application/json", Text = "{\"a\":1}" }
        ];

        var page = McpPagination.Chunk(contents, cursor: null, maxChars: 1000, out var nextCursor);

        page.Should().BeSameAs(contents);
        nextCursor.Should().BeNull();
    }

    [UnitTest]
    public void Chunk_WhenDocumentExceedsBudget_SplitsAndReassembles()
    {
        var text = new string('x', 25) + new string('y', 25);
        IReadOnlyList<McpResourceContent> contents =
        [
            new McpResourceContent { Uri = "honua://jobs/j/results", MimeType = "application/json", Text = text }
        ];

        var reassembled = new StringBuilder();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = McpPagination.Chunk(contents, cursor, maxChars: 20, out cursor);
            page.Should().HaveCount(1);
            page[0].Uri.Should().Be("honua://jobs/j/results");
            (page[0].Text ?? throw new InvalidOperationException("Expected a text resource.")).Length.Should().BeLessThanOrEqualTo(20);
            reassembled.Append(page[0].Text);
            pages++;
        }
        while (cursor is not null && pages < 10);

        pages.Should().Be(3);
        reassembled.ToString().Should().Be(text);
    }

    [UnitTest]
    public void Chunk_WithMalformedCursor_ThrowsValidation()
    {
        IReadOnlyList<McpResourceContent> contents =
        [
            new McpResourceContent { Uri = "honua://catalog/x", MimeType = "application/json", Text = "abc" }
        ];

        var act = () => McpPagination.Chunk(contents, cursor: "%%bogus%%", maxChars: 1, out _);

        act.Should().Throw<GeoprocessingValidationException>();
    }

    [UnitTest]
    public async Task ToolsList_OverDispatcher_PagesWithNextCursor()
    {
        var surface = new McpDataAccessSurface(
            tools: Enumerable.Range(0, 5).Select(i => (IMcpTool)new StubTool($"honua_tool_{i}")),
            resources: [],
            logger: NullLogger<McpDataAccessSurface>.Instance,
            limits: new McpSurfaceLimits(ListPageSize: 2, MaxResourceReadChars: 1000));

        var firstNames = await ListToolPageAsync(surface, cursor: null);
        firstNames.Names.Should().Equal("honua_tool_0", "honua_tool_1");
        firstNames.NextCursor.Should().NotBeNullOrWhiteSpace();

        var secondNames = await ListToolPageAsync(surface, firstNames.NextCursor);
        secondNames.Names.Should().Equal("honua_tool_2", "honua_tool_3");

        var thirdNames = await ListToolPageAsync(surface, secondNames.NextCursor);
        thirdNames.Names.Should().Equal("honua_tool_4");
        thirdNames.NextCursor.Should().BeNull();
    }

    [UnitTest]
    public async Task ToolsList_WithInvalidCursor_ReturnsInvalidParams()
    {
        var surface = new McpDataAccessSurface(
            tools: [new StubTool("honua_tool_0")],
            resources: [],
            logger: NullLogger<McpDataAccessSurface>.Instance,
            limits: new McpSurfaceLimits(ListPageSize: 2, MaxResourceReadChars: 1000));

        var response = await DispatchAsync(
            surface,
            """{"jsonrpc":"2.0","id":"x","method":"tools/list","params":{"cursor":"garbage"}}""");

        response!.Error.Should().NotBeNull();
        response.Error!.Code.Should().Be(McpErrorMapper.JsonRpcInvalidParams);
        response.Error.Data!.Code.Should().Be(McpErrorMapper.Codes.InvalidArgument);
    }

    [UnitTest]
    public async Task ResourcesRead_OverDispatcher_ChunksLargeDocument()
    {
        var text = new string('z', 50);
        var surface = new McpDataAccessSurface(
            tools: [],
            resources: [new StubResource("honua://big/doc", text)],
            logger: NullLogger<McpDataAccessSurface>.Instance,
            limits: new McpSurfaceLimits(ListPageSize: 50, MaxResourceReadChars: 20));

        var context = McpTestFactory.AuthenticatedHttpContext();

        var first = await DispatchAsync(
            surface,
            """{"jsonrpc":"2.0","id":"r1","method":"resources/read","params":{"uri":"honua://big/doc","maxChars":20}}""",
            context);

        var firstResult = first!.Result!.Value;
        var firstChunk = firstResult.GetProperty("contents")[1].GetProperty("text").GetString();
        firstChunk!.Length.Should().Be(20);
        var nextCursor = firstResult.GetProperty("nextCursor").GetString();
        nextCursor.Should().NotBeNullOrWhiteSpace();

        var second = await DispatchAsync(
            surface,
            "{\"jsonrpc\":\"2.0\",\"id\":\"r2\",\"method\":\"resources/read\",\"params\":{\"uri\":\"honua://big/doc\",\"cursor\":\""
                + nextCursor + "\"}}",
            context);
        var secondResult = second!.Result!.Value;
        secondResult.GetProperty("contents")[1].GetProperty("text").GetString()!.Length.Should().Be(20);
    }

    [UnitTest]
    public async Task ResourcesRead_PagedDataItemsConcatenated_RebuildTheDocument()
    {
        var text = string.Concat(Enumerable.Range(0, 50).Select(static i => (char)('a' + (i % 26))));
        var surface = new McpDataAccessSurface(
            tools: [],
            resources: [new StubResource("honua://big/doc", text)],
            logger: NullLogger<McpDataAccessSurface>.Instance,
            limits: new McpSurfaceLimits(ListPageSize: 50, MaxResourceReadChars: 20));
        var context = McpTestFactory.AuthenticatedHttpContext();
        var rebuilt = new StringBuilder();
        var parameters = """{"uri":"honua://big/doc","maxChars":20}""";
        for (var page = 0; page < 10; page++)
        {
            var result = (await DispatchAsync(
                surface,
                $$"""{"jsonrpc":"2.0","id":"r{{page}}","method":"resources/read","params":{{parameters}}}""",
                context))!.Result!.Value;
            foreach (var item in result.GetProperty("contents").EnumerateArray()
                .Where(static item => item.GetProperty("uri").GetString() == "honua://big/doc"
                    && item.GetProperty("_meta").GetProperty("dataTrust").GetString() == "untrusted_external_data"))
            {
                rebuilt.Append(item.GetProperty("text").GetString());
            }

            if (!result.TryGetProperty("nextCursor", out var cursor) || cursor.ValueKind != JsonValueKind.String)
            {
                break;
            }

            parameters = $$"""{"uri":"honua://big/doc","cursor":"{{cursor.GetString()}}"}""";
        }

        rebuilt.ToString().Should().Be(text);
    }

    [UnitTest]
    public async Task ResourcesRead_WithoutCursor_ReturnsWholeDocumentWithoutNextCursor()
    {
        // MCP resources/read has no cursor; a spec-only client (MCP Inspector) must receive the
        // complete JSON document, not a 64,000-character fragment of it.
        var text = "{\"processes\":[" + string.Join(",", Enumerable.Range(0, 8000).Select(i => $"{{\"id\":{i}}}")) + "]}";
        text.Length.Should().BeGreaterThan(McpPagination.DefaultMaxResourceReadChars);
        var surface = new McpDataAccessSurface(
            tools: [],
            resources: [new StubResource("honua://catalog/processes", text)],
            logger: NullLogger<McpDataAccessSurface>.Instance);

        var response = await DispatchAsync(
            surface,
            """{"jsonrpc":"2.0","id":"r1","method":"resources/read","params":{"uri":"honua://catalog/processes"}}""",
            McpTestFactory.AuthenticatedHttpContext());

        var result = response!.Result!.Value;
        result.GetProperty("contents")[1].GetProperty("text").GetString().Should().Be(text);
        result.TryGetProperty("nextCursor", out _).Should().BeFalse();
    }

    [UnitTest]
    public async Task ResourcesRead_WithoutCursor_PagesOnlyAboveTheHardCeiling()
    {
        var text = new string('z', McpPagination.MaxResourceReadChars + 10);
        var surface = new McpDataAccessSurface(
            tools: [],
            resources: [new StubResource("honua://big/doc", text)],
            logger: NullLogger<McpDataAccessSurface>.Instance);

        var response = await DispatchAsync(
            surface,
            """{"jsonrpc":"2.0","id":"r1","method":"resources/read","params":{"uri":"honua://big/doc"}}""",
            McpTestFactory.AuthenticatedHttpContext());

        var result = response!.Result!.Value;
        result.GetProperty("contents")[1].GetProperty("text").GetString()!.Length
            .Should().Be(McpPagination.MaxResourceReadChars);
        result.GetProperty("nextCursor").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    public async Task ResourcesRead_ExplicitMaxCharsOptsUpWithinHardCeiling()
    {
        var text = new string('z', 70_000);
        var resource = new StubResource("honua://big/doc", text);
        var surface = new McpDataAccessSurface(
            tools: [],
            resources: [resource],
            logger: NullLogger<McpDataAccessSurface>.Instance);

        var bounded = await DispatchAsync(
            surface,
            """{"jsonrpc":"2.0","id":"r1","method":"resources/read","params":{"uri":"honua://big/doc","maxChars":64000}}""",
            McpTestFactory.AuthenticatedHttpContext());
        var boundedResult = bounded!.Result!.Value;
        boundedResult.GetProperty("contents")[1].GetProperty("text").GetString()!
            .Length.Should().Be(64_000);
        boundedResult.GetProperty("nextCursor").GetString().Should().NotBeNullOrWhiteSpace();

        var optedUp = await DispatchAsync(
            surface,
            """{"jsonrpc":"2.0","id":"r2","method":"resources/read","params":{"uri":"honua://big/doc","maxChars":70000}}""",
            McpTestFactory.AuthenticatedHttpContext());
        optedUp!.Result!.Value.GetProperty("contents")[1].GetProperty("text").GetString()!
            .Length.Should().Be(70_000);

        var excessive = await DispatchAsync(
            surface,
            """{"jsonrpc":"2.0","id":"r3","method":"resources/read","params":{"uri":"honua://big/doc","maxChars":1000001}}""",
            McpTestFactory.AuthenticatedHttpContext());
        excessive!.Error.Should().NotBeNull();
        excessive.Error!.Code.Should().Be(McpErrorMapper.JsonRpcInvalidParams);
        resource.ReadCount.Should().Be(2, "invalid limits must be rejected before provider I/O");
    }

    private static async Task<(string[] Names, string? NextCursor)> ListToolPageAsync(
        McpDataAccessSurface surface,
        string? cursor)
    {
        var paramsJson = cursor is null
            ? ",\"params\":{\"view\":\"full\"}"
            : ",\"params\":{\"view\":\"full\",\"cursor\":\"" + cursor + "\"}";
        var context = McpTestFactory.AuthenticatedHttpContext();
        ((ClaimsIdentity)context.User.Identity!).AddClaim(new Claim(ClaimTypes.Role, "admin"));
        var response = await DispatchAsync(
            surface,
            "{\"jsonrpc\":\"2.0\",\"id\":\"t\",\"method\":\"tools/list\"" + paramsJson + "}",
            context);

        var result = response!.Result!.Value;
        var names = result.GetProperty("tools")
            .EnumerateArray()
            .Select(t => t.GetProperty("name").GetString()!)
            .ToArray();
        var nextCursor = result.TryGetProperty("nextCursor", out var nc) ? nc.GetString() : null;
        return (names, nextCursor);
    }

    private static async Task<McpJsonRpcResponse?> DispatchAsync(
        McpDataAccessSurface surface,
        string body,
        HttpContext? context = null)
    {
        var request = JsonSerializer.Deserialize(body, McpJsonContext.Default.McpJsonRpcRequest)!;
        return await surface.DispatchAsync(
            context ?? McpTestFactory.AuthenticatedHttpContext(),
            request,
            CancellationToken.None);
    }

    private sealed class StubTool : IMcpTool
    {
        private readonly string _name;

        public StubTool(string name) => _name = name;

        public string Name => _name;

        public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

        public string WorkflowFamily => McpTelemetry.WorkflowFamily.Unknown;

        public McpToolDescriptor Describe() => new()
        {
            Name = _name,
            Description = "stub",
            InputSchema = McpTestFactory.ParseJson("{\"type\":\"object\"}")
        };

        public Task<McpToolsCallResult> InvokeAsync(
            HttpContext httpContext,
            JsonElement? arguments,
            CancellationToken cancellationToken) =>
            Task.FromResult(new McpToolsCallResult());
    }

    private sealed class StubResource : IMcpResource
    {
        private readonly string _uri;
        private readonly string _text;

        public StubResource(string uri, string text)
        {
            _uri = uri;
            _text = text;
        }

        public string Family => McpTelemetry.ResourceFamily.Unknown;

        public int ReadCount { get; private set; }

        public IReadOnlyList<McpResourceDescriptor> Describe() =>
            [new McpResourceDescriptor { Uri = _uri, Name = "stub", Description = "stub" }];

        public IReadOnlyList<McpResourceTemplateDescriptor> DescribeTemplates() => [];

        public bool CanHandle(string uri) => string.Equals(uri, _uri, System.StringComparison.Ordinal);

        public Task<McpResourcesReadResult> ReadAsync(
            HttpContext httpContext,
            string uri,
            CancellationToken cancellationToken)
        {
            ReadCount++;
            return Task.FromResult(new McpResourcesReadResult
            {
                Contents =
                [
                    new McpResourceContent { Uri = _uri, MimeType = "application/json", Text = _text }
                ]
            });
        }
    }
}

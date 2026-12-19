// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Databricks.Features.FeatureStore.Services;
using Honua.Db.Databricks.Features.Infrastructure;
using Honua.Db.Databricks.Features.Security;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Db.Databricks.Tests;

[Trait("Tier", "Fast")]
public sealed class DatabricksProviderDepthTests
{
    private const string Workspace = "https://example.cloud.databricks.com";

    [UnitTest]
    public async Task ExecuteAsync_StatementResponseOverByteLimitWithContentLength_Throws()
    {
        using var handler = new CustomResponseHandler(
            () => BuildSizedJsonResponse(PaddedStatementJson(256)));
        using var httpClient = WorkspaceHttpClient(handler);
        var client = CreateClient(httpClient, maxResponseBytes: 128);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.ExecuteAsync(DatabricksSqlStatement.WithoutParameters("SELECT 1"), CancellationToken.None));

        Assert.Contains("limit", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public async Task ExecuteAsync_StatementResponseOverByteLimitWithoutContentLength_Throws()
    {
        using var handler = new CustomResponseHandler(() =>
        {
            var response = BuildUnsizedJsonResponse(PaddedStatementJson(256));
            Assert.Null(response.Content.Headers.ContentLength);
            return response;
        });
        using var httpClient = WorkspaceHttpClient(handler);
        var client = CreateClient(httpClient, maxResponseBytes: 128);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.ExecuteAsync(DatabricksSqlStatement.WithoutParameters("SELECT 1"), CancellationToken.None));

        Assert.Contains("limit", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public async Task ExecuteAsync_ResultChunkOverByteLimitWithContentLength_Throws()
    {
        var first = FirstChunkJson("/api/2.0/sql/statements/abc/result/chunks/1");
        var second = PaddedChunkJson(512);
        using var handler = new CustomResponseHandler(
            () => BuildSizedJsonResponse(first),
            () => BuildSizedJsonResponse(second));
        using var httpClient = WorkspaceHttpClient(handler);
        var client = CreateClient(httpClient, maxResponseBytes: 256);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.ExecuteAsync(DatabricksSqlStatement.WithoutParameters("SELECT 1"), CancellationToken.None));

        Assert.Contains("limit", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public async Task ExecuteAsync_ResultChunkOverByteLimitWithoutContentLength_Throws()
    {
        var first = FirstChunkJson("/api/2.0/sql/statements/abc/result/chunks/1");
        var second = PaddedChunkJson(512);
        using var handler = new CustomResponseHandler(
            () => BuildSizedJsonResponse(first),
            () =>
            {
                var response = BuildUnsizedJsonResponse(second);
                Assert.Null(response.Content.Headers.ContentLength);
                return response;
            });
        using var httpClient = WorkspaceHttpClient(handler);
        var client = CreateClient(httpClient, maxResponseBytes: 256);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.ExecuteAsync(DatabricksSqlStatement.WithoutParameters("SELECT 1"), CancellationToken.None));

        Assert.Contains("limit", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public async Task ExecuteAsync_RepeatedChunkLink_ThrowsInsteadOfLooping()
    {
        const string link = "/api/2.0/sql/statements/abc/result/chunks/1";
        var first = FirstChunkJson(link);
        var repeat = $$"""{ "data_array": [["2"]], "next_chunk_internal_link": "{{link}}" }""";
        using var handler = new CustomResponseHandler(
            () => BuildSizedJsonResponse(first),
            () => BuildSizedJsonResponse(repeat));
        using var httpClient = WorkspaceHttpClient(handler);
        var client = CreateClient(httpClient, maxResponseBytes: 4096);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.ExecuteAsync(DatabricksSqlStatement.WithoutParameters("SELECT 1"), CancellationToken.None));

        Assert.Contains("repeated", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, handler.RequestCount);
    }

    [UnitTest]
    public async Task ExecuteAsync_ChunkLinkWithUserInfo_ThrowsWithoutSendingToken()
    {
        var first = FirstChunkJson("https://user:pass@example.cloud.databricks.com/api/2.0/sql/statements/abc/result/chunks/1");
        using var handler = new CustomResponseHandler(
            () => BuildSizedJsonResponse(first));
        using var httpClient = WorkspaceHttpClient(handler);
        var client = CreateClient(httpClient, maxResponseBytes: 4096);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.ExecuteAsync(DatabricksSqlStatement.WithoutParameters("SELECT 1"), CancellationToken.None));

        Assert.Contains("outside the configured workspace host", ex.Message, StringComparison.Ordinal);
        Assert.Equal(1, handler.RequestCount);
    }

    [UnitTest]
    public async Task ExecuteSelectAsync_ShortRow_DoesNotThrowIndexOutOfRange()
    {
        const string json = """
            {"statement_id":"short-row","status":{"state":"SUCCEEDED"},"manifest":{"schema":{"columns":[{"name":"name","position":0},{"name":"__honua_id","position":1},{"name":"__honua_geom_hex","position":2}]}},"result":{"data_array":[["only-name"]]}}
            """;
        using var handler = new StubHttpMessageHandler().EnqueueJson(json);
        using var httpClient = WorkspaceHttpClient(handler);
        var dataAccess = new DatabricksFeatureDataAccess(CreateClient(httpClient, maxResponseBytes: 4096));

        var features = await dataAccess.ExecuteSelectAsync(
            new DatabricksLayerQuery { Mapping = TestMapping(["name"]), Statement = DatabricksSqlStatement.WithoutParameters("SELECT 1") },
            CancellationToken.None);

        Assert.Single(features);
        Assert.Equal(0, features[0].Id);
        Assert.Null(features[0].Geometry);
        Assert.Equal("only-name", features[0].Attributes["name"]);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    public async Task ExecuteExtentAsync_NonFiniteBound_ReturnsNull(string badValue)
    {
        var json = $$"""
            {"statement_id":"extent","status":{"state":"SUCCEEDED"},"manifest":{"schema":{"columns":[{"name":"minx","position":0},{"name":"miny","position":1},{"name":"maxx","position":2},{"name":"maxy","position":3}] } },"result":{"data_array":[["{{badValue}}","0","1","1"]]} }
            """;
        using var handler = new StubHttpMessageHandler().EnqueueJson(json);
        using var httpClient = WorkspaceHttpClient(handler);
        var dataAccess = new DatabricksFeatureDataAccess(CreateClient(httpClient, maxResponseBytes: 4096));

        var extent = await dataAccess.ExecuteExtentAsync(
            new DatabricksLayerQuery { Mapping = TestMapping([]), Statement = DatabricksSqlStatement.WithoutParameters("SELECT 1") },
            CancellationToken.None);

        Assert.Null(extent);
    }

    private static DatabricksLayerMapping TestMapping(string[] attributes) => new()
    {
        LayerId = 1,
        Table = "parcels",
        GeometryColumn = "geom",
        PrimaryKeyColumn = "id",
        Srid = 4326,
        GeometryType = GeometryType.Point,
        AttributeColumns = attributes,
    };

    [Theory]
    [InlineData("-1")]
    [InlineData("0")]
    [InlineData("65536")]
    public void InspectConnectionString_InvalidPort_ThrowsArgumentException(string port)
    {
        var driver = new DatabricksConnectionDriver(NullLogger<DatabricksConnectionDriver>.Instance);
        var conn = $"Host=example.cloud.databricks.com;Port={port};WarehouseId=wh123;Token=secret";

        Assert.Throws<ArgumentException>(() => driver.InspectConnectionString(conn));
    }

    private static string PaddedStatementJson(int paddingLength)
    {
        var pad = new string('a', paddingLength);
        return $$"""
            {
              "statement_id": "abc",
              "status": { "state": "SUCCEEDED" },
              "manifest": { "schema": { "columns": [ { "name": "c", "position": 0 } ] } },
              "result": { "data_array": [ ["{{pad}}"] ] }
            }
            """;
    }

    private static string PaddedChunkJson(int paddingLength)
        => $$"""{ "data_array": [ ["{{new string('b', paddingLength)}}"] ] }""";

    private static string FirstChunkJson(string link) => $$"""
        {
          "statement_id": "abc",
          "status": { "state": "SUCCEEDED" },
          "manifest": { "schema": { "columns": [ { "name": "c", "position": 0 } ] } },
          "result": { "data_array": [ ["1"] ], "next_chunk_internal_link": "{{link}}" }
        }
        """;

    private static HttpResponseMessage BuildSizedJsonResponse(string json)
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(json));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage BuildUnsizedJsonResponse(string json)
    {
        var content = new StreamContent(new NonSeekableMemoryStream(Encoding.UTF8.GetBytes(json)));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class NonSeekableMemoryStream(byte[] buffer) : MemoryStream(buffer, writable: false)
    {
        public override bool CanSeek => false;
    }

    private static HttpClient WorkspaceHttpClient(HttpMessageHandler handler)
        => new(handler, disposeHandler: false) { BaseAddress = new Uri(Workspace) };

    private static DatabricksStatementClient CreateClient(HttpClient httpClient, long maxResponseBytes)
    {
        var options = Options.Create(new DatabricksOptions
        {
            Host = Workspace,
            WarehouseId = "wh123",
            Token = "secret-token",
            CommandTimeoutSeconds = 30,
            PollIntervalMilliseconds = 1,
        });
        return new DatabricksStatementClient(httpClient, options) { MaxResponseBytes = maxResponseBytes };
    }

    private sealed class CustomResponseHandler(params Func<HttpResponseMessage>[] responders) : HttpMessageHandler
    {
        private int _index;

        public int RequestCount => _index;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var current = _index++;
            if (current >= responders.Length)
            {
                throw new InvalidOperationException("Unexpected extra HTTP request.");
            }

            return Task.FromResult(responders[current]());
        }
    }
}

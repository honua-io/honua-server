// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Databricks.Features.FeatureStore.Services;
using Honua.Db.Databricks.Features.Infrastructure;
using Microsoft.Extensions.Options;

namespace Honua.Db.Databricks.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public class DatabricksStatementFlowTests
{
    private static readonly DatabricksLayerMapping Mapping = new()
    {
        LayerId = 1,
        Table = "parcels",
        Catalog = "main",
        Schema = "gis",
        GeometryColumn = "geom",
        PrimaryKeyColumn = "id",
        Srid = 4326,
        GeometryType = GeometryType.Point,
        AttributeColumns = ["name"],
    };

    private static (DatabricksStatementClient Client, StubHttpMessageHandler Handler) CreateClient(
        StubHttpMessageHandler handler,
        int pollIntervalMilliseconds = 1)
    {
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://example.cloud.databricks.com") };
        var options = Options.Create(new DatabricksOptions
        {
            Host = "https://example.cloud.databricks.com",
            WarehouseId = "wh123",
            Token = "secret-token",
            CommandTimeoutSeconds = 30,
            PollIntervalMilliseconds = pollIntervalMilliseconds,
        });
        return (new DatabricksStatementClient(httpClient, options), handler);
    }

    [Fact]
    public async Task ExecuteAsync_ImmediateSuccess_ParsesColumnsAndRows()
    {
        const string json = """
        {
          "statement_id": "abc",
          "status": { "state": "SUCCEEDED" },
          "manifest": { "schema": { "columns": [
            { "name": "__honua_id", "type_name": "LONG", "position": 0 },
            { "name": "__honua_geom_hex", "type_name": "STRING", "position": 1 }
          ] } },
          "result": { "data_array": [ ["1", "0101000000000000000000F03F0000000000000040"] ] }
        }
        """;

        var (client, handler) = CreateClient(new StubHttpMessageHandler().EnqueueJson(json));
        var result = await client.ExecuteAsync(DatabricksSqlStatement.WithoutParameters("SELECT 1"), CancellationToken.None);

        Assert.Equal(["__honua_id", "__honua_geom_hex"], result.Columns);
        Assert.Single(result.Rows);
        // One submit request; no polling because the statement succeeded immediately.
        Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
        Assert.Equal("Bearer", handler.Requests[0].Headers.Authorization?.Scheme);
        Assert.Equal("secret-token", handler.Requests[0].Headers.Authorization?.Parameter);
    }

    [Fact]
    public async Task ExecuteAsync_PendingThenSucceeded_PollsStatus()
    {
        const string pending = """{ "statement_id": "abc", "status": { "state": "PENDING" } }""";
        const string succeeded = """
        {
          "statement_id": "abc",
          "status": { "state": "SUCCEEDED" },
          "manifest": { "schema": { "columns": [ { "name": "c", "position": 0 } ] } },
          "result": { "data_array": [ ["42"] ] }
        }
        """;

        var handler = new StubHttpMessageHandler().EnqueueJson(pending).EnqueueJson(succeeded);
        var (client, recorded) = CreateClient(handler);

        var result = await client.ExecuteAsync(DatabricksSqlStatement.WithoutParameters("SELECT 1"), CancellationToken.None);

        Assert.Single(result.Rows);
        Assert.Equal(2, recorded.Requests.Count);
        Assert.Equal(HttpMethod.Get, recorded.Requests[1].Method);
        Assert.Contains("abc", recorded.Requests[1].RequestUri!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_StatementFinishesBeforeFirstPoll_ReturnsWithoutWaitingTheFullPollInterval()
    {
        const string pending = """{ "statement_id": "abc", "status": { "state": "PENDING" } }""";
        const string succeeded = """
        {
          "statement_id": "abc",
          "status": { "state": "SUCCEEDED" },
          "manifest": { "schema": { "columns": [ { "name": "c", "position": 0 } ] } },
          "result": { "data_array": [ ["42"] ] }
        }
        """;
        var (client, _) = CreateClient(
            new StubHttpMessageHandler().EnqueueJson(pending).EnqueueJson(succeeded),
            pollIntervalMilliseconds: 60_000);
        using var cancellation = new CancellationTokenSource();

        var execution = client.ExecuteAsync(DatabricksSqlStatement.WithoutParameters("SELECT 1"), cancellation.Token);
        var firstCompleted = await Task.WhenAny(execution, Task.Delay(TimeSpan.FromSeconds(10), CancellationToken.None));
        var finishedBeforeThePollInterval = ReferenceEquals(execution, firstCompleted);
        await cancellation.CancelAsync();

        Assert.True(finishedBeforeThePollInterval);
        Assert.Single((await execution).Rows);
    }

    [Theory]
    [InlineData(50, 750, 100)]
    [InlineData(400, 750, 750)]
    [InlineData(750, 750, 750)]
    [InlineData(1, 1, 1)]
    [InlineData(int.MaxValue, int.MaxValue, int.MaxValue)]
    public void NextPollDelay_DoublesUpToTheConfiguredInterval(int current, int interval, int expected)
        => Assert.Equal(expected, DatabricksStatementClient.NextPollDelay(current, interval));

    [Fact]
    public async Task ExecuteAsync_MultipleChunks_FollowsNextChunkLink()
    {
        const string firstChunk = """
        {
          "statement_id": "abc",
          "status": { "state": "SUCCEEDED" },
          "manifest": { "schema": { "columns": [ { "name": "c", "position": 0 } ] } },
          "result": { "data_array": [ ["1"] ], "next_chunk_internal_link": "/api/2.0/sql/statements/abc/result/chunks/1" }
        }
        """;
        const string secondChunk = """{ "result": { "data_array": [ ["2"], ["3"] ] } }""";

        var handler = new StubHttpMessageHandler().EnqueueJson(firstChunk).EnqueueJson(secondChunk);
        var (client, recorded) = CreateClient(handler);

        var result = await client.ExecuteAsync(DatabricksSqlStatement.WithoutParameters("SELECT 1"), CancellationToken.None);

        Assert.Equal(3, result.Rows.Count);
        Assert.Equal(2, recorded.Requests.Count);
    }

    [Fact]
    public async Task ExecuteAsync_FailedStatement_ThrowsWithoutLeakingToken()
    {
        const string failed = """
        { "statement_id": "abc", "status": { "state": "FAILED", "error": { "error_code": "BAD_REQUEST", "message": "boom" } } }
        """;

        var (client, _) = CreateClient(new StubHttpMessageHandler().EnqueueJson(failed));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.ExecuteAsync(DatabricksSqlStatement.WithoutParameters("SELECT 1"), CancellationToken.None));

        Assert.Contains("BAD_REQUEST", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DataAccess_ExecuteSelect_DecodesWkbHexAndAttributes()
    {
        const string json = """
        {
          "statement_id": "abc",
          "status": { "state": "SUCCEEDED" },
          "manifest": { "schema": { "columns": [
            { "name": "__honua_id", "position": 0 },
            { "name": "__honua_geom_hex", "position": 1 },
            { "name": "name", "position": 2 }
          ] } },
          "result": { "data_array": [ ["7", "0102", "acme"] ] }
        }
        """;

        var (client, _) = CreateClient(new StubHttpMessageHandler().EnqueueJson(json));
        var dataAccess = new DatabricksFeatureDataAccess(client);

        var features = await dataAccess.ExecuteSelectAsync(
            Mapping, DatabricksSqlStatement.WithoutParameters("SELECT 1"), CancellationToken.None);

        var feature = Assert.Single(features);
        Assert.Equal(7, feature.Id);
        Assert.Equal(new byte[] { 0x01, 0x02 }, feature.Geometry);
        Assert.Equal("acme", feature.Attributes["name"]);
    }

    [Fact]
    public async Task DataAccess_ExecuteCount_ReturnsScalar()
    {
        const string json = """
        {
          "status": { "state": "SUCCEEDED" },
          "manifest": { "schema": { "columns": [ { "name": "__honua_count", "position": 0 } ] } },
          "result": { "data_array": [ ["123"] ] }
        }
        """;

        var (client, _) = CreateClient(new StubHttpMessageHandler().EnqueueJson(json));
        var dataAccess = new DatabricksFeatureDataAccess(client);

        var count = await dataAccess.ExecuteCountAsync(DatabricksSqlStatement.WithoutParameters("SELECT COUNT(*)"), CancellationToken.None);

        Assert.Equal(123, count);
    }

    [Fact]
    public async Task DataAccess_ExecuteExtent_ReturnsBoundingBox()
    {
        const string json = """
        {
          "status": { "state": "SUCCEEDED" },
          "manifest": { "schema": { "columns": [
            { "name": "__honua_minx", "position": 0 },
            { "name": "__honua_miny", "position": 1 },
            { "name": "__honua_maxx", "position": 2 },
            { "name": "__honua_maxy", "position": 3 }
          ] } },
          "result": { "data_array": [ ["-10.5", "-5.25", "10.5", "5.25"] ] }
        }
        """;

        var (client, _) = CreateClient(new StubHttpMessageHandler().EnqueueJson(json));
        var dataAccess = new DatabricksFeatureDataAccess(client);

        var extent = await dataAccess.ExecuteExtentAsync(
            Mapping, DatabricksSqlStatement.WithoutParameters("SELECT extent"), CancellationToken.None);

        Assert.NotNull(extent);
        var extentValue = extent!.Value;
        Assert.Equal(-10.5, extentValue.MinX);
        Assert.Equal(5.25, extentValue.MaxY);
        Assert.Equal(4326, extentValue.SpatialReference);
    }

    [Fact]
    public async Task ExecuteAsync_BoundDataConnection_DoesNotSendGlobalCatalogOrSchemaDefaults()
    {
        const string json = """{"statement_id":"bound-1","status":{"state":"SUCCEEDED"},"manifest":{"schema":{"columns":[{"name":"c","position":0}]}},"result":{"data_array":[["1"]]}}""";
        var bodies = new List<string>();
        using var httpClient = new HttpClient(new CapturingBodyHandler(json, bodies)) { BaseAddress = new Uri("https://global.cloud.databricks.com") };
        var options = Options.Create(new DatabricksOptions
        {
            Host = "https://global.cloud.databricks.com",
            WarehouseId = "wh-global",
            Token = "global-token",
            Catalog = "global_catalog",
            Schema = "global_schema",
            CommandTimeoutSeconds = 30,
            PollIntervalMilliseconds = 1,
        });
        var client = new DatabricksStatementClient(httpClient, options);
        var bound = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = "databricks",
            Name = "tenant-warehouse",
            IsActive = true,
            IsEncrypted = false,
            ConnectionString = "Host=tenant.cloud.databricks.com;WarehouseId=wh-tenant;Token=tenant-token",
        };

        await client.ExecuteAsync(DatabricksSqlStatement.WithoutParameters("SELECT 1"), bound, CancellationToken.None);
        await client.ExecuteAsync(DatabricksSqlStatement.WithoutParameters("SELECT 1"), CancellationToken.None);

        using var boundDoc = JsonDocument.Parse(bodies[0]);
        Assert.False(boundDoc.RootElement.TryGetProperty("catalog", out _));
        Assert.False(boundDoc.RootElement.TryGetProperty("schema", out _));
        using var defaultDoc = JsonDocument.Parse(bodies[1]);
        Assert.Equal("global_catalog", defaultDoc.RootElement.GetProperty("catalog").GetString());
        Assert.Equal("global_schema", defaultDoc.RootElement.GetProperty("schema").GetString());
    }

    [Fact]
    public async Task DataAccess_ExecuteSelect_CoercesNumericAndBooleanColumnsFromTypeName()
    {
        const string json = """
        {
          "statement_id": "typed-1",
          "status": { "state": "SUCCEEDED" },
          "manifest": { "schema": { "columns": [
            { "name": "__honua_id", "type_name": "LONG", "position": 0 },
            { "name": "__honua_geom_hex", "type_name": "STRING", "position": 1 },
            { "name": "population", "type_name": "INT", "position": 2 },
            { "name": "total_id", "type_name": "LONG", "position": 3 },
            { "name": "ratio", "type_name": "FLOAT", "position": 4 },
            { "name": "area", "type_name": "DOUBLE", "position": 5 },
            { "name": "price", "type_name": "DECIMAL(10,2)", "position": 6 },
            { "name": "active", "type_name": "BOOLEAN", "position": 7 },
            { "name": "name", "type_name": "STRING", "position": 8 },
            { "name": "missing", "type_name": "INT", "position": 9 }
          ] } },
          "result": { "data_array": [ ["7", "0102", "123", "9000000000", "1.5", "42.75", "19.95", "true", "acme", null] ] }
        }
        """;

        var (client, _) = CreateClient(new StubHttpMessageHandler().EnqueueJson(json));
        var dataAccess = new DatabricksFeatureDataAccess(client);

        var features = await dataAccess.ExecuteSelectAsync(
            Mapping, DatabricksSqlStatement.WithoutParameters("SELECT 1"), CancellationToken.None);

        var attrs = Assert.Single(features).Attributes;
        Assert.Equal(123, Assert.IsType<int>(attrs["population"]));
        Assert.Equal(9_000_000_000L, Assert.IsType<long>(attrs["total_id"]));
        Assert.Equal(1.5f, Assert.IsType<float>(attrs["ratio"]));
        Assert.Equal(42.75d, Assert.IsType<double>(attrs["area"]));
        Assert.Equal(19.95m, Assert.IsType<decimal>(attrs["price"]));
        Assert.True(Assert.IsType<bool>(attrs["active"]));
        Assert.Equal("acme", Assert.IsType<string>(attrs["name"]));
        Assert.Null(attrs["missing"]);
    }

    [Fact]
    public async Task DataAccess_ExecuteStatistics_CoercesNumericColumnsFromTypeName()
    {
        const string json = """
        {
          "statement_id": "stats-typed-1",
          "status": { "state": "SUCCEEDED" },
          "manifest": { "schema": { "columns": [
            { "name": "owner", "type_name": "STRING", "position": 0 },
            { "name": "n", "type_name": "LONG", "position": 1 },
            { "name": "avg_area", "type_name": "DOUBLE", "position": 2 }
          ] } },
          "result": { "data_array": [ ["acme", "42", "12.5"] ] }
        }
        """;

        var (client, _) = CreateClient(new StubHttpMessageHandler().EnqueueJson(json));
        var dataAccess = new DatabricksFeatureDataAccess(client);

        var rows = await dataAccess.ExecuteStatisticsAsync(
            DatabricksSqlStatement.WithoutParameters("SELECT owner, COUNT(*), AVG(area)"), CancellationToken.None);

        var row = Assert.Single(rows);
        Assert.Equal("acme", Assert.IsType<string>(row["owner"]));
        Assert.Equal(42L, Assert.IsType<long>(row["n"]));
        Assert.Equal(12.5d, Assert.IsType<double>(row["avg_area"]));
    }

    private sealed class CapturingBodyHandler(string responseJson, List<string> bodies) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null)
            {
                bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Databricks.Features.FeatureStore.Services;
using Honua.Db.Databricks.Features.Infrastructure;
using Microsoft.Extensions.Options;

namespace Honua.Db.Databricks.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class DatabricksWave18AuditTests
{
    private static DatabricksLayerMapping BuildMapping()
        => new()
        {
            LayerId = 5,
            Table = "parcels",
            Catalog = "main",
            Schema = "gis",
            PrimaryKeyColumn = "objectid",
            GeometryColumn = "geom",
            Srid = 4326,
            GeometryType = GeometryType.Polygon,
            AttributeColumns = ["amount"],
        };

    private static DatabricksStatementClient CreateClient(StubHttpMessageHandler handler, int commandTimeoutSeconds)
    {
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://example.cloud.databricks.com") };
        var options = Options.Create(new DatabricksOptions
        {
            Host = "https://example.cloud.databricks.com",
            WarehouseId = "wh123",
            Token = "secret-token",
            CommandTimeoutSeconds = commandTimeoutSeconds,
            PollIntervalMilliseconds = 1,
        });
        return new DatabricksStatementClient(httpClient, options);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"not-an-int\"")]
    [InlineData("true")]
    public async Task ExecuteCountAsync_MalformedOrNullValue_ThrowsInvalidOperation(string jsonCell)
    {
        var json = $$"""
        {
          "statement_id": "stmt-1",
          "status": { "state": "SUCCEEDED" },
          "manifest": { "schema": { "columns": [ { "name": "c", "position": 0 } ] } },
          "result": { "data_array": [ [{{jsonCell}}] ] }
        }
        """;
        var handler = new StubHttpMessageHandler().EnqueueJson(json);
        var dataAccess = new DatabricksFeatureDataAccess(CreateClient(handler, 30));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            dataAccess.ExecuteCountAsync(DatabricksSqlStatement.WithoutParameters("SELECT 1"), CancellationToken.None));
    }

    [Fact]
    public async Task ExecuteObjectIdsAsync_NullPrimaryKey_ThrowsInvalidOperation()
    {
        var json = """
        {
          "statement_id": "stmt-2",
          "status": { "state": "SUCCEEDED" },
          "manifest": { "schema": { "columns": [ { "name": "objectid", "position": 0 } ] } },
          "result": { "data_array": [ [null] ] }
        }
        """;
        var handler = new StubHttpMessageHandler().EnqueueJson(json);
        var dataAccess = new DatabricksFeatureDataAccess(CreateClient(handler, 30));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            dataAccess.ExecuteObjectIdsAsync(DatabricksSqlStatement.WithoutParameters("SELECT objectid FROM t"), CancellationToken.None));
    }

    [Fact]
    public void BuildSelectQuery_ObjectIdsExceedLimit_ThrowsNotSupported()
    {
        var ids = Enumerable.Range(1, 16_001).Select(i => (long)i).ToImmutableArray();
        var query = new FeatureQuery { ObjectIds = ids };

        Assert.Throws<NotSupportedException>(() =>
            DatabricksFeatureQueryBuilder.BuildSelect(BuildMapping(), query));
    }

    [Fact]
    public void RenderParameter_CustomFormattableParameter_UsesInvariantCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var (rendered, type) = DatabricksFeatureQueryBuilder.RenderParameter(new CultureSensitiveValue(12.5));
            Assert.Equal("12.5", rendered);
            Assert.Equal("STRING", type);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData(3, "0s", null)]
    [InlineData(5, "5s", "CANCEL")]
    [InlineData(10, "0s", null)]
    [InlineData(120, "0s", null)]
    public async Task ExecuteAsync_ClampsWaitTimeoutToCommandBudget(
        int commandTimeoutSeconds,
        string expectedWaitTimeout,
        string? expectedOnWaitTimeout)
    {
        var json = """
        {
          "statement_id": "stmt-3",
          "status": { "state": "SUCCEEDED" },
          "manifest": { "schema": { "columns": [ { "name": "c", "position": 0 } ] } },
          "result": { "data_array": [ ["1"] ] }
        }
        """;
        var handler = new CapturingJsonHandler(json);
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://example.cloud.databricks.com") };
        var options = Options.Create(new DatabricksOptions
        {
            Host = "https://example.cloud.databricks.com",
            WarehouseId = "wh123",
            Token = "secret-token",
            CommandTimeoutSeconds = commandTimeoutSeconds,
            PollIntervalMilliseconds = 1,
        });
        var client = new DatabricksStatementClient(httpClient, options);

        await client.ExecuteAsync(DatabricksSqlStatement.WithoutParameters("SELECT 1"), CancellationToken.None);

        using var doc = JsonDocument.Parse(handler.LastRequestBody!);
        Assert.Equal(expectedWaitTimeout, doc.RootElement.GetProperty("wait_timeout").GetString());
        if (expectedOnWaitTimeout is null)
        {
            Assert.False(doc.RootElement.TryGetProperty("on_wait_timeout", out _));
        }
        else
        {
            Assert.Equal(expectedOnWaitTimeout, doc.RootElement.GetProperty("on_wait_timeout").GetString());
        }
    }

    private sealed class CapturingJsonHandler(string responseJson) : HttpMessageHandler
    {
        public string? LastRequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class CultureSensitiveValue(double value) : IFormattable
    {
        public string ToString(string? format, IFormatProvider? formatProvider)
            => value.ToString(format, formatProvider);

        public override string ToString()
            => value.ToString(CultureInfo.CurrentCulture);
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Databricks.Features.FeatureStore.Services;
using Honua.Db.Databricks.Features.Infrastructure;
using Microsoft.Extensions.Options;

namespace Honua.Db.Databricks.Tests;

[Trait("Tier", "Fast")]
public sealed class AuditFix_Databricks_Tests
{
    private static DatabricksLayerMapping Mapping(params string[] attributes) => new()
    {
        LayerId = 1,
        Table = "parcels",
        Catalog = "main",
        Schema = "gis",
        GeometryColumn = "geom",
        PrimaryKeyColumn = "id",
        Srid = 4326,
        GeometryType = GeometryType.Polygon,
        AttributeColumns = attributes.Length == 0 ? ["name", "owner"] : attributes,
    };

    [Fact]
    public async Task ExecuteAsync_TopLevelResultDataChunk_CollectsAllRows()
    {
        const string firstChunk = """
        {
          "statement_id": "stmt-1",
          "status": { "state": "SUCCEEDED" },
          "manifest": { "schema": { "columns": [ { "name": "c", "position": 0 } ] } },
          "result": { "data_array": [ ["1"] ], "next_chunk_internal_link": "/api/2.0/sql/statements/stmt-1/result/chunks/1" }
        }
        """;
        // Databricks Statement Execution API 2.0 chunk response is a top-level ResultData JSON object (no outer "result" wrapper).
        const string secondChunk = """
        {
          "chunk_index": 1,
          "row_offset": 1,
          "row_count": 2,
          "data_array": [ ["2"], ["3"] ]
        }
        """;

        using var handler = new StubHttpMessageHandler().EnqueueJson(firstChunk).EnqueueJson(secondChunk);
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://example.cloud.databricks.com") };
        var options = Options.Create(new DatabricksOptions
        {
            Host = "https://example.cloud.databricks.com",
            WarehouseId = "wh123",
            Token = "secret-token",
            CommandTimeoutSeconds = 30,
            PollIntervalMilliseconds = 1,
        });
        var client = new DatabricksStatementClient(httpClient, options);

        var result = await client.ExecuteAsync(DatabricksSqlStatement.WithoutParameters("SELECT 1"), CancellationToken.None);

        Assert.Equal(3, result.Rows.Count);
    }

    [Fact]
    public void BuildSelect_ColonContainingAttributeName_NotCorruptedByParameterRebinding()
    {
        var mapping = Mapping("eo:p0_band");
        var statement = DatabricksFeatureQueryBuilder.BuildSelect(
            mapping,
            new FeatureQuery { Where = "\"eo:p0_band\" = 'red'" });

        Assert.Contains("`eo:p0_band`", statement.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("`eo:f0_band`", statement.Sql, StringComparison.Ordinal);
        Assert.Contains(":f0", statement.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelect_LimitZero_AndBuildObjectIds_HonorsLimitAndOffset()
    {
        var mapping = Mapping();

        var selectZero = DatabricksFeatureQueryBuilder.BuildSelect(mapping, new FeatureQuery { Limit = 0 });
        Assert.Contains("LIMIT 0", selectZero.Sql, StringComparison.Ordinal);

        var objectIdsPaged = DatabricksFeatureQueryBuilder.BuildObjectIds(
            mapping,
            new FeatureQuery { Limit = 25, Offset = 50 });
        Assert.Contains("LIMIT 25", objectIdsPaged.Sql, StringComparison.Ordinal);
        Assert.Contains("OFFSET 50", objectIdsPaged.Sql, StringComparison.Ordinal);

        var objectIdsZero = DatabricksFeatureQueryBuilder.BuildObjectIds(mapping, new FeatureQuery { Limit = 0 });
        Assert.Contains("LIMIT 0", objectIdsZero.Sql, StringComparison.Ordinal);
    }
}

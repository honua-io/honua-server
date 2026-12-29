// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.DuckDB.Features.FeatureStore.Services;
using Honua.Db.DuckDB.Features.Infrastructure;

namespace Honua.Db.DuckDB.Tests;

public sealed class DuckDBObjectIdTextSearchExecutionTests
{
    private const int TestLayerId = 0;

    private readonly DuckDBFeatureQueryBuilder _builder;

    public DuckDBObjectIdTextSearchExecutionTests()
    {
        var mapping = new DuckDBLayerMapping
        {
            LayerId = TestLayerId,
            TableName = "parcels",
            GeometryColumn = "geom",
            ObjectIdColumn = "id",
            Srid = 4326,
            AttributeColumns = ["name", "area", "type"]
        };

        _builder = new DuckDBFeatureQueryBuilder(new DuckDBLayerRegistry([mapping]));
    }

    [Fact]
    public void BuildObjectIdsQuery_ExecutedTextSearchOnBigIntObjectIdColumn_MatchesExpectedRows()
    {
        using var connection = new global::DuckDB.NET.Data.DuckDBConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE parcels (id BIGINT, name VARCHAR); INSERT INTO parcels VALUES (1, 'alpha'), (42, 'beta'), (142, 'gamma'), (200, 'delta'), (NULL, 'missing');";
        command.ExecuteNonQuery();

        var search = new FeatureTextSearch(["ID"], [[new FeatureSearchTerm("42", false)]]);
        var built = _builder.BuildObjectIdsQuery(TestLayerId, new FeatureQuery { TextSearch = search, OrderBy = [OrderByClause.Asc("id")] });

        command.CommandText = built.Sql;
        foreach (var value in built.WhereParameters)
        {
            var parameter = command.CreateParameter();
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        using var reader = command.ExecuteReader();
        var ids = new List<long>();
        while (reader.Read())
        {
            ids.Add(reader.GetInt64(0));
        }

        Assert.Equal([42L, 142L], ids);
    }
}

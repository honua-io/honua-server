// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Queries.Filters;
using Honua.TestKit;

namespace Honua.Db.Postgres.Tests.Queries.Filters;

[Collection("Database")]
public sealed class PostgresSqlFilterTranslatorExactTemporalIntegrationTests(PostgresFixture fixture)
{
    private static readonly PropertyReference _observed = new("observed");
    private static readonly PropertyReference _threshold = new("threshold");
    private static readonly PropertyReference _opens = new("opens");
    private static readonly PropertyReference _earliest = new("earliest");
    private static readonly FunctionCall _hour = new("INTERVAL", [new Literal(1L, LiteralType.Number), new Literal("HOUR", LiteralType.Text)]);

    private static readonly Dictionary<string, FilterExpression> _filtersMatchingFirstRow = new()
    {
        ["property"] = Later(_observed, _threshold),
        ["reversed"] = new BinaryExpression(_threshold, BinaryOperator.LessThan, _observed),
        ["coalesce"] = Later(_observed, new FunctionCall("COALESCE", [_threshold, new FunctionCall("NOW", [])])),
        ["nullif"] = Later(_observed, new FunctionCall("NULLIF", [_threshold, new FunctionCall("NOW", [])])),
        ["iif"] = Later(_observed, new FunctionCall("IIF", [HasValue(_threshold), _threshold, new FunctionCall("NOW", [])])),
        ["case"] = Later(_observed, new FunctionCall("CASE", [HasValue(_threshold), _threshold])),
        ["interval sum"] = Later(_observed, Add(_threshold, Add(_hour, _hour))),
        ["time coalesce"] = Later(_opens, new FunctionCall("COALESCE", [_earliest, new FunctionCall("CURRENT_TIME", [])])),
    };

    public static TheoryData<string> FilterNames => new(_filtersMatchingFirstRow.Keys);

    [Theory]
    [MemberData(nameof(FilterNames))]
    public async Task ExactTemporalComparison_MatchesOnlyTheLaterRow(string filterName)
        => (await SelectAsync(_filtersMatchingFirstRow[filterName])).Should().Equal(1);

    [Fact]
    public async Task TimeMinusCurrentTime_Executes()
        => (await SelectAsync(HasValue(new BinaryExpression(_opens, BinaryOperator.Subtract, new FunctionCall("CURRENT_TIME", [])))))
            .Should().Equal(1, 2);

    private static BinaryExpression Later(FilterExpression left, FilterExpression right) => new(left, BinaryOperator.GreaterThan, right);

    private static BinaryExpression Add(FilterExpression left, FilterExpression right) => new(left, BinaryOperator.Add, right);

    private static UnaryExpression HasValue(FilterExpression operand) => new(UnaryOperator.IsNotNull, operand);

    private async Task<long[]> SelectAsync(FilterExpression filter)
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("ExactTemporal");
        try
        {
            await fixture.ExecuteAsync($$"""
                CREATE TABLE {{schema}}.features (objectid bigint PRIMARY KEY, attributes jsonb NOT NULL);
                INSERT INTO {{schema}}.features VALUES
                    (1, '{"observed": "2026-01-01T06:00:00+02:00", "threshold": "2026-01-01T00:00:00Z", "opens": "12:30:00", "earliest": "12:00:00"}'),
                    (2, '{"observed": "2026-01-01T01:00:00+02:00", "threshold": "2026-01-01T00:00:00Z", "opens": "11:00:00", "earliest": "12:00:00"}');
                """);
            var fragment = new PostgresSqlFilterTranslator(useJsonAttributes: true).Translate(filter, CreateContext());

            await using var connection = await fixture.DataSource.OpenConnectionAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT objectid FROM {schema}.features WHERE {fragment.Sql} ORDER BY objectid";
            for (var i = 0; i < fragment.Parameters.Count; i++)
            {
                command.Parameters.AddWithValue($"p{i}", fragment.Parameters[i]!);
            }

            var ids = new List<long>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                ids.Add(reader.GetInt64(0));
            }

            return [.. ids];
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private static FilterTranslationContext CreateContext() => FilterTranslationContext.FromColumns(
        [
            new FilterTranslationContext.ContextField("objectid", MetadataV2FieldType.BigInteger, IsGeometry: false, IsPrimaryKey: true),
            new FilterTranslationContext.ContextField("observed", MetadataV2FieldType.TimestampOffset, IsGeometry: false, IsPrimaryKey: false),
            new FilterTranslationContext.ContextField("threshold", MetadataV2FieldType.DateTime, IsGeometry: false, IsPrimaryKey: false),
            new FilterTranslationContext.ContextField("opens", MetadataV2FieldType.Time, IsGeometry: false, IsPrimaryKey: false),
            new FilterTranslationContext.ContextField("earliest", MetadataV2FieldType.Time, IsGeometry: false, IsPrimaryKey: false)
        ],
        primaryKeyName: "objectid",
        geometryColumnName: "geom",
        wkid: 4326,
        geometryType: GeometryType.Point,
        resourceName: "observations",
        isGeographic: true);
}

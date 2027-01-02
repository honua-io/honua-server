// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class FeatureServerStatisticsFieldsTests(FeatureServerStatisticsFieldsFixture fixture)
    : IClassFixture<FeatureServerStatisticsFieldsFixture>
{
    private readonly WebAppFixture _fixture = fixture.App;

    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/query")]
    public async Task Statistics_Post_DescribesNativeAggregateAliases(bool serviceQuery)
    {
        const string statistics = """
            [{"statisticType":"count","onStatisticField":"objectid","outStatisticFieldName":"FREQUENCY"},
             {"statisticType":"count","onStatisticField":"objectid","outStatisticFieldName":"DBMS_COUNT_objectid"},
             {"statisticType":"sum","onStatisticField":"objectid","outStatisticFieldName":"DBMS_SUM_objectid"}]
            """;
        using var result = await QueryAsync(serviceQuery, statistics, "objectid IN (1,2,3)");
        var payload = Payload(result, serviceQuery);
        AssertFields(payload, ("FREQUENCY", "esriFieldTypeInteger"),
            ("DBMS_COUNT_objectid", "esriFieldTypeInteger"), ("DBMS_SUM_objectid", "esriFieldTypeDouble"));
        var attributes = payload.GetProperty("features")[0].GetProperty("attributes");
        attributes.GetProperty("FREQUENCY").GetInt64().Should().Be(3);
        attributes.GetProperty("DBMS_COUNT_objectid").GetInt64().Should().Be(3);
        attributes.GetProperty("DBMS_SUM_objectid").GetDouble().Should().Be(6);
        payload.TryGetProperty("objectIdFieldName", out _).Should().BeFalse();
        payload.GetProperty("features")[0].TryGetProperty("geometry", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Statistics_BigIntegerSumAboveDoublePrecision_MatchesExactSqlSum()
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var sqlCommand = connection.CreateCommand();
        sqlCommand.CommandText = "SELECT SUM((attributes->>'big_amount')::bigint) FROM features WHERE layer_id = 0;";
        var expectedSum = Convert.ToInt64(await sqlCommand.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);

        const string statistics = """[{"statisticType":"sum","onStatisticField":"big_amount","outStatisticFieldName":"big_total"}]""";
        using var result = await QueryAsync(serviceQuery: false, statistics, "1=1");
        var payload = Payload(result, serviceQuery: false);

        AssertFields(payload, ("big_total", "esriFieldTypeBigInteger"));
        var raw = payload.GetProperty("features")[0].GetProperty("attributes").GetProperty("big_total");
        raw.GetInt64().Should().Be(expectedSum);
        raw.GetRawText().Should().Be("9007199254740993");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Statistics_GroupedByBoolean_EmitsSmallIntegerValuesMatchingDeclaredType()
    {
        const string statistics = """[{"statisticType":"count","onStatisticField":"objectid","outStatisticFieldName":"n"}]""";
        using var result = await QueryAsync(serviceQuery: false, statistics, "name LIKE 'statistics-bool-%'", "active");
        var payload = Payload(result, serviceQuery: false);

        AssertFields(payload, ("active", "esriFieldTypeSmallInteger"), ("n", "esriFieldTypeInteger"));
        var rows = payload.GetProperty("features").EnumerateArray()
            .Select(feature => feature.GetProperty("attributes").GetProperty("active"))
            .ToArray();
        rows.Should().HaveCount(3);
        rows.Where(value => value.ValueKind != JsonValueKind.Null)
            .Should().OnlyContain(value => value.ValueKind == JsonValueKind.Number);
        rows.Where(value => value.ValueKind == JsonValueKind.Number)
            .Select(value => value.GetInt32())
            .Should().BeEquivalentTo([0, 1]);
        rows.Should().ContainSingle(value => value.ValueKind == JsonValueKind.Null);
    }

    [IntegrationTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/query")]
    public async Task Statistics_Grouped_DescribesGroupKeysIncludingEmptyResults(bool serviceQuery, bool empty)
    {
        const string statistics = """[{"statisticType":"count","onStatisticField":"objectid","outStatisticFieldName":"n"}]""";
        using var result = await QueryAsync(serviceQuery, statistics, empty ? "1=0" : "objectid IN (1,2,3)", "name");
        var payload = Payload(result, serviceQuery);
        AssertFields(payload, ("name", "esriFieldTypeString"), ("n", "esriFieldTypeInteger"));
        var groupField = payload.GetProperty("fields")[0];
        groupField.GetProperty("alias").GetString().Should().Be("Place name");
        groupField.GetProperty("length").GetInt32().Should().Be(80);
        if (empty)
        {
            payload.GetProperty("features").GetArrayLength().Should().Be(0);
        }
        else
        {
            payload.GetProperty("features").GetArrayLength().Should().BeGreaterThan(0);
        }
    }

    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/query")]
    public async Task Statistics_AllNull_UsesDeclaredTypesInsteadOfSamplingValues(bool serviceQuery)
    {
        const string statistics = """
            [{"statisticType":"sum","onStatisticField":"population","outStatisticFieldName":"total"},
             {"statisticType":"avg","onStatisticField":"population","outStatisticFieldName":"average"},
             {"statisticType":"stddev","onStatisticField":"population","outStatisticFieldName":"deviation"},
             {"statisticType":"var","onStatisticField":"population","outStatisticFieldName":"variance"},
             {"statisticType":"min","onStatisticField":"category","outStatisticFieldName":"first_category"},
             {"statisticType":"max","onStatisticField":"timestamp","outStatisticFieldName":"latest"},
             {"statisticType":"min","onStatisticField":"population","outStatisticFieldName":"minimum"}]
            """;
        using var result = await QueryAsync(serviceQuery, statistics, "name = 'statistics-null-input'");
        var payload = Payload(result, serviceQuery);
        AssertFields(payload, ("total", "esriFieldTypeDouble"), ("average", "esriFieldTypeDouble"),
            ("deviation", "esriFieldTypeDouble"), ("variance", "esriFieldTypeDouble"),
            ("first_category", "esriFieldTypeString"), ("latest", "esriFieldTypeDate"),
            ("minimum", "esriFieldTypeInteger"));
        payload.GetProperty("features").GetArrayLength().Should().Be(1);
        payload.GetProperty("features")[0].GetProperty("attributes").EnumerateObject()
            .Should().OnlyContain(attribute => attribute.Value.ValueKind == JsonValueKind.Null);
    }

    [IntegrationTheory]
    [InlineData(false, "description", false)]
    [InlineData(true, "description", false)]
    [InlineData(false, "description", true)]
    [InlineData(true, "description", true)]
    [InlineData(false, "notes", false)]
    [InlineData(true, "notes", false)]
    [InlineData(false, "notes", true)]
    [InlineData(true, "notes", true)]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/query")]
    public async Task Statistics_HiddenOrMaskedInput_DoesNotExposeResultSchema(bool serviceQuery, string field, bool group)
    {
        var statistics = JsonSerializer.Serialize(new[]
        {
            new { statisticType = "count", onStatisticField = group ? "objectid" : field, outStatisticFieldName = "restricted_count" }
        });
        using var form = Form(statistics, "1=1", group ? field : null, serviceQuery);
        using var response = await _fixture.Client.PostAsync(Path(serviceQuery), form);
        await response.AssertGeoServicesErrorAsync((int)HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("\"fields\"");
        body.Should().NotContain("\"features\"");
    }

    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/query")]
    public async Task Statistics_AliasMatchesGroupKey_DescribesReturnedAggregateOnce(bool serviceQuery)
    {
        const string statistics = """[{"statisticType":"count","onStatisticField":"objectid","outStatisticFieldName":"name"}]""";
        using var result = await QueryAsync(serviceQuery, statistics, "objectid IN (1,2,3)", "name");
        AssertFields(Payload(result, serviceQuery), ("name", "esriFieldTypeInteger"));
    }

    [IntegrationTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/query")]
    public async Task Statistics_DateOutputs_MatchTheirDeclaredEsriTypes(bool serviceQuery, bool group)
    {
        const string statistics = """
            [{"statisticType":"max","onStatisticField":"timestamp","outStatisticFieldName":"latest"},
             {"statisticType":"min","onStatisticField":"objectid","outStatisticFieldName":"first_id"}]
            """;
        using var result = await QueryAsync(serviceQuery, statistics, "name = 'statistics-date-input'", group ? "timestamp" : null);
        var payload = Payload(result, serviceQuery);
        var expected = new List<(string Name, string Type)>();
        if (group)
        {
            expected.Add(("timestamp", "esriFieldTypeDate"));
        }
        expected.Add(("latest", "esriFieldTypeDate"));
        expected.Add(("first_id", "esriFieldTypeInteger"));
        AssertFields(payload, expected.ToArray());
        var attributes = payload.GetProperty("features")[0].GetProperty("attributes");
        var expectedTimestamp = new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.Zero).ToUnixTimeMilliseconds();
        attributes.GetProperty("latest").GetInt64().Should().Be(expectedTimestamp);
        if (group)
        {
            attributes.GetProperty("timestamp").GetInt64().Should().Be(expectedTimestamp);
        }
    }

    [IntegrationTheory]
    [InlineData(false, 0, true)]
    [InlineData(false, 1, true)]
    [InlineData(false, 2, false)]
    [InlineData(false, 3, false)]
    [InlineData(true, 0, true)]
    [InlineData(true, 1, true)]
    [InlineData(true, 2, false)]
    [InlineData(true, 3, false)]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/query")]
    public async Task Statistics_RequestedPage_ReturnsOnlySelectedGroupAndAccurateTransferLimit(
        bool serviceQuery, int offset, bool hasMore)
    {
        var parameters = new Dictionary<string, string>
        {
            ["f"] = "json",
            ["where"] = "objectid IN (1,2,3)",
            ["outStatistics"] = """[{"statisticType":"count","onStatisticField":"objectid","outStatisticFieldName":"n"}]""",
            ["groupByFieldsForStatistics"] = "objectid",
            ["orderByFields"] = "objectid ASC",
            ["resultOffset"] = offset.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["resultRecordCount"] = "1",
            ["returnGeometry"] = "false"
        };
        if (serviceQuery)
        {
            parameters["layers"] = "0";
        }

        using var form = new FormUrlEncodedContent(parameters);
        using var response = await _fixture.Client.PostAsync(Path(serviceQuery), form);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        var payload = Payload(document, serviceQuery);
        var features = payload.GetProperty("features");
        features.GetArrayLength().Should().Be(offset < 3 ? 1 : 0);
        var exceededTransferLimit = payload.TryGetProperty("exceededTransferLimit", out var transferLimit) && transferLimit.GetBoolean();
        exceededTransferLimit.Should().Be(hasMore);
        if (offset < 3)
        {
            var attributes = features[0].GetProperty("attributes");
            attributes.GetProperty("objectid").GetInt64().Should().Be(offset + 1);
            attributes.GetProperty("n").GetInt64().Should().Be(1);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public Task Statistics_DifferentlyCasedFields_BindsToSchemaCasingForAggregatesGroupByAndHaving()
        => AssertDifferentlyCasedStatisticsAsync(Path(false), doc => doc.RootElement);

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/query")]
    public Task Statistics_ServiceQuery_DifferentlyCasedFields_BindsToSchemaCasing()
        => AssertDifferentlyCasedStatisticsAsync(Path(true), doc => doc.RootElement.GetProperty("layers")[0], "0");

    private async Task AssertDifferentlyCasedStatisticsAsync(
        string endpointPath,
        Func<JsonDocument, JsonElement> selectPayload,
        string? layers = null)
    {
        var groupedParameters = BuildCasingParameters(layers);
        using var groupedResult = await PostStatisticsFormAsync(endpointPath, groupedParameters);
        var groupedPayload = selectPayload(groupedResult);
        AssertFields(
            groupedPayload,
            ("category", "esriFieldTypeString"),
            ("TOTAL_POP", "esriFieldTypeDouble"),
            ("POP_COUNT", "esriFieldTypeInteger"));
        ReadGroupedPopulationRows(groupedPayload).Should().Equal(
            ("alpha", 35d, 2L),
            ("beta", 40d, 1L),
            ("gamma", 5d, 1L));

        var havingParameters = BuildCasingParameters(layers);
        havingParameters["having"] = "SUM(POPULATION) > 20";
        using var havingResult = await PostStatisticsFormAsync(endpointPath, havingParameters);
        ReadGroupedPopulationRows(selectPayload(havingResult)).Should().Equal(
            ("alpha", 35d, 2L),
            ("beta", 40d, 1L));
    }

    private static Dictionary<string, string> BuildCasingParameters(string? layers)
    {
        var parameters = new Dictionary<string, string>
        {
            ["f"] = "json",
            ["where"] = "name LIKE 'statistics-casing-%'",
            ["outStatistics"] = """
                [{"statisticType":"sum","onStatisticField":"POPULATION","outStatisticFieldName":"TOTAL_POP"},
                 {"statisticType":"count","onStatisticField":"POPULATION","outStatisticFieldName":"POP_COUNT"}]
                """,
            ["groupByFieldsForStatistics"] = "CATEGORY",
            ["orderByFields"] = "CATEGORY ASC",
            ["returnGeometry"] = "false"
        };
        if (layers != null)
        {
            parameters["layers"] = layers;
        }

        return parameters;
    }

    private async Task<JsonDocument> PostStatisticsFormAsync(string endpointPath, Dictionary<string, string> parameters)
    {
        using var form = new FormUrlEncodedContent(parameters);
        using var response = await _fixture.Client.PostAsync(endpointPath, form);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body);
    }

    private static (string? Category, double TotalPop, long PopCount)[] ReadGroupedPopulationRows(JsonElement payload)
        => payload.GetProperty("features").EnumerateArray()
            .Select(feature => feature.GetProperty("attributes"))
            .Select(attributes => (
                Category: attributes.GetProperty("category").GetString(),
                TotalPop: attributes.GetProperty("TOTAL_POP").GetDouble(),
                PopCount: attributes.GetProperty("POP_COUNT").GetInt64()))
            .ToArray();

    private async Task<JsonDocument> QueryAsync(bool serviceQuery, string statistics, string where, string? group = null)
    {
        using var form = Form(statistics, where, group, serviceQuery);
        using var response = await _fixture.Client.PostAsync(Path(serviceQuery), form);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public Task LayerMetadata_ListsNeitherHiddenNorMaskedFields()
        => AssertFieldsOmitHiddenAndMaskedAsync("/rest/services/test/FeatureServer/0?f=json");

    // The service field list merges every layer, and another layer publishes "description" visibly.
    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    public async Task ServiceMetadata_DoesNotListMaskedFields()
    {
        var names = await GetFieldNamesAsync("/rest/services/test/FeatureServer?f=json");

        names.Should().Contain("name");
        names.Should().NotContain("notes", "a field the caller's mask withholds is not listed");
    }

    [IntegrationTest]
    [Operation(Operations.QueryTopFeatures)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryTopFeatures")]
    public Task TopFeatures_ListsNeitherHiddenNorMaskedFields() => AssertFieldsOmitHiddenAndMaskedAsync(
        "/rest/services/test/FeatureServer/0/queryTopFeatures?f=json&topFilter="
        + Uri.EscapeDataString("{\"groupByFields\":\"category\",\"topCount\":1,\"orderByFields\":\"objectid desc\"}"));

    private async Task AssertFieldsOmitHiddenAndMaskedAsync(string path)
    {
        var names = await GetFieldNamesAsync(path);

        names.Should().Contain("name");
        names.Should().NotContain("description", "hidden fields are not listed");
        names.Should().NotContain("notes", "a field the caller's mask withholds is not listed");
    }

    private async Task<string?[]> GetFieldNamesAsync(string path)
    {
        using var response = await _fixture.Client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return [.. document.RootElement.GetProperty("fields").EnumerateArray().Select(field => field.GetProperty("name").GetString())];
    }

    private static string Path(bool serviceQuery)
        => "/rest/services/test/FeatureServer/" + (serviceQuery ? "query" : "0/query");

    private static FormUrlEncodedContent Form(string statistics, string where, string? group, bool serviceQuery)
    {
        var parameters = new Dictionary<string, string>
        {
            ["f"] = "json",
            ["where"] = where,
            ["outStatistics"] = statistics,
            ["returnGeometry"] = "false"
        };
        if (group != null)
        {
            parameters["groupByFieldsForStatistics"] = group;
        }
        if (serviceQuery)
        {
            parameters["layers"] = "0";
        }
        return new FormUrlEncodedContent(parameters);
    }

    private static JsonElement Payload(JsonDocument result, bool serviceQuery)
        => serviceQuery ? result.RootElement.GetProperty("layers")[0] : result.RootElement;

    private static void AssertFields(JsonElement payload, params (string Name, string Type)[] expected)
    {
        var fields = payload.GetProperty("fields").EnumerateArray().ToArray();
        fields.Select(field => (field.GetProperty("name").GetString(), field.GetProperty("type").GetString()))
            .Should().Equal(expected.Select(field => ((string?)field.Name, (string?)field.Type)));
        fields.Should().OnlyContain(field => !field.GetProperty("editable").GetBoolean());
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public Task Statistics_GroupedByNumericField_LayerQuery_EmitsJsonNumbersInNumericOrder()
        => AssertNumericGroupByOrderAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{FeatureServerStatisticsFieldsFixture.UnmappedManagedLayerId}/query",
            layersParam: null,
            document => document.RootElement);

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/query")]
    public Task Statistics_GroupedByNumericField_ServiceQuery_EmitsJsonNumbersInNumericOrder()
        => AssertNumericGroupByOrderAsync(
            Path(serviceQuery: true),
            layersParam: FeatureServerStatisticsFieldsFixture.UnmappedManagedLayerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            document => document.RootElement.GetProperty("layers")[0]);

    private async Task AssertNumericGroupByOrderAsync(
        string endpointPath,
        string? layersParam,
        Func<JsonDocument, JsonElement> selectPayload)
    {
        var pairs = new List<KeyValuePair<string, string>>
        {
            new("f", "json"),
            new("where", "name LIKE 'statistics-num-group-%'"),
            new("outStatistics", """[{"statisticType":"count","onStatisticField":"objectid","outStatisticFieldName":"n"}]"""),
            new("groupByFieldsForStatistics", "population"),
            new("orderByFields", "population ASC")
        };
        if (layersParam is not null)
        {
            pairs.Add(new("layers", layersParam));
        }

        using var form = new FormUrlEncodedContent(pairs);
        using var response = await _fixture.Client.PostAsync(endpointPath, form);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse(body);
        var payload = selectPayload(document);

        AssertFields(payload, ("population", "esriFieldTypeInteger"), ("n", "esriFieldTypeInteger"));
        var keys = payload.GetProperty("features").EnumerateArray()
            .Select(feature => feature.GetProperty("attributes").GetProperty("population"))
            .ToArray();
        keys.Should().HaveCount(3);
        keys.Should().OnlyContain(value => value.ValueKind == JsonValueKind.Number);
        keys.Select(value => value.GetInt64()).Should().Equal(2L, 9L, 10L);
    }
}

public sealed class FeatureServerStatisticsResponseTests
{
    [UnitTest]
    public void Statistics_CountBeyondInt32_UsesBigIntegerWithoutTruncation()
    {
        var resource = new MetadataV2Object
        {
            SchemaFields = [new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer }]
        };
        const long count = (long)int.MaxValue + 1;
        var response = FeatureServerQueryHandler.BuildStatisticsResponse(resource,
            [new StatisticDefinition { StatisticType = StatisticType.Count, OnStatisticField = "objectid", OutStatisticFieldName = "n" }],
            null, [new Dictionary<string, object?> { ["n"] = count }], false);
        response.Fields.Should().ContainSingle().Which.Type.Should().Be("esriFieldTypeBigInteger");
        response.Features.Should().ContainSingle().Which.Attributes["n"].Should().Be(count);
    }

    [UnitTest]
    public void Statistics_BigIntegerSumAboveDoublePrecision_UsesBigIntegerOrStringWithoutRounding()
    {
        var resource = new MetadataV2Object
        {
            SchemaFields = [new MetadataV2Field { Name = "amount", Type = MetadataV2FieldType.BigInteger }]
        };
        const long beyondSafeDouble = 9_007_199_254_740_993L;
        var int64Response = FeatureServerQueryHandler.BuildStatisticsResponse(resource,
            [new StatisticDefinition { StatisticType = StatisticType.Sum, OnStatisticField = "amount", OutStatisticFieldName = "total" }],
            null, [new Dictionary<string, object?> { ["total"] = beyondSafeDouble }], false);
        int64Response.Fields.Should().ContainSingle().Which.Type.Should().Be("esriFieldTypeBigInteger");
        int64Response.Features.Should().ContainSingle().Which.Attributes["total"].Should().Be(beyondSafeDouble);

        const decimal beyondInt64 = 18_446_744_073_709_551_614m;
        var wideResponse = FeatureServerQueryHandler.BuildStatisticsResponse(resource,
            [new StatisticDefinition { StatisticType = StatisticType.Sum, OnStatisticField = "amount", OutStatisticFieldName = "total" }],
            null, [new Dictionary<string, object?> { ["total"] = beyondInt64 }], false);
        wideResponse.Fields.Should().ContainSingle().Which.Type.Should().Be("esriFieldTypeString");
        wideResponse.Features.Should().ContainSingle().Which.Attributes["total"].Should().Be("18446744073709551614");

        const string beyondDecimal = "99999999999999999999999999999999999";
        var hugeResponse = FeatureServerQueryHandler.BuildStatisticsResponse(resource,
            [new StatisticDefinition { StatisticType = StatisticType.Sum, OnStatisticField = "amount", OutStatisticFieldName = "total" }],
            null, [new Dictionary<string, object?> { ["total"] = beyondDecimal }], false);
        hugeResponse.Fields.Should().ContainSingle().Which.Type.Should().Be("esriFieldTypeString");
        hugeResponse.Features.Should().ContainSingle().Which.Attributes["total"].Should().Be(beyondDecimal);
    }

    [UnitTest]
    public void Statistics_BooleanGroupAndAggregate_EmitSmallIntegerOneZero()
    {
        var resource = new MetadataV2Object
        {
            SchemaFields = [new MetadataV2Field { Name = "active", Type = MetadataV2FieldType.Boolean, Nullable = true }]
        };
        var response = FeatureServerQueryHandler.BuildStatisticsResponse(
            resource,
            [new StatisticDefinition { StatisticType = StatisticType.Max, OnStatisticField = "active", OutStatisticFieldName = "max_active" }],
            ["active"],
            [
                new Dictionary<string, object?> { ["active"] = "true", ["max_active"] = "t" },
                new Dictionary<string, object?> { ["active"] = "false", ["max_active"] = "f" },
                new Dictionary<string, object?> { ["active"] = true, ["max_active"] = false },
                new Dictionary<string, object?> { ["active"] = null, ["max_active"] = null }
            ],
            false);

        response.Fields!.Select(field => (field.Name, field.Type))
            .Should().Equal(("active", "esriFieldTypeSmallInteger"), ("max_active", "esriFieldTypeSmallInteger"));
        response.Features!.Select(feature => feature.Attributes["active"])
            .Should().Equal(1, 0, 1, null);
        response.Features!.Select(feature => feature.Attributes["max_active"])
            .Should().Equal(1, 0, 0, null);
    }

    [UnitTest]
    public void Statistics_CountAliasedToBooleanGroupName_IsNotCoercedAsBoolean()
    {
        var resource = new MetadataV2Object
        {
            SchemaFields = [new MetadataV2Field { Name = "active", Type = MetadataV2FieldType.Boolean, Nullable = true }]
        };
        var response = FeatureServerQueryHandler.BuildStatisticsResponse(
            resource,
            [new StatisticDefinition { StatisticType = StatisticType.Count, OnStatisticField = "active", OutStatisticFieldName = "active" }],
            ["active"],
            [new Dictionary<string, object?> { ["active"] = 1L }],
            false);

        response.Fields.Should().ContainSingle().Which.Type.Should().Be("esriFieldTypeInteger");
        response.Features.Should().ContainSingle().Which.Attributes["active"].Should().Be(1L);
    }
}

public sealed class FeatureServerStatisticsFieldsFixture : IAsyncLifetime
{
    public const int UnmappedManagedLayerId = 99;

    public WebAppFixture App { get; } = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Pro)
        .ReplaceService<IFieldMaskSource>(new StatisticsFieldMaskSource());

    public async Task InitializeAsync()
    {
        await App.InitializeAsync();
        App.UpdateV2ResourceSchemaField(0, new MetadataV2Field
        {
            Name = "name",
            Alias = "Place name",
            Type = MetadataV2FieldType.String,
            Length = 80,
            Nullable = true
        });
        App.UpdateV2ResourceSchemaField(0, new MetadataV2Field
        {
            Name = "description",
            Type = MetadataV2FieldType.String,
            Hidden = true,
            Nullable = true
        });
        App.UpdateV2ResourceSchemaField(0, new MetadataV2Field
        {
            Name = "big_amount",
            Type = MetadataV2FieldType.BigInteger,
            Nullable = true
        });
        App.UpdateV2ResourceSchemaField(0, new MetadataV2Field
        {
            Name = "active",
            Type = MetadataV2FieldType.Boolean,
            Nullable = true
        });
        AddUnmappedManagedLayer();
        await App.InsertFeatureAsync(0, "statistics-null-input");
        await SeedTypedStatisticsFeaturesAsync();
    }

    private void AddUnmappedManagedLayer()
    {
        App.MutateV2Graph(static graph =>
        {
            var basePub = graph.Publications.Single(static layer => layer.Metadata.Id == "pub-feature-0");
            var baseResource = graph.Resources.First(resource => resource.Metadata.Id == basePub.ResourceId);
            var unmappedResource = baseResource with
            {
                Metadata = baseResource.Metadata with { Id = "res-layer-99", Name = "unmapped-managed-stats" },
                StorageBindingIds = [],
                PrimaryStorageBindingId = null
            };
            var unmappedPub = basePub with
            {
                Metadata = basePub.Metadata with { Id = "pub-feature-99", Name = "unmapped-managed-stats" },
                ResourceId = unmappedResource.Metadata.Id,
                LayerIndex = UnmappedManagedLayerId,
                ServiceLocalId = "99",
                Identifier = new MetadataV2LayerIdentifier { Value = "99", IsNumeric = true },
                StorageBindingId = null
            };
            return graph with
            {
                Resources = [.. graph.Resources, unmappedResource],
                Publications = [.. graph.Publications, unmappedPub]
            };
        });
    }

    private async Task SeedTypedStatisticsFeaturesAsync()
    {
        await using var connection = await App.Postgres.GetConnectionAsync(App.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            VALUES
              (0, NULL, '{"name":"statistics-date-input","timestamp":"2024-01-02T03:04:05Z"}'),
              (0, NULL, '{"name":"statistics-big-sum-1","big_amount":9007199254740992}'),
              (0, NULL, '{"name":"statistics-big-sum-2","big_amount":1}'),
              (0, NULL, '{"name":"statistics-bool-true","active":true}'),
              (0, NULL, '{"name":"statistics-bool-false","active":false}'),
              (0, NULL, '{"name":"statistics-bool-null","active":null}'),
              (0, NULL, '{"name":"statistics-casing-a1","category":"alpha","population":10}'),
              (0, NULL, '{"name":"statistics-casing-a2","category":"alpha","population":25}'),
              (0, NULL, '{"name":"statistics-casing-b1","category":"beta","population":40}'),
              (0, NULL, '{"name":"statistics-casing-c1","category":"gamma","population":5}'),
              (99, NULL, '{"name":"statistics-num-group-10","population":10}'),
              (99, NULL, '{"name":"statistics-num-group-2","population":2}'),
              (99, NULL, '{"name":"statistics-num-group-9","population":9}');
            """;
        await command.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => App.DisposeAsync();

    private sealed class StatisticsFieldMaskSource : IFieldMaskSource
    {
        public Task<ImmutableArray<string>> ResolveAsync(MetadataV2Object resource, CancellationToken cancellationToken = default)
            => Task.FromResult(ImmutableArray.Create("notes"));
    }
}

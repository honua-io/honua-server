// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Security;

// A masked field is withheld from the caller everywhere: no listing names it, no relationship or display
// choice depends on it, and asking for it reads exactly like asking for a field that does not exist.
[Collection("Database")]
public sealed class MaskedFieldDisclosureTests(MaskedFieldDisclosureFixture fixture)
    : IClassFixture<MaskedFieldDisclosureFixture>
{
    private const string Layer = $"/rest/services/{WebAppFixture.TestServiceId}";

    private readonly WebAppFixture _app = fixture.App;

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.MapServer)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}")]
    [InlineData("FeatureServer")]
    [InlineData("MapServer")]
    public async Task LayerMetadata_DropsRelationshipKeyedOnMaskedField(string server)
    {
        var body = await GetOkAsync($"{Layer}/{server}/0?f=json");

        body.Should().NotContain(MaskedFieldDisclosureFixture.RelatedKey);
        using var json = JsonDocument.Parse(body);
        json.RootElement.GetProperty("relationships").EnumerateArray()
            .Select(relationship => relationship.GetProperty("id").GetInt32())
            .Should().Equal(2);
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.MapServer)]
    [Operation(Operations.QueryRelationships)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/relationships")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/layers")]
    [InlineData("FeatureServer/relationships")]
    [InlineData("MapServer/layers")]
    public async Task ServiceListings_NameNoMaskedRelationshipKey(string path)
    {
        var body = await GetOkAsync($"{Layer}/{path}?f=json");

        body.Should().NotContain(MaskedFieldDisclosureFixture.RelatedKey);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_RelationshipKeyedOnMaskedField_ReadsAsUnknownRelationship()
    {
        var masked = await GetBodyAsync(RelatedRecords(1));
        var unknown = await GetBodyAsync(RelatedRecords(99));

        masked.Should().NotContain(MaskedFieldDisclosureFixture.RelatedKey);
        ErrorCode(masked).Should().Be(ErrorCode(unknown)).And.NotBeNull();
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_ListsNoMaskedRelatedField()
    {
        var body = await GetOkAsync(RelatedRecords(2));

        FieldNames(body).Should().Contain("name").And.NotContain(MaskedFieldDisclosureFixture.RelatedMaskedField);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_ListsNoMaskedField()
    {
        var body = await GetOkAsync($"{Layer}/FeatureServer/0/query?where=1%3D1&outFields=*&f=json");

        FieldNames(body).Should().Contain("name").And.NotContain(MaskedFieldDisclosureFixture.LayerMaskedFields);
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.MapServer)]
    [Operation(Operations.Find)]
    [Operation(Operations.Identify)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/find")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/identify")]
    [InlineData("find?searchText=masked-probe&searchFields=name&layers=0&f=json")]
    [InlineData("identify?geometry=-122.5,37.5&geometryType=esriGeometryPoint&sr=4326&tolerance=5"
        + "&mapExtent=-123,37,-122,38&imageDisplay=400,400,96&layers=all:0&f=json")]
    public async Task FindAndIdentify_NeverNameTheMaskedDisplayField(string query)
    {
        var body = await GetOkAsync($"{Layer}/MapServer/{query}");

        using var json = JsonDocument.Parse(body);
        var results = json.RootElement.GetProperty("results").EnumerateArray().ToArray();
        results.Should().NotBeEmpty();
        results.Select(result => result.GetProperty("displayFieldName").GetString())
            .Should().NotContain(MaskedFieldDisclosureFixture.DisplayField);
        body.Should().NotContain(MaskedFieldDisclosureFixture.MaskedValue);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.MapServer)]
    [Operation(Operations.Find)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/find")]
    public async Task Find_MaskedSearchField_ReadsAsUnknownField()
    {
        const string Find = $"{Layer}/MapServer/find?searchText=masked-probe&layers=0&f=json&searchFields={{field}}";

        await AssertReadsAsUnknownAsync(Find, MaskedFieldDisclosureFixture.DisplayField);
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [InlineData("outStatistics=%5B%7B%22statisticType%22%3A%22sum%22%2C%22onStatisticField%22%3A%22{0}%22%2C%22outStatisticFieldName%22%3A%22s%22%7D%5D")]
    [InlineData("outStatistics=%5B%7B%22statisticType%22%3A%22count%22%2C%22onStatisticField%22%3A%22objectid%22%2C%22outStatisticFieldName%22%3A%22c%22%7D%5D&groupByFieldsForStatistics={0}")]
    [InlineData("orderByFields={0}")]
    public async Task Query_MaskedFieldInStatisticsOrOrdering_ReadsAsUnknownField(string parameter)
    {
        var url = $"{Layer}/FeatureServer/0/query?where=1%3D1&outFields=name&f=json&" + parameter.Replace("{0}", "{field}", StringComparison.Ordinal);

        await AssertReadsAsUnknownAsync(url, MaskedFieldDisclosureFixture.StatisticsField);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Mvt)]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /tiles/{layerId}/tile.json")]
    public async Task TileJson_ListsNoMaskedField()
    {
        var body = await GetOkAsync("/tiles/0/tile.json");

        using var json = JsonDocument.Parse(body);
        json.RootElement.GetProperty("vector_layers")[0].GetProperty("fields").EnumerateObject()
            .Select(field => field.Name)
            .Should().Contain("name").And.NotContain(MaskedFieldDisclosureFixture.LayerMaskedFields);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Stac)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /stac/collections/{collectionId}/queryables")]
    public async Task StacQueryables_ListNoMaskedField()
    {
        var body = await GetOkAsync("/stac/collections/0/queryables");

        using var json = JsonDocument.Parse(body);
        json.RootElement.GetProperty("properties").EnumerateObject().Select(property => property.Name)
            .Should().NotContain(MaskedFieldDisclosureFixture.LayerMaskedFields);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.OgcApiFeatures)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    public async Task OgcCollection_ShowsNoTemporalExtentFromAMaskedField()
    {
        var body = await GetOkAsync("/ogc/features/collections/0?f=json");

        body.Should().NotContain(MaskedFieldDisclosureFixture.MaskedYear);
        using var json = JsonDocument.Parse(body);
        json.RootElement.GetProperty("extent").TryGetProperty("temporal", out var temporal)
            .Should().BeFalse(temporal.ToString());
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.OgcApiFeatures, TestProtocols.Stac)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/features/collections")]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    [Endpoint("GET /stac/collections")]
    [Endpoint("GET /stac/collections/{collectionId}")]
    [InlineData("/ogc/features/collections?f=json")]
    [InlineData("/ogc/features/collections/0?f=json")]
    [InlineData("/stac/collections")]
    [InlineData("/stac/collections/0")]
    public async Task CollectionDocument_BuiltForAnUnmaskedCaller_IsNotServedToAMaskedOne(string path)
    {
        string unmasked;
        fixture.Masks.Apply = false;
        try
        {
            unmasked = await GetOkAsync(path);
        }
        finally
        {
            fixture.Masks.Apply = true;
        }

        var masked = await GetOkAsync(path);

        masked.Should().NotBe(unmasked, "the temporal range comes from a field only the unmasked caller may see")
            .And.NotContain(MaskedFieldDisclosureFixture.MaskedYear);
    }

    private static string RelatedRecords(int relationshipId)
        => $"{Layer}/FeatureServer/0/queryRelatedRecords?objectIds=1,2,3,4,5,6,7,8,9,10&relationshipId={relationshipId}&outFields=*&f=json";

    private async Task AssertReadsAsUnknownAsync(string urlTemplate, string maskedField)
        => await MaskedFieldResponses.ShouldReadAsUnknownAsync(GetBodyAsync, new(urlTemplate, maskedField));

    private static string? ErrorCode(string body)
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.TryGetProperty("error", out var error) && error.TryGetProperty("code", out var code)
            ? code.ToString()
            : null;
    }

    private static string[] FieldNames(string body)
    {
        using var json = JsonDocument.Parse(body);
        return [.. json.RootElement.GetProperty("fields").EnumerateArray()
            .Select(field => field.GetProperty("name").GetString()!)];
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.ValidateSql)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/validateSQL")]
    [InlineData("0/validateSQL?sql={0} = 'x'")]
    [InlineData("0/validateSQL?sql={0} DESC&sqlType=orderBy")]
    public async Task ValidateSql_MaskedField_ReadsAsAnUndeclaredField(string request)
    {
        var masked = await GetBodyAsync(ValidateSql(request, MaskedFieldDisclosureFixture.DisplayField));
        var undeclared = await GetBodyAsync(ValidateSql(request, "undeclared"));
        var visible = await GetBodyAsync(ValidateSql(request, "name"));

        visible.Should().Contain("\"isValidSQL\":true");
        masked.Should().Contain("\"isValidSQL\":false");
        masked.Replace(MaskedFieldDisclosureFixture.DisplayField, "undeclared", StringComparison.Ordinal).Should().Be(undeclared);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Streaming)]
    [Operation(Operations.Streaming)]
    [Endpoint("GET /api/v1/streaming/features/capabilities")]
    public async Task StreamCapabilities_TimeFieldIsMasked_NamesNoTimeField()
    {
        using var json = JsonDocument.Parse(await GetOkAsync("/api/v1/streaming/features/capabilities"));

        var layer = json.RootElement.GetProperty("data").GetProperty("layers").EnumerateArray()
            .First(static layer => layer.GetProperty("layerId").GetInt32() == WebAppFixture.TestLayerId);
        layer.GetProperty("supportsTemporalFilters").GetBoolean().Should().BeFalse();
        (layer.TryGetProperty("temporalFields", out var fields) && fields.ValueKind != JsonValueKind.Null).Should().BeFalse();
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.OgcApiTiles, TestProtocols.OgcApiMaps)]
    [Operation(Operations.Tile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    [InlineData("/ogc/tiles/collections/0/tiles/WebMercatorQuad/0/0/0?")]
    [InlineData("/ogc/tiles/tiles/WebMercatorQuad/0/0/0?collections=0&")]
    [InlineData("/ogc/maps/collections/0/map?f=png&width=16&height=16&bbox=-123,37,-122,38&")]
    public async Task DatetimeDrawing_FirstDateFieldIsMasked_FiltersOnTheFirstVisibleOne(string drawing)
    {
        MetadataV2ObjectTemporal? configured = null;
        await _app.UpdateV2ResourceAsync(WebAppFixture.TestLayerId, resource =>
        {
            configured = resource.Temporal;
            return resource with { Temporal = null };
        });
        try
        {
            using var client = _app.CreateClient();
            using var response = await client.GetAsync(
                new Uri($"{drawing}datetime=2020-01-01T00:00:00Z/2020-12-31T00:00:00Z", UriKind.Relative));

            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            (await response.Content.ReadAsByteArrayAsync()).Should().NotBeEmpty();
        }
        finally
        {
            await _app.UpdateV2ResourceAsync(WebAppFixture.TestLayerId, resource => resource with { Temporal = configured });
        }
    }

    private static string ValidateSql(string request, string field)
        => $"{Layer}/FeatureServer/{string.Format(System.Globalization.CultureInfo.InvariantCulture, request, field)}&f=json";

    private async Task<string> GetBodyAsync(string path)
    {
        using var response = await _app.Client.GetAsync(path);
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<string> GetOkAsync(string path)
    {
        using var response = await _app.Client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().NotContain("\"error\"", body);
        return body;
    }
}

public sealed class MaskedFieldDisclosureFixture : IAsyncLifetime
{
    public const string DisplayField = "notes";
    public const string StatisticsField = "founded_year";
    public const string RelatedKey = "related_id";
    public const string RelatedMaskedField = "type";
    public const string MaskedValue = "withheld-note";
    public const string VisibleDateField = "surveyed_on";
    public const string MaskedYear = "1999";
    public static readonly string[] LayerMaskedFields = [DisplayField, "timestamp", StatisticsField];

    public PerLayerFieldMasks Masks { get; } = new();

    public WebAppFixture App { get; }

    public MaskedFieldDisclosureFixture() => App = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Pro)
        .ReplaceService<IFieldMaskSource>(Masks);

    public async Task InitializeAsync()
    {
        await App.InitializeAsync();
        await App.UpdateV2ResourceAsync(WebAppFixture.TestLayerId, resource => resource with
        {
            Display = (resource.Display ?? new MetadataV2ObjectDisplay()) with { DisplayField = DisplayField },
            SchemaFields =
            [
                .. resource.SchemaFields.Where(static field => LayerMaskedFields.Contains(field.Name)),
                new() { Name = VisibleDateField, Type = MetadataV2FieldType.DateTime },
                .. resource.SchemaFields.Where(static field => !LayerMaskedFields.Contains(field.Name)),
            ],
        });
        var origin = await InsertAsync(WebAppFixture.TestLayerId, $$"""
            {"name":"masked-probe","notes":"{{MaskedValue}}","timestamp":"{{MaskedYear}}-06-01T00:00:00Z","founded_year":1850,"{{VisibleDateField}}":"2020-06-01T00:00:00Z"}
            """);
        await InsertAsync(2, $$"""{"name":"related-probe","type":"withheld-type","secondary_id":{{origin}}}""");
    }

    public Task DisposeAsync() => App.DisposeAsync();

    private async Task<long> InsertAsync(int layerId, string attributes)
    {
        var schema = App.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await App.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            VALUES (@layerId, ST_SetSRID(ST_MakePoint(-122.5, 37.5), 4326), @attributes::jsonb)
            RETURNING objectid;
            """;
        command.Parameters.AddWithValue("layerId", layerId);
        command.Parameters.AddWithValue("attributes", attributes);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    public sealed class PerLayerFieldMasks : IFieldMaskSource
    {
        public bool Apply { get; set; } = true;

        public Task<ImmutableArray<string>> ResolveAsync(MetadataV2Object resource, CancellationToken cancellationToken = default)
            => Task.FromResult(!Apply ? ImmutableArray<string>.Empty : resource.Metadata.Name switch
            {
                "Test Layer" => [.. LayerMaskedFields],
                "Related Test Layer 1" => ImmutableArray.Create(RelatedKey),
                "Secondary Related Layer" => ImmutableArray.Create(RelatedMaskedField),
                _ => ImmutableArray<string>.Empty,
            });
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace Honua.Server.Tests.Features.DataEnrichment;

[Collection("Database")]
[Protocol(ProtocolNames.DataEnrichment)]
public sealed class DataEnrichmentEndpointTests : IAsyncLifetime
{
    private const string DatasetKey = "test-boundaries";

    // Containment fixture object ids, outside the seeded ranges.
    private const int PointInsideObjectId = 7701;
    private const int PointOutsideObjectId = 7702;
    private const int PolygonContainerObjectId = 7703;
    private const int GeometryCollectionObjectId = 7710;

    private readonly WebAppFixture _fixture = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Pro)
        .ConfigureWebHost(builder => builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataEnrichment:Datasets:0:Key"] = DatasetKey,
                ["DataEnrichment:Datasets:0:DisplayName"] = "Test Boundaries",
                ["DataEnrichment:Datasets:0:Category"] = "boundary",
                ["DataEnrichment:Datasets:0:LayerId"] = "1",
                ["DataEnrichment:Datasets:0:Predicate"] = "intersects",
            });
        }));

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.EnrichCatalog)]
    [Endpoint("GET /api/enrich/catalog")]
    public async Task Catalog_ListsRegisteredDataset()
    {
        var response = await _fixture.Client.GetAsync("/api/enrich/catalog");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var datasets = doc.RootElement.GetProperty("datasets");
        datasets.GetArrayLength().Should().BeGreaterThan(0);

        var found = false;
        foreach (var dataset in datasets.EnumerateArray()
            .Where(d => string.Equals(d.GetProperty("key").GetString(), DatasetKey, StringComparison.OrdinalIgnoreCase)))
        {
            dataset.GetProperty("category").GetString().Should().Be("boundary");
            dataset.GetProperty("defaultPredicate").GetString().Should().Be("intersects");
            found = true;
        }

        found.Should().BeTrue("the registered enrichment dataset must appear in the catalog");
    }

    [IntegrationTest]
    [Operation(Operations.Enrich)]
    [Endpoint("POST /api/enrich")]
    public async Task Enrich_Intersects_ReturnsSourceFeaturesWithMatchCount()
    {
        var payload = JsonSerializer.Serialize(new
        {
            datasetKey = DatasetKey,
            sourceLayerId = WebAppFixture.TestLayerId,
            predicate = "intersects",
        });

        using var requestContent = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync("/api/enrich", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        root.GetProperty("type").GetString().Should().Be("FeatureCollection");
        root.GetProperty("metadata").GetProperty("operation").GetString().Should().Be("enrich");

        var features = root.GetProperty("features");
        features.GetArrayLength().Should().BeGreaterThan(0);

        foreach (var feature in features.EnumerateArray())
        {
            feature.GetProperty("type").GetString().Should().Be("Feature");
            var props = feature.GetProperty("properties");
            props.TryGetProperty("matchCount", out var matchCount).Should().BeTrue();
            matchCount.GetInt64().Should().BeGreaterOrEqualTo(0);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Enrich)]
    [Endpoint("POST /api/enrich")]
    public async Task Enrich_NumberIsAlsoTheStorageIdOfADisabledLayer_ReadsTheLayerThatWasChecked()
    {
        const int number = 2;
        const long RowOfTheCheckedLayer = 1;
        const long RowOfTheDisabledLayer = 201;
        _fixture.MutateV2Graph(static graph => graph with
        {
            Resources = [.. graph.Resources.Select(static resource => resource.Metadata.Id == "res-layer-2"
                ? resource with { Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Draft } }
                : resource)],
            Publications = [.. graph.Publications.Where(static layer => layer.ResourceId != "res-layer-2")
                .Select(static layer => layer.ResourceId == "res-layer-0" ? layer with { LayerIndex = number } : layer)],
        });
        using var requestContent = new StringContent(
            JsonSerializer.Serialize(new { datasetKey = DatasetKey, sourceLayerId = number, predicate = "intersects" }),
            Encoding.UTF8,
            "application/json");

        using var response = await _fixture.CreateAdminClient().PostAsync("/api/enrich", requestContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        using var document = JsonDocument.Parse(content);
        IndexByObjectId(document.RootElement).Should().ContainKey(RowOfTheCheckedLayer).And.NotContainKey(RowOfTheDisabledLayer);
    }

    [IntegrationTest]
    [Operation(Operations.Enrich)]
    [Endpoint("POST /api/enrich")]
    public async Task Enrich_GeometryCollectionSourceFeature_PreservesGeometriesArray()
    {
        await SeedGeometryCollectionFeatureAsync();

        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                datasetKey = DatasetKey,
                sourceLayerId = WebAppFixture.TestLayerId,
                predicate = "intersects",
                where = "category = 'gc-source'",
            });

            using var requestContent = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await _fixture.Client.PostAsync("/api/enrich", requestContent);
            response.StatusCode.Should().Be(HttpStatusCode.OK);

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var feature = doc.RootElement.GetProperty("features").EnumerateArray().Should().ContainSingle().Subject;
            var geometry = feature.GetProperty("geometry");
            geometry.GetProperty("type").GetString().Should().Be("GeometryCollection");
            geometry.TryGetProperty("geometries", out var geometries).Should().BeTrue();
            geometries.GetArrayLength().Should().Be(2);
            geometries[0].GetProperty("type").GetString().Should().Be("Point");
            geometries[0].GetProperty("coordinates").EnumerateArray().Select(value => value.GetDouble()).Should().Equal(15.2, 15.2);
            geometries[1].GetProperty("type").GetString().Should().Be("LineString");
            geometry.TryGetProperty("coordinates", out _).Should().BeFalse();
        }
        finally
        {
            await _fixture.Postgres.ExecuteAsync(
                $"DELETE FROM features WHERE objectid = {GeometryCollectionObjectId};",
                _fixture.CurrentSchema);
        }
    }

    private Task SeedGeometryCollectionFeatureAsync()
        => _fixture.Postgres.ExecuteAsync(
            $"""
            DELETE FROM features WHERE objectid = {GeometryCollectionObjectId};
            INSERT INTO features (objectid, layer_id, geometry, attributes) VALUES
                ({GeometryCollectionObjectId}, {WebAppFixture.TestLayerId},
                    ST_SetSRID(ST_GeomFromText('GEOMETRYCOLLECTION(POINT(15.2 15.2), LINESTRING(15 15, 15.5 15.5))'), 4326),
                    jsonb_build_object('objectid', {GeometryCollectionObjectId}, 'name', 'gc-feature', 'category', 'gc-source'));
            """,
            _fixture.CurrentSchema);

    [IntegrationTest]
    [Operation(Operations.Enrich)]
    [Endpoint("POST /api/enrich")]
    public async Task Enrich_UnknownDataset_ReturnsNotFound()
    {
        var payload = JsonSerializer.Serialize(new
        {
            datasetKey = "does-not-exist",
            sourceLayerId = WebAppFixture.TestLayerId,
        });

        using var requestContent = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync("/api/enrich", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.Enrich)]
    [Endpoint("POST /api/enrich")]
    public async Task Enrich_PointInPolygonMethod_MatchesOnlySourcePointsInsideTheDatasetPolygon()
    {
        // Asserting only "HTTP 200 and type == FeatureCollection" would pass while
        // the SQL path evaluated ST_Contains(sourcePoint, datasetPolygon) — always
        // false — and synchronous point-in-polygon silently returned zero matches
        // for every caller. The containment direction is proven by the match counts
        // themselves.
        await SeedContainmentFixtureAsync();

        var payload = JsonSerializer.Serialize(new
        {
            datasetKey = DatasetKey,
            sourceLayerId = WebAppFixture.TestLayerId,
            method = "point-in-polygon",
            where = "category = 'pip-source'",
            outputFields = new[] { "description" },
        });

        using var requestContent = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync("/api/enrich", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        doc.RootElement.GetProperty("type").GetString().Should().Be("FeatureCollection");

        var byObjectId = IndexByObjectId(doc.RootElement);
        byObjectId.Should().HaveCount(2, "the where filter narrows the source rows to the two fixture points");

        byObjectId[PointInsideObjectId].GetProperty("matchCount").GetInt64()
            .Should().Be(1, "the source point falls inside the enrichment dataset polygon");
        byObjectId[PointInsideObjectId].GetProperty("description").EnumerateArray()
            .Select(value => value.GetString())
            .Should().BeEquivalentTo(["pip-zone"], "the containing dataset polygon's attributes are carried onto the point");

        byObjectId[PointOutsideObjectId].GetProperty("matchCount").GetInt64()
            .Should().Be(0, "the source point outside the polygon must not be enriched");
    }

    [IntegrationTest]
    [Operation(Operations.Enrich)]
    [Endpoint("POST /api/enrich")]
    public async Task Enrich_WithinMethod_MatchesDatasetFeaturesInsideTheSourcePolygon()
    {
        // The inverse containment direction: `within` is
        // dataset-subject too, so it matches dataset features that sit inside the
        // caller's source geometry. Asserting both directions with the same fixture
        // proves the operands are not simply symmetric.
        await SeedContainmentFixtureAsync();

        using var within = JsonDocument.Parse(await EnrichAsync("within"));
        var withinByObjectId = IndexByObjectId(within.RootElement);
        withinByObjectId.Should().HaveCount(1, "the where filter narrows the source rows to the container polygon");
        withinByObjectId[PolygonContainerObjectId].GetProperty("matchCount").GetInt64()
            .Should().Be(1, "exactly one dataset point sits inside the source polygon");
        withinByObjectId[PolygonContainerObjectId].GetProperty("description").EnumerateArray()
            .Select(value => value.GetString())
            .Should().BeEquivalentTo(["pip-poi"]);

        using var pointInPolygon = JsonDocument.Parse(await EnrichAsync("point-in-polygon"));
        var pipByObjectId = IndexByObjectId(pointInPolygon.RootElement);
        pipByObjectId[PolygonContainerObjectId].GetProperty("matchCount").GetInt64()
            .Should().Be(0, "the dataset point does not contain the source polygon, so the opposite direction finds nothing");

        async Task<string> EnrichAsync(string method)
        {
            var payload = JsonSerializer.Serialize(new
            {
                datasetKey = DatasetKey,
                sourceLayerId = WebAppFixture.TestLayerId,
                method,
                where = "category = 'pip-container'",
                outputFields = new[] { "description" },
            });

            using var requestContent = new StringContent(payload, Encoding.UTF8, "application/json");
            var response = await _fixture.Client.PostAsync("/api/enrich", requestContent);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            return await response.Content.ReadAsStringAsync();
        }
    }

    // Deterministic containment fixture shared by the point-in-polygon / within
    // assertions: two source points (one inside, one outside a dataset polygon) plus
    // a source polygon that contains a dataset point. All coordinates are far away
    // from the seeded features so no seed row can satisfy either predicate.
    private Task SeedContainmentFixtureAsync()
        => _fixture.Postgres.ExecuteAsync(
            $"""
            DELETE FROM features WHERE objectid IN ({PointInsideObjectId}, {PointOutsideObjectId}, {PolygonContainerObjectId}, 7801, 7802);

            INSERT INTO features (objectid, layer_id, geometry, attributes) VALUES
                ({PointInsideObjectId}, {WebAppFixture.TestLayerId}, ST_SetSRID(ST_MakePoint(10.5, 10.5), 4326),
                    jsonb_build_object('objectid', {PointInsideObjectId}, 'name', 'pip-inside', 'category', 'pip-source')),
                ({PointOutsideObjectId}, {WebAppFixture.TestLayerId}, ST_SetSRID(ST_MakePoint(20.5, 20.5), 4326),
                    jsonb_build_object('objectid', {PointOutsideObjectId}, 'name', 'pip-outside', 'category', 'pip-source')),
                ({PolygonContainerObjectId}, {WebAppFixture.TestLayerId},
                    ST_SetSRID(ST_GeomFromText('POLYGON((30 30, 31 30, 31 31, 30 31, 30 30))'), 4326),
                    jsonb_build_object('objectid', {PolygonContainerObjectId}, 'name', 'pip-container', 'category', 'pip-container'));

            INSERT INTO features (objectid, layer_id, geometry, attributes) VALUES
                (7801, 1, ST_SetSRID(ST_GeomFromText('POLYGON((10 10, 11 10, 11 11, 10 11, 10 10))'), 4326),
                    jsonb_build_object('objectid', 7801, 'name', 'pip-zone', 'description', 'pip-zone')),
                (7802, 1, ST_SetSRID(ST_MakePoint(30.5, 30.5), 4326),
                    jsonb_build_object('objectid', 7802, 'name', 'pip-poi', 'description', 'pip-poi'));
            """,
            _fixture.CurrentSchema);

    private static Dictionary<long, JsonElement> IndexByObjectId(JsonElement root)
        => root.GetProperty("features")
            .EnumerateArray()
            .Select(feature => feature.GetProperty("properties"))
            .ToDictionary(properties => properties.GetProperty("objectId").GetInt64(), properties => properties);

    [IntegrationTest]
    [Operation(Operations.Enrich)]
    [Endpoint("POST /api/enrich")]
    public async Task Enrich_WithAggregates_ReturnsAggregateProperty()
    {
        var payload = JsonSerializer.Serialize(new
        {
            datasetKey = DatasetKey,
            sourceLayerId = WebAppFixture.TestLayerId,
            method = "intersects",
            aggregates = new[]
            {
                new { statisticType = "count", onField = "name", outName = "count_name" },
            },
        });

        using var requestContent = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync("/api/enrich", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        var features = doc.RootElement.GetProperty("features");
        features.GetArrayLength().Should().BeGreaterThan(0);
        features.EnumerateArray().First()
            .GetProperty("properties").TryGetProperty("count_name", out _)
            .Should().BeTrue("the aggregate output field must be present on enriched features");
    }

    [IntegrationTest]
    [Operation(Operations.Enrich)]
    [Endpoint("POST /api/enrich")]
    public async Task Enrich_NearestNeighborMethod_ReturnsNotImplemented()
    {
        var payload = JsonSerializer.Serialize(new
        {
            datasetKey = DatasetKey,
            sourceLayerId = WebAppFixture.TestLayerId,
            method = "nearest-neighbor",
        });

        using var requestContent = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync("/api/enrich", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.NotImplemented);
    }

    [IntegrationTest]
    [Operation(Operations.Enrich)]
    [Endpoint("POST /api/enrich")]
    public async Task Enrich_InlineGeoJsonSource_ReturnsNotImplemented()
    {
        var payload = JsonSerializer.Serialize(new
        {
            datasetKey = DatasetKey,
            sourceLayerId = WebAppFixture.TestLayerId,
            features = new { type = "FeatureCollection", features = Array.Empty<object>() },
        });

        using var requestContent = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync("/api/enrich", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.NotImplemented);
    }

    [IntegrationTheory]
    [InlineData("outputFields")]
    [InlineData("attributes")]
    [InlineData("aggregates")]
    [Operation(Operations.Enrich)]
    [Endpoint("POST /api/enrich")]
    public async Task Enrich_HiddenDatasetField_ReturnsBadRequest(string surface)
    {
        var originalFields = _fixture.GetCurrentV2GraphSnapshot().Index.ResourcesByStorageLayerId[1].SchemaFields;
        try
        {
            _fixture.UpdateV2ResourceSchemaField(1, new MetadataV2Field
            {
                Name = "description",
                Type = MetadataV2FieldType.String,
                Nullable = true,
                Hidden = true,
            });

            using var requestContent = new StringContent(
                BuildFieldSurfacePayload(surface, "description"),
                Encoding.UTF8,
                "application/json");
            var response = await _fixture.Client.PostAsync("/api/enrich", requestContent);

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        finally
        {
            _fixture.RestoreV2ResourceSchemaFields(1, originalFields);
        }
    }

    [IntegrationTheory]
    [InlineData("attr-ctrl-lf", "Line 1\nLine 2")]
    [InlineData("attr-ctrl-crlf", "Line 1\r\nX-Injected: true")]
    [InlineData("attr-ctrl-nul", "Null\0Byte")]
    [InlineData("attr-ctrl-tab", "Tab\tValue")]
    [InlineData("attr-ctrl-del", "Del\u007fValue")]
    [Operation(Operations.RegisterEnrichmentDataset)]
    [Endpoint("POST /api/enrich/datasets")]
    public async Task Register_AttributionWithControlCharacters_ReturnsBadRequest(string datasetId, string attribution)
    {
        using var admin = _fixture.CreateAdminClient();
        try
        {
            using var body = BuildDatasetRegistrationBody(datasetId, attribution);
            using var response = await admin.PostAsync("/api/enrich/datasets", body);

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        finally
        {
            await DeleteDatasetAsync(admin, datasetId);
        }
    }

    [IntegrationTest]
    [Operation(Operations.UpdateEnrichmentDataset)]
    [Endpoint("PUT /api/enrich/datasets/{id}")]
    public async Task Update_AttributionWithControlCharacters_ReturnsBadRequest()
    {
        const string datasetId = "attr-update-ctrl";
        using var admin = _fixture.CreateAdminClient();
        try
        {
            using var createBody = BuildDatasetRegistrationBody(datasetId, "Valid Attribution");
            using var created = await admin.PostAsync("/api/enrich/datasets", createBody);
            created.StatusCode.Should().Be(HttpStatusCode.Created);

            using var updateBody = new StringContent(
                JsonSerializer.Serialize(new { attribution = "Line 1\r\nX-Injected: true" }),
                Encoding.UTF8,
                "application/json");
            using var response = await admin.PutAsync($"/api/enrich/datasets/{datasetId}", updateBody);

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        finally
        {
            await DeleteDatasetAsync(admin, datasetId);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Enrich)]
    [Endpoint("POST /api/enrich")]
    public async Task Enrich_NonAsciiAndLegacyControlAttribution_EmitsAsciiSafeHeader()
    {
        const string unicodeDatasetId = "attr-non-ascii";
        const string legacyDatasetId = "attr-legacy-ctrl";
        using var admin = _fixture.CreateAdminClient();
        try
        {
            using var unicodeBody = BuildDatasetRegistrationBody(unicodeDatasetId, "© 2026 Honua — Natural Earth");
            using var unicodeCreated = await admin.PostAsync("/api/enrich/datasets", unicodeBody);
            unicodeCreated.StatusCode.Should().Be(HttpStatusCode.Created);

            var unicodeHeader = await EnrichAndReadAttributionHeaderAsync(unicodeDatasetId);
            AssertPrintableAsciiHeader(unicodeHeader);
            Uri.UnescapeDataString(unicodeHeader).Should().Be("© 2026 Honua — Natural Earth");

            using var legacyBody = BuildDatasetRegistrationBody(legacyDatasetId, "Clean Attribution");
            using var legacyCreated = await admin.PostAsync("/api/enrich/datasets", legacyBody);
            legacyCreated.StatusCode.Should().Be(HttpStatusCode.Created);

            await _fixture.Postgres.ExecuteAsync(
                $"UPDATE honua.enrichment_datasets SET attribution = E'Legacy\\r\\nInjected ©' WHERE id = '{legacyDatasetId}';",
                _fixture.CurrentSchema);

            var legacyHeader = await EnrichAndReadAttributionHeaderAsync(legacyDatasetId);
            AssertPrintableAsciiHeader(legacyHeader);
            legacyHeader.Should().Contain("Legacy");
            legacyHeader.Should().Contain("Injected");
        }
        finally
        {
            await DeleteDatasetAsync(admin, unicodeDatasetId);
            await DeleteDatasetAsync(admin, legacyDatasetId);
        }
    }

    private static async Task DeleteDatasetAsync(HttpClient admin, string datasetId)
    {
        using var response = await admin.DeleteAsync($"/api/enrich/datasets/{datasetId}");
    }

    private async Task<string> EnrichAndReadAttributionHeaderAsync(string datasetId)
    {
        using var requestContent = new StringContent(
            JsonSerializer.Serialize(new
            {
                datasetId,
                sourceLayerId = WebAppFixture.TestLayerId,
                predicate = "intersects",
            }),
            Encoding.UTF8,
            "application/json");
        using var response = await _fixture.Client.PostAsync("/api/enrich", requestContent);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.TryGetValues("X-Honua-Data-Attribution", out var values).Should().BeTrue();
        return values!.Single();
    }

    private static void AssertPrintableAsciiHeader(string headerValue)
    {
        headerValue.Should().NotBeNullOrWhiteSpace();
        headerValue.All(static c => c is >= ' ' and <= '~').Should().BeTrue(
            $"X-Honua-Data-Attribution must contain only printable ASCII characters, but was '{headerValue}'");
    }

    private static StringContent BuildDatasetRegistrationBody(string datasetId, string attribution)
        => new(
            JsonSerializer.Serialize(new
            {
                id = datasetId,
                title = $"Dataset {datasetId}",
                category = "boundary",
                layerId = 1,
                defaultPredicate = "intersects",
                attribution,
                minimumEdition = "Pro",
            }),
            Encoding.UTF8,
            "application/json");

    [IntegrationTheory]
    [InlineData("outputFields")]
    [InlineData("attributes")]
    [InlineData("aggregates")]
    [Operation(Operations.Enrich)]
    [Endpoint("POST /api/enrich")]
    public async Task Enrich_UnknownDatasetField_ReturnsSameBadRequestAsHiddenField(string surface)
    {
        const string unknownField = "popluation";
        const string hiddenField = "description";
        var originalFields = _fixture.GetCurrentV2GraphSnapshot().Index.ResourcesByStorageLayerId[1].SchemaFields;
        try
        {
            _fixture.UpdateV2ResourceSchemaField(1, new MetadataV2Field
            {
                Name = hiddenField,
                Type = MetadataV2FieldType.String,
                Nullable = true,
                Hidden = true,
            });

            var (unknownStatus, unknownTitle, unknownDetail) = await PostEnrichErrorAsync(surface, unknownField);
            var (hiddenStatus, hiddenTitle, hiddenDetail) = await PostEnrichErrorAsync(surface, hiddenField);

            unknownStatus.Should().Be(HttpStatusCode.BadRequest);
            hiddenStatus.Should().Be(HttpStatusCode.BadRequest);
            unknownTitle.Should().Be(hiddenTitle);
            unknownDetail.Replace(unknownField, "<field>", StringComparison.Ordinal)
                .Should().Be(hiddenDetail.Replace(hiddenField, "<field>", StringComparison.Ordinal));
        }
        finally
        {
            _fixture.RestoreV2ResourceSchemaFields(1, originalFields);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Enrich)]
    [Endpoint("POST /api/enrich")]
    public async Task Enrich_ObjectIdField_IsAllowedInAggregates()
    {
        var payload = JsonSerializer.Serialize(new
        {
            datasetKey = DatasetKey,
            sourceLayerId = WebAppFixture.TestLayerId,
            aggregates = new[] { new { statisticType = "count", onField = "objectid", outName = "cnt_oid" } },
        });

        using var requestContent = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await _fixture.Client.PostAsync("/api/enrich", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTheory]
    [InlineData("outputFields", "objectid")]
    [InlineData("attributes", "objectid")]
    [InlineData("outputFields", "matchCount")]
    [InlineData("attributes", "geometry")]
    [InlineData("outputFields", "attributes")]
    [Operation(Operations.Enrich)]
    [Endpoint("POST /api/enrich")]
    public async Task Enrich_CarriedFieldNamedLikeAnOutputField_IsRefusedInsteadOfReplacingIt(string surface, string fieldName)
    {
        var (statusCode, _, detail) = await PostEnrichErrorAsync(surface, fieldName);

        statusCode.Should().Be(HttpStatusCode.BadRequest);
        detail.Should().Contain($"Invalid {surface}").And.Contain("collides with a reserved enrichment output field");
    }

    [IntegrationTheory]
    [InlineData("objectId")]
    [InlineData("MATCHCOUNT")]
    [InlineData("attributes")]
    [InlineData(" geometry ")]
    [Operation(Operations.Enrich)]
    [Endpoint("POST /api/enrich")]
    public async Task Enrich_AggregateNamedLikeAnOutputField_IsRefusedInsteadOfReplacingIt(string outName)
    {
        var payload = JsonSerializer.Serialize(new
        {
            datasetKey = DatasetKey,
            sourceLayerId = WebAppFixture.TestLayerId,
            aggregates = new[] { new { statisticType = "count", onField = "objectid", outName } },
        });
        using var requestContent = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await _fixture.Client.PostAsync("/api/enrich", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("collides with a reserved enrichment output field");
    }

    private async Task<(HttpStatusCode StatusCode, string Title, string Detail)> PostEnrichErrorAsync(
        string surface,
        string fieldName)
    {
        using var requestContent = new StringContent(
            BuildFieldSurfacePayload(surface, fieldName),
            Encoding.UTF8,
            "application/json");
        using var response = await _fixture.Client.PostAsync("/api/enrich", requestContent);
        var body = await response.Content.ReadAsStringAsync();
        if (response.StatusCode != HttpStatusCode.BadRequest)
        {
            return (response.StatusCode, string.Empty, body);
        }

        using var doc = JsonDocument.Parse(body);
        var title = doc.RootElement.TryGetProperty("title", out var titleEl) ? titleEl.GetString() ?? string.Empty : string.Empty;
        var detail = doc.RootElement.TryGetProperty("detail", out var detailEl) ? detailEl.GetString() ?? string.Empty : string.Empty;
        return (response.StatusCode, title, detail);
    }

    private static string BuildFieldSurfacePayload(string surface, string fieldName)
        => surface switch
        {
            "outputFields" => JsonSerializer.Serialize(new
            {
                datasetKey = DatasetKey,
                sourceLayerId = WebAppFixture.TestLayerId,
                outputFields = new[] { fieldName },
            }),
            "attributes" => JsonSerializer.Serialize(new
            {
                datasetKey = DatasetKey,
                sourceLayerId = WebAppFixture.TestLayerId,
                attributes = new[] { fieldName },
            }),
            _ => JsonSerializer.Serialize(new
            {
                datasetKey = DatasetKey,
                sourceLayerId = WebAppFixture.TestLayerId,
                aggregates = new[] { new { statisticType = "count", onField = fieldName, outName = "cnt" } },
            }),
        };
}

[Collection("Database")]
[Protocol(ProtocolNames.DataEnrichment)]
public sealed class DataEnrichmentSyncLimitTests : IAsyncLifetime
{
    private const string DatasetKey = "test-boundaries";

    private readonly WebAppFixture _fixture = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Pro)
        .ConfigureWebHost(builder => builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataEnrichment:Datasets:0:Key"] = DatasetKey,
                ["DataEnrichment:Datasets:0:LayerId"] = "1",
                ["DataEnrichment:Datasets:0:Predicate"] = "intersects",
                ["Limits:Analytics:MaxInputFeatures"] = "1",
            });
        }));

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Enrich)]
    [Endpoint("POST /api/enrich")]
    public async Task Enrich_OverLimit_ReturnsPayloadTooLarge()
    {
        var payload = JsonSerializer.Serialize(new
        {
            datasetKey = DatasetKey,
            sourceLayerId = WebAppFixture.TestLayerId,
            method = "intersects",
        });

        using var requestContent = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync("/api/enrich", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }
}

[Collection("Database")]
[Protocol(ProtocolNames.DataEnrichment)]
public sealed class DataEnrichmentEditionGateTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Community);

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.EnrichCatalog)]
    [Endpoint("GET /api/enrich/catalog")]
    public async Task Catalog_CommunityEdition_ReturnsPaymentRequired()
    {
        var response = await _fixture.Client.GetAsync("/api/enrich/catalog");
        response.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
    }

    [IntegrationTest]
    [Operation(Operations.Enrich)]
    [Endpoint("POST /api/enrich")]
    public async Task Enrich_CommunityEdition_ReturnsPaymentRequired()
    {
        var payload = JsonSerializer.Serialize(new { datasetKey = "x", sourceLayerId = 0 });
        using var requestContent = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync("/api/enrich", requestContent);
        response.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
    }

    [IntegrationTest]
    [Operation(Operations.ListEnrichmentDatasets)]
    [Endpoint("GET /api/enrich/datasets")]
    public async Task ListDatasets_CommunityEdition_ReturnsPaymentRequired()
    {
        var response = await _fixture.Client.GetAsync("/api/enrich/datasets");
        response.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
    }

    [IntegrationTest]
    [Operation(Operations.GetEnrichmentDataset)]
    [Endpoint("GET /api/enrich/datasets/{id}")]
    public async Task GetDataset_CommunityEdition_ReturnsPaymentRequired()
    {
        var response = await _fixture.Client.GetAsync("/api/enrich/datasets/any");
        response.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
    }

    [IntegrationTest]
    [Operation(Operations.RegisterEnrichmentDataset)]
    [Endpoint("POST /api/enrich/datasets")]
    public async Task RegisterDataset_CommunityEdition_ReturnsPaymentRequired()
    {
        using var admin = _fixture.CreateAdminClient();
        using var body = DatasetBody();
        var response = await admin.PostAsync("/api/enrich/datasets", body);
        response.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
    }

    [IntegrationTest]
    [Operation(Operations.UpdateEnrichmentDataset)]
    [Endpoint("PUT /api/enrich/datasets/{id}")]
    public async Task UpdateDataset_CommunityEdition_ReturnsPaymentRequired()
    {
        using var admin = _fixture.CreateAdminClient();
        using var body = DatasetBody();
        var response = await admin.PutAsync("/api/enrich/datasets/community-ok", body);
        response.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
    }

    [IntegrationTest]
    [Operation(Operations.DeregisterEnrichmentDataset)]
    [Endpoint("DELETE /api/enrich/datasets/{id}")]
    public async Task DeregisterDataset_CommunityEdition_ReturnsPaymentRequired()
    {
        using var admin = _fixture.CreateAdminClient();
        var response = await admin.DeleteAsync("/api/enrich/datasets/community-ok");
        response.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
    }

    private static StringContent DatasetBody()
        => new(
            JsonSerializer.Serialize(new
            {
                id = "community-ok",
                title = "Community OK",
                category = "boundary",
                layerId = 1,
                minimumEdition = "Community",
            }),
            Encoding.UTF8,
            "application/json");
}

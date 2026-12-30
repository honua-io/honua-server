// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.IO.Pipelines;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Services;
using Honua.TestKit.Attributes;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services;

public sealed partial class QueryFormatterTests
{
    private static readonly string[] IdGeoJsonProperties = ["id", "name", "distance"];
    private static readonly string[] DeclaredIdGeoJsonProperties = ["id", "objectid", "name", "distance"];

    [UnitTest]
    public void MapGeometryType_OmitsTypesThatAreNotLayerTokens()
    {
        QueryFormatter.MapGeometryType(MetadataV2GeometryType.Point).Should().Be("esriGeometryPoint");
        QueryFormatter.MapGeometryType(MetadataV2GeometryType.MultiLineString).Should().Be("esriGeometryPolyline");
        QueryFormatter.MapGeometryType(MetadataV2GeometryType.MultiPolygon).Should().Be("esriGeometryPolygon");
        QueryFormatter.MapGeometryType(MetadataV2GeometryType.MultiPoint).Should().Be("esriGeometryMultipoint");

        QueryFormatter.MapGeometryType(MetadataV2GeometryType.None).Should().BeNull();
        QueryFormatter.MapGeometryType(MetadataV2GeometryType.Mixed).Should().BeNull();
        QueryFormatter.MapGeometryType(MetadataV2GeometryType.GeometryCollection).Should().BeNull();
    }

    [UnitTest]
    public async Task FormatQueryResultAsync_Parquet_UsesConfiguredByteBudget()
    {
        var options = Options.Create(new LimitsOptions
        {
            GeoParquet = new GeoParquetLimits { MaxEstimatedInputBytes = 256 }
        });
        var formatter = new QueryFormatter(options, new PbfQueryFormatter(options), NullLogger<QueryFormatter>.Instance);
        var feature = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", new string('x', 100)));
        var act = async () => await formatter.FormatQueryResultAsync(
            QueryResult<Feature>.Create(1, [feature]), CreatePointLayer(),
            format: "parquet", returnGeometry: false, outputSrid: 4326, returnZ: false, returnM: false,
            geometryPrecision: null, maxAllowableOffset: null);
        await act.Should().ThrowAsync<GeoParquetLimitExceededException>();
    }

    [UnitTest]
    public async Task FormatQueryResultAsync_Parquet_IgnoresArtifactLayoutOnTheSharedLimits()
    {
        var options = Options.Create(new LimitsOptions
        {
            GeoParquet = new GeoParquetLimits
            {
                MaxResponseBytes = 32,
                MaxArtifactBytes = 8 * 1024 * 1024,
                RowsPerRowGroup = 16_384,
                OrderByBboxHilbert = true,
                CompressWithZstd = true,
            }
        });
        var formatter = new QueryFormatter(options, new PbfQueryFormatter(options), NullLogger<QueryFormatter>.Instance);
        var feature = Feature.Create(1, new WKBWriter().Write(new Point(1, 2)), ImmutableDictionary<string, object?>.Empty);
        var act = async () => await formatter.FormatQueryResultAsync(
            QueryResult<Feature>.Create(1, [feature]), CreatePointLayer(),
            format: "parquet", returnGeometry: true, outputSrid: 4326, returnZ: false, returnM: false,
            geometryPrecision: null, maxAllowableOffset: null);

        await act.Should().ThrowAsync<GeoParquetLimitExceededException>();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FormatQueryResultAsync_RuntimeBigInteger_UsesGsrTypeAndPreservesValue(bool nonNegative)
    {
        var limitsOptions = Options.Create(new LimitsOptions());
        var formatter = new QueryFormatter(limitsOptions, new PbfQueryFormatter(limitsOptions),
            NullLogger<QueryFormatter>.Instance);
        object value = nonNegative ? (object)9007199254740991UL : -9007199254740991L;
        var feature = Feature.Create(42, geometry: null,
            ImmutableDictionary<string, object?>.Empty.Add("large_int", value));

        var (response, contentType) = await formatter.FormatQueryResultAsync(
            QueryResult<Feature>.Create(1, [feature]), CreatePointLayer(),
            format: "json", returnGeometry: false, outputSrid: null, returnZ: false, returnM: false,
            geometryPrecision: null, maxAllowableOffset: null);

        contentType.Should().Be("application/json");
        var result = response.Should().BeOfType<QueryResponse>().Subject;
        result.Fields.Should().Contain(field => field.Name == "large_int" && field.Type == "esriFieldTypeBigInteger");
        result.Fields.Should().Contain(field => field.Name == "objectid" && field.Type == "esriFieldTypeOID");
        result.Features.Should().ContainSingle().Subject.Attributes.Should().Contain("large_int", value);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task FormatQueryResultAsync_WithOutputSrid_SetsTopLevelSpatialReferenceOnly()
    {
        var limitsOptions = Options.Create(new LimitsOptions());
        var formatter = new QueryFormatter(
            limitsOptions,
            new PbfQueryFormatter(limitsOptions),
            NullLogger<QueryFormatter>.Instance);

        var result = QueryResult<Feature>.Create(
            1,
            [
                Feature.Create(
                    1,
                    CreatePointGeometry(1, 2, 4326),
                    ImmutableDictionary<string, object?>.Empty.Add("name", "alpha"))
            ]);

        var (response, contentType) = await formatter.FormatQueryResultAsync(
            result,
            CreatePointLayer(),
            format: "json",
            returnGeometry: true,
            outputSrid: 3857,
            returnZ: true,
            returnM: true,
            geometryPrecision: null,
            maxAllowableOffset: null);

        contentType.Should().Be("application/json");
        var queryResponse = response.Should().BeOfType<QueryResponse>().Subject;
        queryResponse.SpatialReference?.Wkid.Should().Be(3857);
        queryResponse.Features.Should().HaveCount(1);
        queryResponse.Features[0].Geometry?.SpatialReference.Should().BeNull();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task FormatQueryResultAsync_WithJsonReturnCentroid_OnPolygonLayer_EmitsCentroidWithoutGeometry()
    {
        var limitsOptions = Options.Create(new LimitsOptions());
        var formatter = new QueryFormatter(
            limitsOptions,
            new PbfQueryFormatter(limitsOptions),
            NullLogger<QueryFormatter>.Instance);

        var result = QueryResult<Feature>.Create(
            1,
            [
                Feature.Create(
                    1,
                    CreatePolygonGeometry(),
                    ImmutableDictionary<string, object?>.Empty.Add("name", "parcel"))
            ]);

        var (response, contentType) = await formatter.FormatQueryResultAsync(
            result,
            CreatePolygonLayer(),
            format: "json",
            returnGeometry: false,
            outputSrid: null,
            returnZ: true,
            returnM: true,
            geometryPrecision: null,
            maxAllowableOffset: null,
            returnCentroid: true);

        contentType.Should().Be("application/json");
        var queryResponse = response.Should().BeOfType<QueryResponse>().Subject;
        var feature = queryResponse.Features.Should().ContainSingle().Subject;
        feature.Geometry.Should().BeNull();
        feature.Centroid.Should().NotBeNull();
        feature.Centroid!.X.Should().BeApproximately(0.5, 0.0001);
        feature.Centroid.Y.Should().BeApproximately(0.5, 0.0001);

        var json = JsonSerializer.Serialize(feature, FeatureServerJsonContext.Default.GeoServicesFeature);
        json.Should().Contain("\"centroid\"");
        json.Should().NotContain("\"geometry\"");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task FormatQueryResultAsync_WithGeoJson_UsesSharedIdAndPropertyProjection()
    {
        var limitsOptions = Options.Create(new LimitsOptions());
        var formatter = new QueryFormatter(
            limitsOptions,
            new PbfQueryFormatter(limitsOptions),
            NullLogger<QueryFormatter>.Instance);

        var feature = Feature.Create(
            42,
            geometry: null,
            new Dictionary<string, object?>
            {
                ["name"] = "alpha",
                ["distance"] = 12.5
            }.ToImmutableDictionary());

        var (response, contentType) = await formatter.FormatQueryResultAsync(
            QueryResult<Feature>.Create(1, [feature]),
            CreatePointLayer(),
            format: "geojson",
            returnGeometry: false,
            outputSrid: null,
            returnZ: false,
            returnM: false,
            geometryPrecision: null,
            maxAllowableOffset: null,
            outFields: ["distance"]);

        contentType.Should().Be("application/geo+json");
        var geoJson = response.Should().BeOfType<GeoJsonFeatureSet>().Subject;
        geoJson.Features.Should().HaveCount(1);
        geoJson.Features[0].Id.Should().Be(42L);
        geoJson.Features[0].Properties.Should().Contain("objectid", 42L);
        geoJson.Features[0].Properties.Should().Contain("distance", 12.5);
        geoJson.Features[0].Properties.Should().NotContainKey("name");
        geoJson.Features[0].Properties.Should().NotContainKey("OBJECTID");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task FormatQueryResultAsync_WithGeoJson_AllFields_PreservesObjectIdAlias()
    {
        var limitsOptions = Options.Create(new LimitsOptions());
        var formatter = new QueryFormatter(
            limitsOptions,
            new PbfQueryFormatter(limitsOptions),
            NullLogger<QueryFormatter>.Instance);

        var feature = Feature.Create(
            42,
            geometry: null,
            new Dictionary<string, object?>
            {
                ["name"] = "alpha"
            }.ToImmutableDictionary());

        var (response, contentType) = await formatter.FormatQueryResultAsync(
            QueryResult<Feature>.Create(1, [feature]),
            CreatePointLayer(),
            format: "geojson",
            returnGeometry: false,
            outputSrid: null,
            returnZ: false,
            returnM: false,
            geometryPrecision: null,
            maxAllowableOffset: null);

        contentType.Should().Be("application/geo+json");
        var geoJson = response.Should().BeOfType<GeoJsonFeatureSet>().Subject;
        geoJson.Features.Should().HaveCount(1);
        geoJson.Features[0].Id.Should().Be(42L);
        geoJson.Features[0].Properties.Should().Contain("objectid", 42L);
        // GeoJSON properties mirror the f=json attributes (lowercase objectid only);
        // the synthetic uppercase OBJECTID alias is intentionally suppressed.
        geoJson.Features[0].Properties.Should().NotContainKey("OBJECTID");
        geoJson.Features[0].Properties.Should().Contain("name", "alpha");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(false, "objectid", false)]
    [InlineData(true, "objectid", false)]
    [InlineData(false, "ObjectId", false)]
    [InlineData(true, "ObjectId", false)]
    [InlineData(false, "objectid", true)]
    [InlineData(true, "objectid", true)]
    public async Task GeoJson_IdBackedLayer_OnlyIncludesDeclaredObjectIdAttribute(
        bool streaming, string attributeName, bool declared)
    {
        var resource = declared ? CreateStringIdPointLayer() : CreateIdBackedPointLayer();
        var feature = Feature.Create(42, geometry: null,
            new Dictionary<string, object?>
            {
                ["id"] = declared ? "external-id" : 42L,
                [attributeName] = 99L,
                ["name"] = "alpha",
                ["distance"] = 12.5
            }.ToImmutableDictionary());

        var json = await SerializeGeoJsonAsync(feature, resource, streaming);
        using var document = JsonDocument.Parse(json);
        var result = document.RootElement.GetProperty("features")[0];
        var properties = result.GetProperty("properties");
        properties.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo(
            declared ? DeclaredIdGeoJsonProperties : IdGeoJsonProperties);
        properties.GetProperty("name").GetString().Should().Be("alpha");
        properties.GetProperty("distance").GetDouble().Should().Be(12.5);
        if (declared)
        {
            result.GetProperty("id").GetString().Should().Be("external-id");
            properties.GetProperty("objectid").GetInt64().Should().Be(99);
        }
        else
        {
            result.GetProperty("id").GetInt64().Should().Be(42);
            properties.GetProperty("id").GetInt64().Should().Be(42);
        }
    }

    private static async Task<string> SerializeGeoJsonAsync(
        Feature feature, MetadataV2Object resource, bool streaming)
    {
        var limitsOptions = Options.Create(new LimitsOptions());
        if (streaming)
        {
            using var stream = new MemoryStream();
            var writer = PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true));
            await new StreamingQueryFormatter(limitsOptions).StreamAsGeoJsonAsync(
                Features(), resource, returnGeometry: false, returnZ: false, returnM: false,
                geometryPrecision: null, maxAllowableOffset: null, outFields: ["*"],
                hasMoreResults: false, outputStream: writer);
            await writer.CompleteAsync();
            return System.Text.Encoding.UTF8.GetString(stream.ToArray());
        }

        var formatter = new QueryFormatter(limitsOptions, new PbfQueryFormatter(limitsOptions),
            NullLogger<QueryFormatter>.Instance);
        var (response, _) = await formatter.FormatQueryResultAsync(
            QueryResult<Feature>.Create(1, [feature]), resource, format: "geojson",
            returnGeometry: false, outputSrid: null, returnZ: false, returnM: false,
            geometryPrecision: null, maxAllowableOffset: null, outFields: ["*"]);
        return JsonSerializer.Serialize(response, FeatureServerJsonContext.Default.GeoJsonFeatureSet);

        async IAsyncEnumerable<Feature> Features()
        {
            yield return feature;
            await Task.CompletedTask;
        }
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task FormatQueryResultAsync_WithJson_AllFields_PreservesObjectIdAlias()
    {
        var limitsOptions = Options.Create(new LimitsOptions());
        var formatter = new QueryFormatter(
            limitsOptions,
            new PbfQueryFormatter(limitsOptions),
            NullLogger<QueryFormatter>.Instance);

        var feature = Feature.Create(
            42,
            geometry: null,
            new Dictionary<string, object?>
            {
                ["name"] = "alpha"
            }.ToImmutableDictionary());

        var (response, contentType) = await formatter.FormatQueryResultAsync(
            QueryResult<Feature>.Create(1, [feature]),
            CreatePointLayer(),
            format: "json",
            returnGeometry: false,
            outputSrid: null,
            returnZ: false,
            returnM: false,
            geometryPrecision: null,
            maxAllowableOffset: null);

        contentType.Should().Be("application/json");
        var queryResponse = response.Should().BeOfType<QueryResponse>().Subject;
        queryResponse.Features.Should().HaveCount(1);
        queryResponse.Features[0].Attributes.Should().Contain("objectid", 42L);
        queryResponse.Features[0].Attributes.Should().Contain("OBJECTID", 42L);
        queryResponse.Features[0].Attributes.Should().Contain("name", "alpha");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task FormatQueryResultAsync_WithDeclaredField_IncludesInJsonAndGeoJson()
    {
        var limitsOptions = Options.Create(new LimitsOptions());
        var formatter = new QueryFormatter(
            limitsOptions,
            new PbfQueryFormatter(limitsOptions),
            NullLogger<QueryFormatter>.Instance);

        var feature = Feature.Create(
            42,
            geometry: null,
            new Dictionary<string, object?>
            {
                ["objectid"] = 42L,
                ["name"] = "alpha",
                ["secret"] = "hidden"
            }.ToImmutableDictionary());
        var resource = CreatePointResourceWithExtraField();

        var (jsonResponse, jsonContentType) = await formatter.FormatQueryResultAsync(
            QueryResult<Feature>.Create(1, [feature]),
            resource,
            format: "json",
            returnGeometry: false,
            outputSrid: null,
            returnZ: false,
            returnM: false,
            geometryPrecision: null,
            maxAllowableOffset: null);

        jsonContentType.Should().Be("application/json");
        var queryResponse = jsonResponse.Should().BeOfType<QueryResponse>().Subject;
        queryResponse.Fields.Should().Contain(field => field.Name == "secret");
        queryResponse.Features.Should().ContainSingle();
        queryResponse.Features[0].Attributes.Should().Contain("secret", "hidden");

        var (geoJsonResponse, geoJsonContentType) = await formatter.FormatQueryResultAsync(
            QueryResult<Feature>.Create(1, [feature]),
            resource,
            format: "geojson",
            returnGeometry: false,
            outputSrid: null,
            returnZ: false,
            returnM: false,
            geometryPrecision: null,
            maxAllowableOffset: null);

        geoJsonContentType.Should().Be("application/geo+json");
        var geoJson = geoJsonResponse.Should().BeOfType<GeoJsonFeatureSet>().Subject;
        geoJson.Features.Should().ContainSingle();
        geoJson.Features[0].Properties.Should().Contain("secret", "hidden");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task FormatQueryResultAsync_WithGeoJsonAndMeasuredGeometry_DropsMOrdinate()
    {
        var limitsOptions = Options.Create(new LimitsOptions());
        var formatter = new QueryFormatter(
            limitsOptions,
            new PbfQueryFormatter(limitsOptions),
            NullLogger<QueryFormatter>.Instance);

        var result = QueryResult<Feature>.Create(
            1,
            [
                Feature.Create(
                    1,
                    CreateMeasuredPointGeometry(1, 2, 3, 4),
                    ImmutableDictionary<string, object?>.Empty.Add("name", "alpha"))
            ]);

        var (response, contentType) = await formatter.FormatQueryResultAsync(
            result,
            CreatePointLayer(),
            format: "geojson",
            returnGeometry: true,
            outputSrid: null,
            returnZ: true,
            returnM: true,
            geometryPrecision: null,
            maxAllowableOffset: null);

        contentType.Should().Be("application/geo+json");

        var json = JsonSerializer.Serialize(
            response,
            FeatureServerJsonContext.Default.GeoJsonFeatureSet);
        using var document = JsonDocument.Parse(json);
        var coordinates = document.RootElement.GetProperty("features")[0].GetProperty("geometry").GetProperty("coordinates");

        coordinates.GetArrayLength().Should().Be(3);
        coordinates[0].GetDouble().Should().Be(1);
        coordinates[1].GetDouble().Should().Be(2);
        coordinates[2].GetDouble().Should().Be(3);
    }

    [UnitTest]
    public async Task StreamAsGeoJsonAsync_WithZEnabledLayerAndReturnZFalse_PreservesZOrdinates()
    {
        var limitsOptions = Options.Create(new LimitsOptions());
        var resource = CreatePointLayer() with { Display = new MetadataV2ObjectDisplay { HasZ = true } };
        var feature = Feature.Create(
            1,
            CreateMeasuredPointGeometry(1, 2, 3, 4),
            ImmutableDictionary<string, object?>.Empty.Add("name", "alpha"));

        var formatter = new QueryFormatter(limitsOptions, new PbfQueryFormatter(limitsOptions), NullLogger<QueryFormatter>.Instance);
        var (materializedResponse, _) = await formatter.FormatQueryResultAsync(
            QueryResult<Feature>.Create(1, [feature]), resource, format: "geojson", returnGeometry: true,
            outputSrid: null, returnZ: false, returnM: false, geometryPrecision: null, maxAllowableOffset: null);

        using var stream = new MemoryStream();
        var writer = PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true));
        await new StreamingQueryFormatter(limitsOptions).StreamAsGeoJsonAsync(
            SingleFeatureStream(feature), resource, returnGeometry: true, returnZ: false, returnM: false,
            geometryPrecision: null, maxAllowableOffset: null, outFields: null, hasMoreResults: false, outputStream: writer);
        await writer.CompleteAsync();

        var materializedCoords = ReadFirstFeatureCoordinates(
            JsonSerializer.Serialize(materializedResponse, FeatureServerJsonContext.Default.GeoJsonFeatureSet));
        var streamedCoords = ReadFirstFeatureCoordinates(System.Text.Encoding.UTF8.GetString(stream.ToArray()));

        materializedCoords.Should().Equal(1, 2, 3);
        streamedCoords.Should().Equal(1, 2, 3);

        static async IAsyncEnumerable<Feature> SingleFeatureStream(Feature item)
        {
            yield return item;
            await Task.CompletedTask;
        }
    }

    private static double[] ReadFirstFeatureCoordinates(string geoJson)
    {
        using var document = JsonDocument.Parse(geoJson);
        return document.RootElement.GetProperty("features")[0]
            .GetProperty("geometry").GetProperty("coordinates")
            .EnumerateArray().Select(item => item.GetDouble()).ToArray();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task FormatQueryResultAsync_WithJson_OmitsNullExtentAndFalseDimensionFlags()
    {
        var limitsOptions = Options.Create(new LimitsOptions());
        var formatter = new QueryFormatter(
            limitsOptions,
            new PbfQueryFormatter(limitsOptions),
            NullLogger<QueryFormatter>.Instance);

        var result = QueryResult<Feature>.Create(
            1,
            [
                Feature.Create(
                    1,
                    CreatePointGeometry(1, 2, 4326),
                    ImmutableDictionary<string, object?>.Empty.Add("name", "alpha"))
            ]);

        var (response, contentType) = await formatter.FormatQueryResultAsync(
            result,
            CreatePointLayer(),
            format: "json",
            returnGeometry: true,
            outputSrid: 4326,
            returnZ: true,
            returnM: true,
            geometryPrecision: null,
            maxAllowableOffset: null);

        contentType.Should().Be("application/json");

        var json = JsonSerializer.Serialize(
            response,
            FeatureServerJsonContext.Default.QueryResponse);

        using var document = JsonDocument.Parse(json);
        document.RootElement.TryGetProperty("extent", out _).Should().BeFalse();
        document.RootElement.TryGetProperty("hasZ", out _).Should().BeFalse();
        document.RootElement.TryGetProperty("hasM", out _).Should().BeFalse();
        var geometry = document.RootElement.GetProperty("features")[0].GetProperty("geometry");
        geometry.TryGetProperty("hasZ", out _).Should().BeFalse();
        geometry.TryGetProperty("hasM", out _).Should().BeFalse();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task FormatQueryResultAsync_WithJson_PointPrecision_RoundsCoordinates()
    {
        var limitsOptions = Options.Create(new LimitsOptions());
        var formatter = new QueryFormatter(
            limitsOptions,
            new PbfQueryFormatter(limitsOptions),
            NullLogger<QueryFormatter>.Instance);

        var result = QueryResult<Feature>.Create(
            1,
            [
                Feature.Create(
                    1,
                    CreatePointGeometry(1.1234567, 2.7654321, 4326),
                    ImmutableDictionary<string, object?>.Empty.Add("name", "alpha"))
            ]);

        var (response, contentType) = await formatter.FormatQueryResultAsync(
            result,
            CreatePointLayer(),
            format: "json",
            returnGeometry: true,
            outputSrid: 4326,
            returnZ: true,
            returnM: true,
            geometryPrecision: 2,
            maxAllowableOffset: null);

        contentType.Should().Be("application/json");
        var queryResponse = response.Should().BeOfType<QueryResponse>().Subject;
        queryResponse.Features.Should().HaveCount(1);
        queryResponse.Features[0].Geometry!.X.Should().Be(1.12);
        queryResponse.Features[0].Geometry!.Y.Should().Be(2.77);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task FormatQueryResultAsync_WithJson_ExcludesUndeclaredAttributes()
    {
        var limitsOptions = Options.Create(new LimitsOptions());
        var formatter = new QueryFormatter(
            limitsOptions,
            new PbfQueryFormatter(limitsOptions),
            NullLogger<QueryFormatter>.Instance);

        var feature = Feature.Create(
            42,
            geometry: null,
            new Dictionary<string, object?>
            {
                ["id"] = 42L,
                ["name"] = "alpha",
                ["objectid"] = 999L
            }.ToImmutableDictionary());

        var (response, contentType) = await formatter.FormatQueryResultAsync(
            QueryResult<Feature>.Create(1, [feature]),
            CreateIdBackedPointLayer(),
            format: "json",
            returnGeometry: false,
            outputSrid: null,
            returnZ: false,
            returnM: false,
            geometryPrecision: null,
            maxAllowableOffset: null);

        contentType.Should().Be("application/json");
        var queryResponse = response.Should().BeOfType<QueryResponse>().Subject;
        var attributes = queryResponse.Features.Should().ContainSingle().Subject.Attributes;
        attributes.Should().Contain("id", 42L);
        attributes.Should().Contain("name", "alpha");
        attributes.Should().NotContainKey("objectid");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task FormatQueryResultAsync_WithJsonAndProjectedFields_PreservesPublicObjectId()
    {
        var limitsOptions = Options.Create(new LimitsOptions());
        var formatter = new QueryFormatter(
            limitsOptions,
            new PbfQueryFormatter(limitsOptions),
            NullLogger<QueryFormatter>.Instance);

        var feature = Feature.Create(
            42,
            geometry: null,
            new Dictionary<string, object?>
            {
                ["id"] = 101L,
                ["name"] = "alpha"
            }.ToImmutableDictionary());

        var (response, contentType) = await formatter.FormatQueryResultAsync(
            QueryResult<Feature>.Create(1, [feature]),
            CreateIdBackedPointLayer(),
            format: "json",
            returnGeometry: false,
            outputSrid: null,
            returnZ: false,
            returnM: false,
            geometryPrecision: null,
            maxAllowableOffset: null,
            outFields: ["name"]);

        contentType.Should().Be("application/json");
        var queryResponse = response.Should().BeOfType<QueryResponse>().Subject;
        queryResponse.ObjectIdFieldName.Should().Be("id");
        var attributes = queryResponse.Features.Should().ContainSingle().Subject.Attributes;
        attributes.Should().Contain("id", 101L);
        attributes.Should().Contain("name", "alpha");
        attributes.Should().NotContainKey("objectid");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task FormatQueryResultAsync_WithJsonAndMismatchedOutFieldCase_ProjectsStoredName()
    {
        var limitsOptions = Options.Create(new LimitsOptions());
        var formatter = new QueryFormatter(
            limitsOptions,
            new PbfQueryFormatter(limitsOptions),
            NullLogger<QueryFormatter>.Instance);

        var feature = Feature.Create(
            42,
            geometry: null,
            new Dictionary<string, object?>
            {
                ["id"] = 101L,
                ["name"] = "alpha"
            }.ToImmutableDictionary());

        var (response, _) = await formatter.FormatQueryResultAsync(
            QueryResult<Feature>.Create(1, [feature]),
            CreateIdBackedPointLayer(),
            format: "json",
            returnGeometry: false,
            outputSrid: null,
            returnZ: false,
            returnM: false,
            geometryPrecision: null,
            maxAllowableOffset: null,
            outFields: ["Name"]);

        var queryResponse = response.Should().BeOfType<QueryResponse>().Subject;
        var attributes = queryResponse.Features.Should().ContainSingle().Subject.Attributes;
        attributes.Should().Contain("name", "alpha");
        // The response dictionary compares keys without case, so the stored spelling
        // has to be read off the key itself.
        attributes.Keys.Single(key => key.Equals("name", StringComparison.OrdinalIgnoreCase)).Should().Be("name");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task FormatQueryResultAsync_WithJson_StringIdAndNumericObjectId_UsesObjectIdField()
    {
        var limitsOptions = Options.Create(new LimitsOptions());
        var formatter = new QueryFormatter(
            limitsOptions,
            new PbfQueryFormatter(limitsOptions),
            NullLogger<QueryFormatter>.Instance);

        var feature = Feature.Create(
            42,
            geometry: null,
            new Dictionary<string, object?>
            {
                ["id"] = "alpha-1",
                ["objectid"] = 42L,
                ["name"] = "alpha"
            }.ToImmutableDictionary());

        var (response, contentType) = await formatter.FormatQueryResultAsync(
            QueryResult<Feature>.Create(1, [feature]),
            CreateStringIdPointLayer(),
            format: "json",
            returnGeometry: false,
            outputSrid: null,
            returnZ: false,
            returnM: false,
            geometryPrecision: null,
            maxAllowableOffset: null);

        contentType.Should().Be("application/json");
        var queryResponse = response.Should().BeOfType<QueryResponse>().Subject;
        queryResponse.ObjectIdFieldName.Should().Be(FieldNames.ObjectId);
        queryResponse.Fields.Should().Contain(field =>
            field.Name == "id" && field.Type == "esriFieldTypeString");
        queryResponse.Fields.Should().Contain(field =>
            field.Name == FieldNames.ObjectId && field.Type == "esriFieldTypeOID");

        var attributes = queryResponse.Features.Should().ContainSingle().Subject.Attributes;
        attributes.Should().Contain("id", "alpha-1");
        attributes.Should().Contain(FieldNames.ObjectId, 42L);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task FormatQueryResultAsync_WithJson_RuntimeDistance_IncludesFieldAndAttribute()
    {
        var limitsOptions = Options.Create(new LimitsOptions());
        var formatter = new QueryFormatter(
            limitsOptions,
            new PbfQueryFormatter(limitsOptions),
            NullLogger<QueryFormatter>.Instance);

        var feature = Feature.Create(
            42,
            geometry: null,
            new Dictionary<string, object?>
            {
                ["objectid"] = 42L,
                ["name"] = "alpha",
                ["distance"] = 12.5
            }.ToImmutableDictionary());

        var (response, contentType) = await formatter.FormatQueryResultAsync(
            QueryResult<Feature>.Create(1, [feature]),
            CreatePointLayer(),
            format: "json",
            returnGeometry: false,
            outputSrid: null,
            returnZ: false,
            returnM: false,
            geometryPrecision: null,
            maxAllowableOffset: null);

        contentType.Should().Be("application/json");
        var queryResponse = response.Should().BeOfType<QueryResponse>().Subject;
        queryResponse.Fields.Should().Contain(field => field.Name.Equals("distance", StringComparison.OrdinalIgnoreCase)
            && field.Type == "esriFieldTypeDouble");
        queryResponse.Features.Should().ContainSingle();
        queryResponse.Features[0].Attributes.Should().Contain("distance", 12.5);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task FormatQueryResultAsync_GeoJson_MultipartPolygon_EmitsMultiPolygonNotGeometryCollection()
    {
        // A multipart GSR geometry surfaces as an NTS GeometryCollection
        // of single-part polygons; RFC 7946 requires the homogeneous form to be tagged
        // MultiPolygon, not GeometryCollection.
        var geoJson = await FormatGeoJsonGeometryAsync(
            CreateGeometryCollectionWkb(CreatePolygon(0, 0), CreatePolygon(10, 10)),
            CreatePolygonLayer());

        geoJson.Features.Should().HaveCount(1);
        geoJson.Features[0].Geometry!.Type.Should().Be("MultiPolygon");
        geoJson.Features[0].Geometry!.Geometries.Should().BeNull("a Multi* geometry has coordinates, not nested geometries");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task FormatQueryResultAsync_GeoJson_MultipartPolyline_EmitsMultiLineString()
    {
        var geoJson = await FormatGeoJsonGeometryAsync(
            CreateGeometryCollectionWkb(CreateLine(0, 0), CreateLine(5, 5)),
            CreateResource("polyline-layer", MetadataV2GeometryType.LineString,
                new MetadataV2Field { Name = FieldNames.ObjectId, Type = MetadataV2FieldType.Integer, Nullable = false }));

        geoJson.Features[0].Geometry!.Type.Should().Be("MultiLineString");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task FormatQueryResultAsync_GeoJson_MultipartPoint_EmitsMultiPoint()
    {
        var geoJson = await FormatGeoJsonGeometryAsync(
            CreateGeometryCollectionWkb(new Point(0, 0), new Point(3, 4)),
            CreateResource("multipoint-layer", MetadataV2GeometryType.MultiPoint,
                new MetadataV2Field { Name = FieldNames.ObjectId, Type = MetadataV2FieldType.Integer, Nullable = false }));

        geoJson.Features[0].Geometry!.Type.Should().Be("MultiPoint");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task FormatQueryResultAsync_GeoJson_SinglePartHoledPolygon_StaysPolygon()
    {
        // A single-part holed polygon must remain a Polygon (no false-positive Multi*).
        var shell = new LinearRing([
            new Coordinate(0, 0), new Coordinate(10, 0), new Coordinate(10, 10),
            new Coordinate(0, 10), new Coordinate(0, 0)
        ]);
        var hole = new LinearRing([
            new Coordinate(3, 3), new Coordinate(3, 6), new Coordinate(6, 6),
            new Coordinate(6, 3), new Coordinate(3, 3)
        ]);
        var holed = new Polygon(shell, [hole]) { SRID = 4326 };

        var geoJson = await FormatGeoJsonGeometryAsync(new WKBWriter().Write(holed), CreatePolygonLayer());

        geoJson.Features[0].Geometry!.Type.Should().Be("Polygon");
    }

    private async Task<GeoJsonFeatureSet> FormatGeoJsonGeometryAsync(byte[] wkb, MetadataV2Object resource)
    {
        var limitsOptions = Options.Create(new LimitsOptions());
        var formatter = new QueryFormatter(
            limitsOptions,
            new PbfQueryFormatter(limitsOptions),
            NullLogger<QueryFormatter>.Instance);

        var feature = Feature.Create(
            1,
            wkb,
            ImmutableDictionary<string, object?>.Empty.Add("objectid", 1L));

        var (response, _) = await formatter.FormatQueryResultAsync(
            QueryResult<Feature>.Create(1, [feature]),
            resource,
            format: "geojson",
            returnGeometry: true,
            outputSrid: null,
            returnZ: false,
            returnM: false,
            geometryPrecision: null,
            maxAllowableOffset: null);

        return response.Should().BeOfType<GeoJsonFeatureSet>().Subject;
    }

    private static Polygon CreatePolygon(double originX, double originY)
    {
        var ring = new LinearRing(
        [
            new Coordinate(originX, originY),
            new Coordinate(originX + 1, originY),
            new Coordinate(originX + 1, originY + 1),
            new Coordinate(originX, originY + 1),
            new Coordinate(originX, originY)
        ]);
        return new Polygon(ring) { SRID = 4326 };
    }

    private static LineString CreateLine(double originX, double originY)
    {
        var coordinates = new[]
        {
            new Coordinate(originX, originY),
            new Coordinate(originX + 1, originY + 1),
            new Coordinate(originX + 2, originY)
        };
        return new LineString(coordinates) { SRID = 4326 };
    }

    private static byte[] CreateGeometryCollectionWkb(params Geometry[] parts)
    {
        var collection = new GeometryCollection(parts) { SRID = 4326 };
        return new WKBWriter().Write(collection);
    }

    private static MetadataV2Object CreatePointLayer()
        => CreatePointResource(
            "test-layer",
            new MetadataV2Field { Name = FieldNames.ObjectId, Type = MetadataV2FieldType.Integer, Nullable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 128 });

    private static MetadataV2Object CreatePointResourceWithExtraField()
        => CreatePointResource(
            "field-test-layer",
            new MetadataV2Field { Name = FieldNames.ObjectId, Type = MetadataV2FieldType.Integer, Nullable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 128 },
            new MetadataV2Field { Name = "secret", Type = MetadataV2FieldType.String, Length = 128 });

    private static MetadataV2Object CreateIdBackedPointLayer()
        => CreatePointResource(
            "id-backed-test-layer",
            new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.Integer, Nullable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 128 });

    private static MetadataV2Object CreateStringIdPointLayer()
        => CreatePointResource(
            "string-id-test-layer",
            new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.String, Length = 64, Nullable = false },
            new MetadataV2Field { Name = FieldNames.ObjectId, Type = MetadataV2FieldType.Integer, Nullable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 128 });

    private static MetadataV2Object CreatePolygonLayer()
        => CreateResource(
            "polygon-test-layer",
            MetadataV2GeometryType.Polygon,
            new MetadataV2Field { Name = FieldNames.ObjectId, Type = MetadataV2FieldType.Integer, Nullable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 128 });

    private static MetadataV2Object CreatePointResource(string name, params MetadataV2Field[] fields)
        => CreateResource(name, MetadataV2GeometryType.Point, fields);

    private static MetadataV2Object CreateResource(
        string name,
        MetadataV2GeometryType geometryType,
        params MetadataV2Field[] fields)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = name,
                Name = name
            },
            SchemaFields =
            [
                .. fields,
                new MetadataV2Field
                {
                    Name = "shape",
                    Type = MetadataV2FieldType.Geometry,
                    Nullable = true,
                    SemanticRoles = ["geometry.primary"]
                }
            ],
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = geometryType,
                PrimaryGeometryField = "shape"
            }
        };

    private static byte[] CreatePointGeometry(double x, double y, int srid)
    {
        var writer = new WKBWriter();
        var point = new Point(x, y) { SRID = srid };
        return writer.Write(point);
    }

    private static byte[] CreatePolygonGeometry()
    {
        var writer = new WKBWriter();
        var ring = new LinearRing(
            [
                new Coordinate(0, 0),
                new Coordinate(1, 0),
                new Coordinate(1, 1),
                new Coordinate(0, 1),
                new Coordinate(0, 0)
            ]);
        return writer.Write(new Polygon(ring) { SRID = 4326 });
    }

    [UnitTest]
    public void GeoServicesFeatureJsonConverter_Write_NormalizesPrimitivesAndComplexAttributes()
    {
        var guid = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var timestamp = new DateTimeOffset(2024, 6, 15, 12, 30, 0, TimeSpan.Zero);
        using var jsonDoc = JsonDocument.Parse("""{"nested":[1,2]}""");
        var feature = CreateRichGeoServicesFeature(guid, timestamp, jsonDoc.RootElement.Clone());

        var json = JsonSerializer.Serialize(feature, FeatureServerJsonContext.Default.GeoServicesFeature);
        using var parsed = JsonDocument.Parse(json);
        var root = parsed.RootElement;
        var attrs = root.GetProperty("attributes");

        attrs.GetProperty("objectid").GetInt64().Should().Be(7L);
        attrs.GetProperty("name").GetString().Should().Be("alpha");
        attrs.GetProperty("count").GetInt32().Should().Be(3);
        attrs.GetProperty("ratio").GetDouble().Should().Be(2.5d);
        attrs.GetProperty("flagTrue").GetInt32().Should().Be(1);
        attrs.GetProperty("flagFalse").GetInt32().Should().Be(0);
        attrs.GetProperty("empty").ValueKind.Should().Be(JsonValueKind.Null);
        attrs.GetProperty("id").GetGuid().Should().Be(guid);
        attrs.GetProperty("when").GetDateTimeOffset().Should().Be(timestamp);
        attrs.GetProperty("payload").GetString().Should().Be("""{"nested":[1,2]}""");
        attrs.GetProperty("tags").GetArrayLength().Should().Be(2);
        root.GetProperty("geometry").GetProperty("x").GetDouble().Should().Be(1.5);
        root.GetProperty("centroid").GetProperty("y").GetDouble().Should().Be(2.5);
    }

    private static GeoServicesFeature CreateRichGeoServicesFeature(Guid guid, DateTimeOffset timestamp, JsonElement payload) => new()
    {
        Attributes = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["objectid"] = 7L,
            ["name"] = "alpha",
            ["count"] = 3,
            ["ratio"] = 2.5d,
            ["flagTrue"] = true,
            ["flagFalse"] = false,
            ["empty"] = null,
            ["id"] = guid,
            ["when"] = timestamp,
            ["payload"] = payload,
            ["tags"] = new object[] { "a", 1 }
        },
        IncludeGeometry = true,
        Geometry = new GeoServicesGeometry { X = 1.5, Y = 2.5 },
        Centroid = new GeoServicesGeometry { X = 1.5, Y = 2.5 }
    };

    private static byte[] CreateMeasuredPointGeometry(double x, double y, double z, double m)
    {
        var writer = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: true, emitM: true);
        var point = new Point(new CoordinateZM(x, y, z, m)) { SRID = 4326 };
        return writer.Write(point);
    }
}

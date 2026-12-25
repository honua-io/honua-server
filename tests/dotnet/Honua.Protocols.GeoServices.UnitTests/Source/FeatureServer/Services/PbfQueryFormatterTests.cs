// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services;

[global::Xunit.Trait("Tier", "Fast")]
public sealed partial class PbfQueryFormatterTests
{
    private readonly PbfQueryFormatter _sut = new(Options.Create(new LimitsOptions()));

    [Fact]
    public void FormatAsPbf_TimestampValues_UseInt64EpochIncludingZero()
    {
        var layer = CreatePointLayer() with
        {
            SchemaFields = [new MetadataV2Field { Name = "instant", Type = MetadataV2FieldType.DateTime }]
        };
        object?[] values = ["1970-01-01", new DateOnly(1970, 1, 1),
            System.Text.Json.JsonSerializer.SerializeToElement("1970-01-01T01:00:00+01:00"), 0L, null];
        foreach (var value in values)
        {
            var feature = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("instant", value));
            var (payload, _) = _sut.FormatAsPbf(QueryResult<Feature>.Create(1, [feature]), layer,
                returnGeometry: false, outputSrid: null, returnZ: false, returnM: false,
                geometryPrecision: null, maxAllowableOffset: null, outFields: ["instant"]);
            var result = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(payload, 2), 1);
            var attribute = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(result, 15), 1);
            GetFirstVarintField(GetFirstLengthDelimitedField(result, 13), 2).Should().Be(5);
            GetFirstVarintField(attribute, value is null ? 10 : 6).Should().Be(value is null ? 1UL : 0UL);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FormatAsPbf_CalendarDateAndTimestamp_PreserveDistinctWireTypes(bool nullDate)
    {
        var resource = CreateLayer([
            new MetadataV2Field { Name = "day", Type = MetadataV2FieldType.Date },
            new MetadataV2Field { Name = "timestamp", Type = MetadataV2FieldType.DateTime }
        ], MetadataV2GeometryType.Point);
        var feature = Feature.Create(1, null, new Dictionary<string, object?>
        {
            ["day"] = nullDate ? null : new DateOnly(2024, 2, 29),
            ["timestamp"] = "2024-02-29T00:00:00Z"
        }.ToImmutableDictionary());
        var (payload, _) = _sut.FormatAsPbf(QueryResult<Feature>.Create(1, [feature]), resource,
            false, null, false, false, null, null, ["day", "timestamp"]);
        var query = GetFirstLengthDelimitedField(payload, 2);
        var result = GetFirstLengthDelimitedField(query, 1);
        GetFirstVarintField(GetFirstLengthDelimitedField(result, 13, 0), 2).Should().Be(14);
        GetFirstVarintField(GetFirstLengthDelimitedField(result, 13, 1), 2).Should().Be(5);
        var outputFeature = GetFirstLengthDelimitedField(result, 15);
        var date = GetFirstLengthDelimitedField(outputFeature, 1, 0);
        if (nullDate)
            GetFirstVarintField(date, 10).Should().Be(1);
        else
            System.Text.Encoding.UTF8.GetString(GetFirstLengthDelimitedField(date, 1)).Should().Be("2024-02-29");
        var timestamp = GetFirstLengthDelimitedField(outputFeature, 1, 1);
        GetFirstVarintField(timestamp, 6).Should().Be((ulong)new DateTimeOffset(2024, 2, 29, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds());
    }

    [Theory]
    [InlineData(true, 9007199254740991L)]
    [InlineData(true, -9007199254740991L)]
    [InlineData(true, 2147483648L)]
    [InlineData(true, null)]
    [InlineData(false, 9007199254740991L)]
    [InlineData(false, -9007199254740991L)]
    [InlineData(false, 2147483648L)]
    public void FormatAsPbf_BigInteger_EmitsIntegerTypeAndPreservesValue(bool declared, long? value)
    {
        var layer = CreatePointLayer();
        if (declared)
        {
            layer = layer with
            {
                SchemaFields = [new MetadataV2Field { Name = "large_int", Type = MetadataV2FieldType.BigInteger }]
            };
        }
        var feature = Feature.Create(42, geometry: null,
            ImmutableDictionary<string, object?>.Empty.Add("large_int", value));
        var (response, contentType) = _sut.FormatAsPbf(
            QueryResult<Feature>.Create(1, [feature]), layer, returnGeometry: false, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null, maxAllowableOffset: null,
            outFields: ["large_int"]);

        contentType.Should().Be("application/x-protobuf");
        var query = GetFirstLengthDelimitedField(response, 2);
        var result = GetFirstLengthDelimitedField(query, 1);
        var fieldIndex = declared ? 0 : 1;
        var field = GetFirstLengthDelimitedField(result, 13, fieldIndex);
        System.Text.Encoding.UTF8.GetString(GetFirstLengthDelimitedField(field, 1)).Should().Be("large_int");
        // GSR FeatureCollection.proto FieldType.esriFieldTypeBigInteger = 13.
        GetFirstVarintField(field, 2).Should().Be(13);
        var objectIdField = GetFirstLengthDelimitedField(result, 13, declared ? 1 : 0);
        System.Text.Encoding.UTF8.GetString(GetFirstLengthDelimitedField(objectIdField, 1)).Should().Be("objectid");
        GetFirstVarintField(objectIdField, 2).Should().Be(6, "object identifiers retain OID semantics");
        var outputFeature = GetFirstLengthDelimitedField(result, 15);
        var attribute = GetFirstLengthDelimitedField(outputFeature, 1, fieldIndex);
        GetFirstVarintField(attribute, 11).Should().Be((ulong)fieldIndex);
        if (value.HasValue)
        {
            unchecked((long)GetFirstVarintField(attribute, 6)).Should().Be(value.Value);
        }
        else
        {
            GetFirstVarintField(attribute, 10).Should().Be(1, "the null oneof must be present");
        }
    }

    // ── Basic response structure ───────────────────────────────

    [Fact]
    public void FormatAsPbf_EmptyResult_ReturnsValidPbfWithProtobufContentType()
    {
        var layer = CreatePointLayer();
        var result = QueryResult<Feature>.Empty();

        var (response, contentType) = _sut.FormatAsPbf(
            result, layer, returnGeometry: true, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null);

        contentType.Should().Be("application/x-protobuf");
        response.Should().NotBeNull();
        response.Length.Should().BeGreaterThan(0, "PBF envelope is always present");
    }

    [Fact]
    public void FormatAsPbf_WithFeatures_ReturnsBytesLargerThanEmpty()
    {
        var layer = CreatePointLayer();
        var emptyResult = QueryResult<Feature>.Empty();
        var featureResult = CreateSinglePointResult();

        var (emptyResponse, _) = _sut.FormatAsPbf(
            emptyResult, layer, returnGeometry: true, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null);

        var (response, _) = _sut.FormatAsPbf(
            featureResult, layer, returnGeometry: true, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null);

        response.Length.Should().BeGreaterThan(emptyResponse.Length);
    }

    // ── Wire format validation ─────────────────────────────────

    [Fact]
    public void FormatAsPbf_StartsWithVersionString()
    {
        var layer = CreatePointLayer();
        var result = QueryResult<Feature>.Empty();

        var (response, _) = _sut.FormatAsPbf(
            result, layer, returnGeometry: true, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null);

        // Field 1 (version), wire type 2 (length-delimited) → tag byte = (1 << 3) | 2 = 0x0A
        response[0].Should().Be(0x0A, "first field should be version string tag");

        // Next byte is the length of the version string "1.0" = 3 bytes
        response[1].Should().Be(3);

        // Followed by "1.0" in UTF-8
        var versionBytes = response.AsSpan(2, 3);
        System.Text.Encoding.UTF8.GetString(versionBytes).Should().Be("1.0");
    }

    // ── Attribute encoding ─────────────────────────────────────

    [Fact]
    public void FormatAsPbf_StringAttribute_IsEncodedInOutput()
    {
        var layer = CreateLayerWithStringField();
        var attrs = new Dictionary<string, object?>
        {
            ["objectid"] = 1L,
            ["name"] = "Test Park"
        }.ToImmutableDictionary();
        var feature = Feature.Create(1, CreatePointWkb(0, 0), attrs);
        var result = QueryResult<Feature>.Create(1, [feature]);

        var (response, _) = _sut.FormatAsPbf(
            result, layer, returnGeometry: false, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null);

        // The string "Test Park" should appear somewhere in the binary output
        var responseStr = System.Text.Encoding.UTF8.GetString(response);
        responseStr.Should().Contain("Test Park");
    }

    [Fact]
    public void FormatAsPbf_NullAttribute_DoesNotThrow()
    {
        var layer = CreateLayerWithStringField();
        var attrs = new Dictionary<string, object?>
        {
            ["objectid"] = 1L,
            ["name"] = null
        }.ToImmutableDictionary();
        var feature = Feature.Create(1, CreatePointWkb(0, 0), attrs);
        var result = QueryResult<Feature>.Create(1, [feature]);

        var (payload, _) = _sut.FormatAsPbf(
            result, layer, returnGeometry: false, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null);

        var featureResult = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(payload, 2), 1);
        var outputFeature = GetFirstLengthDelimitedField(featureResult, 15);
        var nameAttribute = GetFirstLengthDelimitedField(outputFeature, 1, 1);
        GetFirstVarintField(nameAttribute, 10).Should().Be(1UL, "null string attribute must be encoded as null value field 10");
    }

    [Fact]
    public void FormatAsPbf_MultipleAttributeTypes_DoesNotThrow()
    {
        var fields = new[]
        {
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 255 },
            new MetadataV2Field { Name = "population", Type = MetadataV2FieldType.Integer },
            new MetadataV2Field { Name = "area", Type = MetadataV2FieldType.Double },
            new MetadataV2Field { Name = "active", Type = MetadataV2FieldType.Boolean },
            new MetadataV2Field { Name = "created", Type = MetadataV2FieldType.DateTime }
        };
        var layer = CreateLayer(fields, MetadataV2GeometryType.Point);
        var attrs = new Dictionary<string, object?>
        {
            ["objectid"] = 42L,
            ["name"] = "Honolulu",
            ["population"] = 350000,
            ["area"] = 68.428,
            ["active"] = true,
            ["created"] = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero)
        }.ToImmutableDictionary();
        var feature = Feature.Create(42, CreatePointWkb(-157.8, 21.3), attrs);
        var result = QueryResult<Feature>.Create(1, [feature]);

        var (response, _) = _sut.FormatAsPbf(
            result, layer, returnGeometry: true, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null);

        response.Length.Should().BeGreaterThan(0);
        var featureResult = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(response, 2), 1);
        GetFirstVarintField(GetFirstLengthDelimitedField(featureResult, 13, 0), 2).Should().Be(6, "objectid OID field");
        GetFirstVarintField(GetFirstLengthDelimitedField(featureResult, 13, 1), 2).Should().Be(4, "name String field");
        System.Text.Encoding.UTF8.GetString(response).Should().Contain("Honolulu");
    }

    // ── Geometry encoding ──────────────────────────────────────

    [Theory]
    [InlineData("")]
    [InlineData("Z")]
    [InlineData("M")]
    [InlineData("ZM")]
    public void FormatAsPbf_XyPointMatchesGeneralEncoderAfterPrecisionAndQuantization(string optionalOrdinates)
    {
        var returnZ = optionalOrdinates.Contains('Z', StringComparison.Ordinal);
        var returnM = optionalOrdinates.Contains('M', StringComparison.Ordinal);
        var layer = CreatePointLayer();
        var point = new Point(-1.125, 2.375);
        var transform = new QuantizationTransform(QuantizationTransform.UpperLeft, 0.01, 0.01, -2, 4);
        // The response advertises optional ordinates only when at least one geometry contains them.
        var dimensionalFeature = Feature.Create(2, CreatePointWkbWithZm(1, 2, 3, 4), ImmutableDictionary<string, object?>.Empty);
        byte[] Encode(ByteOrder order)
        {
            var feature = Feature.Create(1, new WKBWriter(order).Write(point), ImmutableDictionary<string, object?>.Empty);
            return _sut.FormatAsPbf(QueryResult<Feature>.Create(2, [feature, dimensionalFeature]), layer, true, null,
                returnZ, returnM, geometryPrecision: 2, maxAllowableOffset: null, outFields: null,
                quantizationTransform: transform).response;
        }

        var payload = Encode(ByteOrder.LittleEndian);
        Assert.Equal(Encode(ByteOrder.BigEndian), payload);
        var ordinates = ExtractGeometryCoords(payload);
        Assert.Equal(2 + (returnZ ? 1 : 0) + (returnM ? 1 : 0), ordinates.Count);
        Assert.All(ordinates.Skip(2), ordinate => Assert.Equal(0L, ordinate));
    }

    [Fact]
    public void FormatAsPbf_WithPointGeometry_ProducesLargerOutputThanWithout()
    {
        var layer = CreatePointLayer();
        var feature = Feature.Create(1, CreatePointWkb(-122.4, 37.8),
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());
        var result = QueryResult<Feature>.Create(1, [feature]);

        var (withGeo, _) = _sut.FormatAsPbf(
            result, layer, returnGeometry: true, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null);

        var (withoutGeo, _) = _sut.FormatAsPbf(
            result, layer, returnGeometry: false, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null);

        withGeo.Length.Should().BeGreaterThan(withoutGeo.Length);
    }

    [Fact]
    public void FormatAsPbf_WithReturnM_EncodesMOrdinateInGeometryCoords()
    {
        var layer = CreatePointLayer();
        var feature = Feature.Create(
            1,
            CreatePointWkbWithZm(1.25, 2.5, 3.0, 4.75),
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());
        var result = QueryResult<Feature>.Create(1, [feature]);

        var (response, _) = _sut.FormatAsPbf(
            result,
            layer,
            returnGeometry: true,
            outputSrid: null,
            returnZ: false,
            returnM: true,
            geometryPrecision: null,
            maxAllowableOffset: null,
            outFields: null);

        var coords = ExtractGeometryCoords(response);
        coords.Should().ContainInOrder(
            (long)Math.Round(1.25 * 1_000_000_000d),
            (long)Math.Round(-2.5 * 1_000_000_000d),
            (long)Math.Round(4.75 * 1_000_000d));
    }

    [Fact]
    public void FormatAsPbf_WithUpperLeftQuantization_EncodesPositiveDownwardY()
    {
        var layer = CreatePointLayer();
        var feature = Feature.Create(1, CreatePointWkb(2, 8),
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());
        var result = QueryResult<Feature>.Create(1, [feature]);
        var transform = new QuantizationTransform(
            QuantizationTransform.UpperLeft,
            ScaleX: 1,
            ScaleY: 1,
            TranslateX: 0,
            TranslateY: 10);

        var (response, _) = _sut.FormatAsPbf(
            result, layer, returnGeometry: true, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null, quantizationTransform: transform);

        ExtractGeometryCoords(response).Should().ContainInOrder(2L, 2L);
    }

    [Fact]
    public void FormatAsPbf_WithoutQuantizationParameters_DecodesPositiveY()
    {
        var layer = CreatePointLayer();
        var feature = Feature.Create(1, CreatePointWkb(10, 45),
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());
        var result = QueryResult<Feature>.Create(1, [feature]);

        var (response, _) = _sut.FormatAsPbf(
            result, layer, returnGeometry: true, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null);

        var featureResult = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(response, 2), 1);
        var transform = GetFirstLengthDelimitedField(featureResult, 12);
        var origin = TryGetVarintField(transform, 1, out var originValue) ? originValue : 0UL;
        var scale = GetFirstLengthDelimitedField(transform, 2);
        var translate = GetFirstLengthDelimitedField(transform, 3);
        var coords = ExtractGeometryCoords(response);
        var worldX = ReadDoubleField(translate, 1) + (coords[0] * ReadDoubleField(scale, 1));
        var worldY = origin == 1
            ? ReadDoubleField(translate, 2) + (coords[1] * ReadDoubleField(scale, 2))
            : ReadDoubleField(translate, 2) - (coords[1] * ReadDoubleField(scale, 2));

        worldX.Should().BeApproximately(10d, 1e-6);
        worldY.Should().BeApproximately(45d, 1e-6);
    }

    [Theory]
    [InlineData(4326, 0.123456789, 1e-8)]
    [InlineData(3857, 12345.123456, 1e-5)]
    public void FormatAsPbf_WithoutQuantizationParameters_RoundTripsAtOutputCrsPrecision(
        int outputSrid, double coordinate, double tolerance)
    {
        var layer = CreatePointLayer();
        var feature = Feature.Create(1, CreatePointWkb(coordinate, coordinate),
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());

        var (response, _) = _sut.FormatAsPbf(
            QueryResult<Feature>.Create(1, [feature]), layer, returnGeometry: true, outputSrid: outputSrid,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null);

        var featureResult = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(response, 2), 1);
        var scale = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(featureResult, 12), 2);
        var coords = ExtractGeometryCoords(response);
        (coords[0] * ReadDoubleField(scale, 1)).Should().BeApproximately(coordinate, tolerance);
        (coords[1] * ReadDoubleField(scale, 2)).Should().BeApproximately(-coordinate, tolerance);
    }

    [Fact]
    public void FormatStatisticsAsPbf_CountStatistic_EncodesOneAttributeOnlyFeature()
    {
        var statistics = new QueryResponse
        {
            Fields = [new GeoServicesFieldInfo { Name = "row_count", Type = "esriFieldTypeInteger", Alias = "row_count" }],
            Features = [new GeoServicesFeature { Attributes = new Dictionary<string, object?> { ["row_count"] = 42L } }],
        };

        var (response, contentType) = PbfQueryFormatter.FormatStatisticsAsPbf(statistics);

        contentType.Should().Be("application/x-protobuf");
        var featureResult = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(response, 2), 1);
        var field = GetFirstLengthDelimitedField(featureResult, 13);
        Encoding.UTF8.GetString(GetFirstLengthDelimitedField(field, 1)).Should().Be("row_count");
        var feature = GetFirstLengthDelimitedField(featureResult, 15);
        TryGetVarintField(feature, 2, out _).Should().BeFalse();
        var value = GetFirstLengthDelimitedField(feature, 1);
        TryGetVarintField(value, 6, out var count).Should().BeTrue();
        count.Should().Be(42UL);
    }

    [Fact]
    public void FormatAsPbf_WithClientQuantization_PreservesIndependentZmScale()
    {
        var layer = CreatePointLayer();
        var feature = Feature.Create(
            1,
            CreatePointWkbWithZm(2.0, 2.5, 3.0, 4.75),
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());
        var result = QueryResult<Feature>.Create(1, [feature]);
        var transform = new QuantizationTransform(
            QuantizationTransform.UpperLeft,
            ScaleX: 0.5,
            ScaleY: 0.5,
            TranslateX: 0,
            TranslateY: 10);

        var (response, _) = _sut.FormatAsPbf(
            result, layer, returnGeometry: true, outputSrid: null,
            returnZ: true, returnM: true, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null, quantizationTransform: transform);

        ExtractGeometryCoords(response).Should().ContainInOrder(
            4L,
            15L,
            3_000_000L,
            4_750_000L);
    }

    [Fact]
    public void FormatAsPbf_WithMultiVertexZmLineString_DeltaEncodesXAndYPerPart()
    {
        var layer = CreateLayer(
            [new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false }],
            MetadataV2GeometryType.MultiLineString);

        var line1 = new LineString(
        [
            new CoordinateZM(1.0, 2.0, 10.0, 100.0),
            new CoordinateZM(1.5, 2.5, 12.5, 105.0)
        ]);
        var line2 = new LineString(
        [
            new CoordinateZM(5.0, 6.0, 20.0, 200.0),
            new CoordinateZM(5.5, 6.5, 19.0, 195.0)
        ]);
        var multiLine = new MultiLineString([line1, line2]);
        var wkb = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: true, emitM: true).Write(multiLine);
        var feature = Feature.Create(1, wkb, new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());
        var result = QueryResult<Feature>.Create(1, [feature]);

        var (response, _) = _sut.FormatAsPbf(
            result, layer, returnGeometry: true, outputSrid: null,
            returnZ: true, returnM: true, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null);

        var coords = ExtractGeometryCoords(response);
        coords.Should().Equal(
            // Part 1 vertex 0 (absolute from 0); geographic XY at 1e9, Z/M at 1e6
            1_000_000_000L, -2_000_000_000L, 10_000_000L, 100_000_000L,
            // Part 1 vertex 1 (X/Y delta from vertex 0, Z/M absolute)
            500_000_000L, -500_000_000L, 12_500_000L, 105_000_000L,
            // Part 2 vertex 0 (restarts from 0)
            5_000_000_000L, -6_000_000_000L, 20_000_000L, 200_000_000L,
            // Part 2 vertex 1 (X/Y delta from part 2 vertex 0, Z/M absolute)
            500_000_000L, -500_000_000L, 19_000_000L, 195_000_000L);
    }

    [Fact]
    public void FormatAsPbf_WithGeometryPrecision_AppliesGeometryLimitsBeforeEncoding()
    {
        var layer = CreatePointLayer();
        var feature = Feature.Create(
            1,
            CreatePointWkb(1.234567, 2.345678),
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());
        var result = QueryResult<Feature>.Create(1, [feature]);

        var (response, _) = _sut.FormatAsPbf(
            result, layer, returnGeometry: true, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: 2,
            maxAllowableOffset: null, outFields: null);

        var coords = ExtractGeometryCoords(response);
        coords.Should().Equal(1_230_000_000L, -2_350_000_000L);
    }

    [Fact]
    public void FormatAsPbf_WithPolygonGeometry_DoesNotThrow()
    {
        var layer = CreateLayer(
            [new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false }],
            MetadataV2GeometryType.Polygon);

        var polygon = new Polygon(new LinearRing(
        [
            new Coordinate(0, 0),
            new Coordinate(10, 0),
            new Coordinate(10, 10),
            new Coordinate(0, 10),
            new Coordinate(0, 0)
        ]));
        var wkbWriter = new WKBWriter();
        var wkb = wkbWriter.Write(polygon);

        var feature = Feature.Create(1, wkb,
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());
        var result = QueryResult<Feature>.Create(1, [feature]);

        var (payload, _) = _sut.FormatAsPbf(
            result, layer, returnGeometry: true, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null);

        var featureResult = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(payload, 2), 1);
        GetFirstVarintField(featureResult, 7).Should().Be(3UL, "polygon layer geometryType must be esriGeometryPolygon (3)");
        GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(featureResult, 15), 2).Should().NotBeEmpty();
    }

    [Fact]
    public void FormatAsPbf_WithLineStringGeometry_DoesNotThrow()
    {
        var layer = CreateLayer(
            [new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false }],
            MetadataV2GeometryType.LineString);

        var line = new LineString(
        [
            new Coordinate(0, 0),
            new Coordinate(5, 5),
            new Coordinate(10, 0)
        ]);
        var wkbWriter = new WKBWriter();
        var wkb = wkbWriter.Write(line);

        var feature = Feature.Create(1, wkb,
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());
        var result = QueryResult<Feature>.Create(1, [feature]);

        var (payload, _) = _sut.FormatAsPbf(
            result, layer, returnGeometry: true, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null);

        var featureResult = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(payload, 2), 1);
        GetFirstVarintField(featureResult, 7).Should().Be(2UL, "polyline layer geometryType must be esriGeometryPolyline (2)");
        GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(featureResult, 15), 2).Should().NotBeEmpty();
    }

    [Fact]
    public void FormatAsPbf_NullGeometryOnFeature_DoesNotThrow()
    {
        var layer = CreatePointLayer();
        var feature = Feature.Create(1, null,
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());
        var result = QueryResult<Feature>.Create(1, [feature]);

        var (payload, _) = _sut.FormatAsPbf(
            result, layer, returnGeometry: true, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null);

        var featureResult = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(payload, 2), 1);
        var outputFeature = GetFirstLengthDelimitedField(featureResult, 15);
        outputFeature.Should().NotBeEmpty();
        GetFirstVarintField(GetFirstLengthDelimitedField(outputFeature, 1, 0), 6).Should().Be(1UL, "objectid attribute must still be encoded when geometry is null");
    }

    // ── outFields filtering ────────────────────────────────────

    [Fact]
    public void FormatAsPbf_WithOutFields_OnlyIncludesRequestedFields()
    {
        var layer = CreateLayerWithStringField();
        var attrs = new Dictionary<string, object?>
        {
            ["objectid"] = 1L,
            ["name"] = "Filtered Field Test"
        }.ToImmutableDictionary();
        var feature = Feature.Create(1, null, attrs);
        var result = QueryResult<Feature>.Create(1, [feature]);

        var (allFields, _) = _sut.FormatAsPbf(
            result, layer, returnGeometry: false, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null);

        var (limitedFields, _) = _sut.FormatAsPbf(
            result, layer, returnGeometry: false, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: ["objectid"]);

        // All-fields response should be at least as large as limited-fields
        allFields.Length.Should().BeGreaterThanOrEqualTo(limitedFields.Length);
    }

    [Fact]
    public void FormatAsPbf_WithRuntimeDistanceAttribute_IncludesRuntimeField()
    {
        var layer = CreatePointLayer();
        var attrs = new Dictionary<string, object?>
        {
            ["objectid"] = 1L,
            ["distance"] = 12.5
        }.ToImmutableDictionary();
        var feature = Feature.Create(1, null, attrs);
        var result = QueryResult<Feature>.Create(1, [feature]);

        var (response, _) = _sut.FormatAsPbf(
            result, layer, returnGeometry: false, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null);

        var responseString = System.Text.Encoding.UTF8.GetString(response);
        responseString.Should().Contain("distance");
    }

    // ── exceededTransferLimit ──────────────────────────────────

    [Fact]
    public void FormatAsPbf_HasMoreResults_ProducesSlightlyDifferentOutput()
    {
        var layer = CreatePointLayer();
        var feature = Feature.Create(1, CreatePointWkb(0, 0),
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());

        var withMore = QueryResult<Feature>.Create(10, [feature], hasMoreResults: true);
        var withoutMore = QueryResult<Feature>.Create(1, [feature], hasMoreResults: false);

        var (pbfWithMore, _) = _sut.FormatAsPbf(
            withMore, layer, returnGeometry: true, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null);

        var (pbfWithout, _) = _sut.FormatAsPbf(
            withoutMore, layer, returnGeometry: true, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null);

        // exceededTransferLimit=true encodes as a bool field, adding bytes
        pbfWithMore.Length.Should().BeGreaterThan(pbfWithout.Length);
    }

    // ── Multiple features ──────────────────────────────────────

    [Fact]
    public void FormatAsPbf_MultipleFeatures_ScalesLinearly()
    {
        var layer = CreatePointLayer();
        var features1 = ImmutableArray.Create(
            Feature.Create(1, CreatePointWkb(0, 0),
                new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary()));
        var features3 = ImmutableArray.Create(
            Feature.Create(1, CreatePointWkb(0, 0),
                new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary()),
            Feature.Create(2, CreatePointWkb(1, 1),
                new Dictionary<string, object?> { ["objectid"] = 2L }.ToImmutableDictionary()),
            Feature.Create(3, CreatePointWkb(2, 2),
                new Dictionary<string, object?> { ["objectid"] = 3L }.ToImmutableDictionary()));

        var result1 = QueryResult<Feature>.Create(1, features1);
        var result3 = QueryResult<Feature>.Create(3, features3);

        var (pbf1, _) = _sut.FormatAsPbf(
            result1, layer, returnGeometry: true, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null);

        var (pbf3, _) = _sut.FormatAsPbf(
            result3, layer, returnGeometry: true, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null);

        pbf3.Length.Should().BeGreaterThan(pbf1.Length);
    }

    // ── OutputSrid ─────────────────────────────────────────────

    [Fact]
    public void FormatAsPbf_WithCustomOutputSrid_DoesNotThrow()
    {
        var layer = CreatePointLayer();
        var result = CreateSinglePointResult();

        var (payload, _) = _sut.FormatAsPbf(
            result, layer, returnGeometry: true, outputSrid: 3857,
            returnZ: false, returnM: false, geometryPrecision: null,
            maxAllowableOffset: null, outFields: null);

        var featureResult = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(payload, 2), 1);
        var spatialRef = GetFirstLengthDelimitedField(featureResult, 8);
        GetFirstVarintField(spatialRef, 1).Should().Be(3857UL, "output spatialReference wkid must match requested outputSrid");
    }

    [Fact]
    public void FormatAsPbf_WithRequestedOutputSridAlias_EchoesRequestedWkidAndCanonicalLatestWkid()
    {
        var layer = CreatePointLayer();
        var result = CreateSinglePointResult();

        var (payload, _) = _sut.FormatAsPbf(
            result,
            layer,
            returnGeometry: true,
            outputSrid: 3857,
            returnZ: false,
            returnM: false,
            geometryPrecision: null,
            maxAllowableOffset: null,
            outFields: null,
            quantizationTransform: null,
            requestedOutputSrid: 102100);

        var featureResult = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(payload, 2), 1);
        var spatialRef = GetFirstLengthDelimitedField(featureResult, 8);
        GetFirstVarintField(spatialRef, 1).Should().Be(102100UL);
        GetFirstVarintField(spatialRef, 2).Should().Be(3857UL);
    }

    [Fact]
    public void FormatAsPbf_WithBinaryBlobAttribute_EncodesInProtobufBytesValueField8()
    {
        var layer = CreateLayer(
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false },
                new MetadataV2Field { Name = "payload", Type = MetadataV2FieldType.Binary, Nullable = true }
            ],
            MetadataV2GeometryType.Point);
        var rawBytes = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        var feature = Feature.Create(
            1,
            null,
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["payload"] = rawBytes
            }.ToImmutableDictionary());

        var (payload, _) = _sut.FormatAsPbf(
            QueryResult<Feature>.Create(1, [feature]),
            layer,
            returnGeometry: false,
            outputSrid: null,
            returnZ: false,
            returnM: false,
            geometryPrecision: null,
            maxAllowableOffset: null,
            outFields: ["payload"]);

        System.Text.Encoding.UTF8.GetString(payload).Should().NotContain("System.Byte[]");
        var featureResult = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(payload, 2), 1);
        var outputFeature = GetFirstLengthDelimitedField(featureResult, 15);
        var blobValueMsg = GetFirstLengthDelimitedField(outputFeature, 1, 1);
        GetFirstLengthDelimitedField(blobValueMsg, 8).Should().Equal(rawBytes);
    }

    [Fact]
    public void FormatExtentAsPbf_WithoutEnvelope_EmitsExtentCountResultWithZeroCount()
    {
        var (payload, contentType) = PbfQueryFormatter.FormatEmptyExtentAsPbf(count: 0);

        contentType.Should().Be("application/x-protobuf");
        var queryResult = GetFirstLengthDelimitedField(payload, 2);
        var extentResult = GetFirstLengthDelimitedField(queryResult, 4);
        GetFirstVarintField(extentResult, 2).Should().Be(0UL);
    }

    // ── Helpers ─────────────────────────────────────────────────

    [Theory]
    [InlineData("GEOMETRYCOLLECTION(POLYGON((0 0,0 1,1 1,0 0)),POLYGON((5 5,5 6,6 6,5 5)))", "MULTIPOLYGON(((0 0,0 1,1 1,0 0)),((5 5,5 6,6 6,5 5)))")]
    [InlineData("GEOMETRYCOLLECTION(LINESTRING(0 0,1 1),MULTILINESTRING((2 2,3 3)))", "MULTILINESTRING((0 0,1 1),(2 2,3 3))")]
    [InlineData("GEOMETRYCOLLECTION(POINT(0 0),POINT(1 1))", "MULTIPOINT((0 0),(1 1))")]
    public void FormatAsPbf_CollectionOfOneKind_EncodesTheMultipartGeometry(string collection, string multipart)
    {
        FormatShape(collection).Should().Equal(FormatShape(multipart));
    }

    [Fact]
    public void FormatAsPbf_MixedCollection_WritesTheFeatureWithoutGeometry()
    {
        var queryResult = GetFirstLengthDelimitedField(FormatShape("GEOMETRYCOLLECTION(POINT(0 0),LINESTRING(0 0,1 1))"), fieldNumber: 2);
        var feature = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(queryResult, fieldNumber: 1), fieldNumber: 15);

        FindFirstLengthDelimitedField(feature, fieldNumber: 1).Should().NotBeNull();
        FindFirstLengthDelimitedField(feature, fieldNumber: 2).Should().BeNull();
    }

    private byte[] FormatShape(string wkt)
    {
        var wkb = new WKBWriter().Write(new WKTReader().Read(wkt));
        var feature = Feature.Create(1, wkb, new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());
        return _sut.FormatAsPbf(
            QueryResult<Feature>.Create(1, [feature]), CreatePointLayer(), returnGeometry: true, outputSrid: null,
            returnZ: false, returnM: false, geometryPrecision: null, maxAllowableOffset: null, outFields: null).response;
    }

    private static MetadataV2Object CreatePointLayer() =>
        CreateLayer(
            [new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false }],
            MetadataV2GeometryType.Point);

    private static MetadataV2Object CreateLayerWithStringField() =>
        CreateLayer(
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 255 }
            ],
            MetadataV2GeometryType.Point);

    private static MetadataV2Object CreateLayer(MetadataV2Field[] fields, MetadataV2GeometryType geometryType)
    {
        var schemaFields = new List<MetadataV2Field>(fields);
        if (geometryType is not MetadataV2GeometryType.None)
        {
            schemaFields.Add(new MetadataV2Field
            {
                Name = "shape",
                Type = MetadataV2FieldType.Geometry,
                Nullable = true,
                SemanticRoles = ["geometry.primary"]
            });
        }

        return new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = "test-layer",
                Name = "Test Layer",
                Description = "Test layer for PBF tests"
            },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields = schemaFields,
            Spatial = geometryType is MetadataV2GeometryType.None
                ? null
                : new MetadataV2ObjectSpatial
                {
                    SpatialReference = MetadataV2SpatialReference.Wgs84,
                    GeometryType = geometryType,
                    PrimaryGeometryField = "shape"
                }
        };
    }

    private static QueryResult<Feature> CreateSinglePointResult()
    {
        var feature = Feature.Create(1, CreatePointWkb(-122.4, 37.8),
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());
        return QueryResult<Feature>.Create(1, [feature]);
    }

    private static byte[] CreatePointWkb(double x, double y)
    {
        var point = new Point(x, y);
        var writer = new WKBWriter();
        return writer.Write(point);
    }

    private static byte[] CreatePointWkbWithZm(double x, double y, double z, double m)
    {
        var point = new Point(new CoordinateZM(x, y, z, m));
        var writer = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: true, emitM: true);
        return writer.Write(point);
    }

    private static List<long> ExtractGeometryCoords(byte[] pbf)
    {
        var queryResult = GetFirstLengthDelimitedField(pbf, fieldNumber: 2);
        var featureResult = GetFirstLengthDelimitedField(queryResult, fieldNumber: 1);
        var feature = GetFirstLengthDelimitedField(featureResult, fieldNumber: 15);
        var geometry = GetFirstLengthDelimitedField(feature, fieldNumber: 2);
        var packedCoords = GetFirstLengthDelimitedField(geometry, fieldNumber: 3);
        return DecodePackedSInt64Values(packedCoords);
    }

    private static bool TryGetVarintField(ReadOnlySpan<byte> message, int fieldNumber, out ulong value)
    {
        var offset = 0;
        while (offset < message.Length)
        {
            var tag = ReadVarint(message, ref offset);
            switch (tag & 7)
            {
                case 0:
                    var current = ReadVarint(message, ref offset);
                    if ((int)(tag >> 3) == fieldNumber)
                    {
                        value = current;
                        return true;
                    }

                    break;
                case 1:
                    offset += 8;
                    break;
                case 2:
                    {
                        var length = checked((int)ReadVarint(message, ref offset));
                        offset += length;
                        break;
                    }
                case 5:
                    offset += 4;
                    break;
                default:
                    throw new InvalidOperationException("Unexpected protobuf wire type.");
            }
        }

        value = 0;
        return false;
    }

    private static double ReadDoubleField(ReadOnlySpan<byte> message, int fieldNumber)
    {
        var offset = 0;
        while (offset < message.Length)
        {
            var tag = ReadVarint(message, ref offset);
            switch (tag & 7)
            {
                case 0:
                    _ = ReadVarint(message, ref offset);
                    break;
                case 1:
                    var current = BinaryPrimitives.ReadDoubleLittleEndian(message.Slice(offset, 8));
                    offset += 8;
                    if ((int)(tag >> 3) == fieldNumber)
                    {
                        return current;
                    }

                    break;
                case 2:
                    {
                        var length = checked((int)ReadVarint(message, ref offset));
                        offset += length;
                        break;
                    }
                case 5:
                    offset += 4;
                    break;
                default:
                    throw new InvalidOperationException("Unexpected protobuf wire type.");
            }
        }

        throw new InvalidOperationException($"Double field {fieldNumber} was not found.");
    }

}

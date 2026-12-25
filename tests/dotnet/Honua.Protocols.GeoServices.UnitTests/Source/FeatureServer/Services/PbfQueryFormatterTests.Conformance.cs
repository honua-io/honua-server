// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services;

public sealed partial class PbfQueryFormatterTests
{
    [Fact]
    public void FormatIdsAsPbf_SignedBoundaries_PreservesPackedUInt64Values()
    {
        long[] ids = [0L, 127L, 128L, long.MaxValue, long.MinValue, -1L];

        var (payload, _) = PbfQueryFormatter.FormatIdsAsPbf("id", ids);

        var result = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(payload, 2), 3);
        var packed = GetFirstLengthDelimitedField(result, 3);
        var offset = 0;
        foreach (var id in ids)
        {
            ReadVarint(packed, ref offset).Should().Be(unchecked((ulong)id));
        }

        offset.Should().Be(packed.Length);
    }

    [Fact]
    public void FormatAsPbf_ZAndM_AreAbsoluteAtEachVertex() => AssertPublishedLayout(transform: null);

    [Fact]
    public void FormatAsPbf_ZAndMOfAQuantizedResponse_AreAbsoluteAtEachVertex()
        => AssertPublishedLayout(new QuantizationTransform(QuantizationTransform.UpperLeft, 0.5, 0.5, 0, 90));

    private void AssertPublishedLayout(QuantizationTransform? transform)
    {
        var (result, coordinates) = EncodeWithZAndM("LINESTRING ZM (0 0 10 100, 1 2 12.5 150, 2 4 15 175)", transform);

        Ordinates(coordinates, offset: 2).Should().Equal(10_000_000, 12_500_000, 15_000_000);
        Ordinates(coordinates, offset: 3).Should().Equal(100_000_000, 150_000_000, 175_000_000);
        DecodeAsPublishedClient(result, coordinates).Should().Equal((0, 0), (1, 2), (2, 4));
    }

    [Theory]
    [InlineData("POLYGON ZM ((0 0 1 5, 0 1 2 6, 1 1 3 7, 1 0 4 8, 0 0 1 5))")]
    [InlineData("MULTIPOINT ZM ((0 0 1 5), (0 1 2 6), (1 1 3 7), (1 0 4 8), (0 0 1 5))")]
    public void FormatAsPbf_ZAndMOfEveryVertexList_AreAbsolute(string wkt)
    {
        var (_, coordinates) = EncodeWithZAndM(wkt, transform: null);

        Ordinates(coordinates, offset: 2).Should().Equal(1_000_000, 2_000_000, 3_000_000, 4_000_000, 1_000_000);
        Ordinates(coordinates, offset: 3).Should().Equal(5_000_000, 6_000_000, 7_000_000, 8_000_000, 5_000_000);
    }

    [Fact]
    public void FormatAsPbf_NoQuantizationParameters_CountsRowsDownFromTheDefaultOrigin()
    {
        var (response, _) = _sut.FormatAsPbf(
            QueryResult<Feature>.Create(1, [Feature.Create(1, CreatePointWkb(10, 45), ImmutableDictionary<string, object?>.Empty)]),
            CreatePointLayer(), true, null, false, false, null, null, null);
        var result = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(response, 2), 1);

        TryGetVarintField(GetFirstLengthDelimitedField(result, 12), 1, out _).Should().BeFalse("upperLeft is the default value");
        ExtractGeometryCoords(response).Should().Equal(10_000_000_000, -45_000_000_000);
    }

    private (byte[] Result, List<long> Coordinates) EncodeWithZAndM(string wkt, QuantizationTransform? transform)
    {
        var geometry = new WKTReader().Read(wkt);
        var wkb = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: true, emitM: true).Write(geometry);
        var (response, _) = _sut.FormatAsPbf(
            QueryResult<Feature>.Create(1, [Feature.Create(1, wkb, ImmutableDictionary<string, object?>.Empty)]),
            CreateLayer([], MetadataV2GeometryType.LineString),
            true, null, true, true, null, null, null, transform);
        return (GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(response, 2), 1), ExtractGeometryCoords(response));
    }

    private static IEnumerable<long> Ordinates(List<long> coordinates, int offset)
        => coordinates.Where((_, index) => index % 4 == offset);

    // The published client libraries do not read quantizeOriginPosition: y always counts down from yTranslate.
    private static List<(double X, double Y)> DecodeAsPublishedClient(byte[] result, List<long> coordinates)
    {
        var transform = GetFirstLengthDelimitedField(result, 12);
        var scale = GetFirstLengthDelimitedField(transform, 2);
        var translate = GetFirstLengthDelimitedField(transform, 3);
        var vertices = new List<(double X, double Y)>();
        long x = 0;
        long y = 0;
        for (var i = 0; i < coordinates.Count; i += 4)
        {
            x += coordinates[i];
            y += coordinates[i + 1];
            vertices.Add((
                Math.Round(ReadDoubleField(translate, 1) + (x * ReadDoubleField(scale, 1)), 6),
                Math.Round(ReadDoubleField(translate, 2) - (y * ReadDoubleField(scale, 2)), 6)));
        }

        return vertices;
    }

    [Fact]
    public async Task FormatAsPbfStream_ReturnCentroid_WritesAQuantizedCentroid()
    {
        var (response, _) = _sut.FormatAsPbfStream(CreateSquare(), SquareLayer, new() { ReturnGeometry = true, ReturnCentroid = true });

        var feature = await ReadFeatureWithSquareCentroidAsync(response);
        FindFirstLengthDelimitedField(feature, 2).Should().NotBeNull();
    }

    [Fact]
    public async Task FormatAsPbfStream_ReturnCentroidWithoutGeometry_WritesOnlyTheCentroid()
    {
        var (response, _) = _sut.FormatAsPbfStream(CreateSquare(), SquareLayer, new() { ReturnCentroid = true });

        var feature = await ReadFeatureWithSquareCentroidAsync(response);
        FindFirstLengthDelimitedField(feature, 2).Should().BeNull();
    }

    [Fact]
    public async Task FormatQueryResultAsync_PbfWithReturnCentroid_WritesTheCentroid()
    {
        var formatter = new QueryFormatter(Options.Create(new LimitsOptions()), _sut, NullLogger<QueryFormatter>.Instance);

        var (response, _) = await formatter.FormatQueryResultAsync(
            CreateSquare(), SquareLayer, format: "pbf", returnGeometry: true, outputSrid: null, returnZ: false, returnM: false,
            geometryPrecision: null, maxAllowableOffset: null, returnCentroid: true);

        await ReadFeatureWithSquareCentroidAsync((IResult)response);
    }

    private static MetadataV2Object SquareLayer => CreateLayer([], MetadataV2GeometryType.Polygon);

    private static QueryResult<Feature> CreateSquare()
    {
        var square = new WKBWriter().Write(new GeometryFactory().ToGeometry(new Envelope(10, 20, 40, 50)));
        return QueryResult<Feature>.Create(1, [Feature.Create(1, square, ImmutableDictionary<string, object?>.Empty)]);
    }

    private static async Task<byte[]> ReadFeatureWithSquareCentroidAsync(IResult response)
    {
        using var body = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Response.Body = body;
        await response.ExecuteAsync(context);

        var result = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(body.ToArray(), 2), 1);
        var scale = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(result, 12), 2);
        var outputFeature = GetFirstLengthDelimitedField(result, 15);
        var centroid = GetFirstLengthDelimitedField(outputFeature, 4);
        var coordinates = DecodePackedSInt64Values(GetFirstLengthDelimitedField(centroid, 3));

        GetFirstLengthDelimitedField(centroid, 2).Should().Equal(1);
        coordinates.Should().HaveCount(2);
        (coordinates[0] * ReadDoubleField(scale, 1)).Should().BeApproximately(15, 1e-6);
        (coordinates[1] * ReadDoubleField(scale, 2)).Should().BeApproximately(-45, 1e-6);
        return outputFeature;
    }

    [Fact]
    public void FormatAsPbf_BlobAttribute_EncodesBytesValueField8()
    {
        var layer = CreateLayer(
            [new MetadataV2Field { Name = "payload", Type = MetadataV2FieldType.Binary }],
            MetadataV2GeometryType.Point);
        var expectedBytes = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x42 };
        var feature = Feature.Create(
            1,
            geometry: null,
            ImmutableDictionary<string, object?>.Empty.Add("payload", expectedBytes));

        var (payload, contentType) = _sut.FormatAsPbf(
            QueryResult<Feature>.Create(1, [feature]),
            layer,
            returnGeometry: false,
            outputSrid: null,
            returnZ: false,
            returnM: false,
            geometryPrecision: null,
            maxAllowableOffset: null,
            outFields: ["payload"]);

        contentType.Should().Be("application/x-protobuf");
        var result = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(payload, 2), 1);
        var outputFeature = GetFirstLengthDelimitedField(result, 15);
        var attribute = GetFirstLengthDelimitedField(outputFeature, 1, 0);

        GetFirstLengthDelimitedField(attribute, 8).Should().Equal(expectedBytes);
        FindFirstLengthDelimitedField(attribute, 1).Should().BeNull("blobs must not fall back to string_value");
    }

    [Fact]
    public void FormatAsPbf_EmptyBlobAttribute_EmitsExplicitEmptyBytesValueField8()
    {
        var layer = CreateLayer(
            [new MetadataV2Field { Name = "payload", Type = MetadataV2FieldType.Binary }],
            MetadataV2GeometryType.Point);
        var feature = Feature.Create(
            1,
            geometry: null,
            ImmutableDictionary<string, object?>.Empty.Add("payload", Array.Empty<byte>()));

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

        var result = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(payload, 2), 1);
        var outputFeature = GetFirstLengthDelimitedField(result, 15);
        var attribute = GetFirstLengthDelimitedField(outputFeature, 1, 0);

        var rawBytes = FindFirstLengthDelimitedField(attribute, 8);
        rawBytes.Should().NotBeNull();
        rawBytes.Should().BeEmpty();
        TryGetVarintField(attribute, 10, out _).Should().BeFalse("empty byte[] is not null");
    }

    [Fact]
    public void FormatAsPbf_RequestedOutputSrid_EchoesWkidAndLatestWkid()
    {
        var layer = CreatePointLayer();
        var feature = Feature.Create(1, CreatePointWkb(0, 0), ImmutableDictionary<string, object?>.Empty);

        var (payload, contentType) = _sut.FormatAsPbf(
            QueryResult<Feature>.Create(1, [feature]),
            layer,
            returnGeometry: true,
            outputSrid: 3857,
            returnZ: false,
            returnM: false,
            geometryPrecision: null,
            maxAllowableOffset: null,
            outFields: null,
            requestedOutputSrid: 102100);

        contentType.Should().Be("application/x-protobuf");
        var result = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(payload, 2), 1);
        var spatialReference = GetFirstLengthDelimitedField(result, 8);
        GetFirstVarintField(spatialReference, 1).Should().Be(102100UL);
        GetFirstVarintField(spatialReference, 2).Should().Be(3857UL);
    }

    [Fact]
    public async Task FormatAsPbfStream_RequestedOutputSrid_EchoesWkidAndLatestWkid()
    {
        var layer = CreatePointLayer();
        var feature = Feature.Create(1, CreatePointWkb(0, 0), ImmutableDictionary<string, object?>.Empty);

        var (streamResult, contentType) = _sut.FormatAsPbfStream(
            QueryResult<Feature>.Create(1, [feature]),
            layer,
            new PbfStreamEncodingOptions
            {
                ReturnGeometry = true,
                OutputSrid = 3857,
                RequestedOutputSrid = 102100
            });

        contentType.Should().Be("application/x-protobuf");
        var httpContext = new DefaultHttpContext();
        await using var body = new MemoryStream();
        httpContext.Response.Body = body;
        await streamResult.ExecuteAsync(httpContext);

        var payload = body.ToArray();
        var result = GetFirstLengthDelimitedField(GetFirstLengthDelimitedField(payload, 2), 1);
        var spatialReference = GetFirstLengthDelimitedField(result, 8);
        GetFirstVarintField(spatialReference, 1).Should().Be(102100UL);
        GetFirstVarintField(spatialReference, 2).Should().Be(3857UL);
    }

    [Fact]
    public void FormatEmptyExtentAsPbf_ZeroCount_EmitsExtentCountResultWithoutEnvelope()
    {
        var (payload, contentType) = PbfQueryFormatter.FormatEmptyExtentAsPbf(0);

        contentType.Should().Be("application/x-protobuf");
        var queryResult = GetFirstLengthDelimitedField(payload, 2);
        var extentCountResult = GetFirstLengthDelimitedField(queryResult, 4);
        FindFirstLengthDelimitedField(extentCountResult, 1).Should().BeNull();
        GetFirstVarintField(extentCountResult, 2).Should().Be(0UL);
    }

    private static byte[]? FindFirstLengthDelimitedField(ReadOnlySpan<byte> message, int fieldNumber)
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
                    offset += 8;
                    break;
                case 2:
                    var length = checked((int)ReadVarint(message, ref offset));
                    if ((int)(tag >> 3) == fieldNumber)
                    {
                        return message.Slice(offset, length).ToArray();
                    }

                    offset += length;
                    break;
                case 5:
                    offset += 4;
                    break;
                default:
                    throw new InvalidOperationException("Unexpected protobuf wire type.");
            }
        }

        return null;
    }
}

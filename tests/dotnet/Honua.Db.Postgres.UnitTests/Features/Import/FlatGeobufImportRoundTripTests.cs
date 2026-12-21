// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using Honua.Core.Features.FeatureExport;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using HonuaFeature = Honua.Core.Features.FeatureStore.Domain.Feature;
using IFeature = NetTopologySuite.Features.IFeature;

namespace Honua.Db.Postgres.Tests.Features.Import;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class FlatGeobufImportRoundTripTests
{
    [Fact]
    public async Task ReadStreamingAsync_HonuaExportWithEveryFieldType_ImportsEveryValue()
    {
        var resource = Resource(
            Field("name", MetadataV2FieldType.String),
            Field("count", MetadataV2FieldType.Integer),
            Field("total", MetadataV2FieldType.BigInteger),
            Field("ratio", MetadataV2FieldType.Float),
            Field("amount", MetadataV2FieldType.Double),
            Field("active", MetadataV2FieldType.Boolean),
            Field("tags", MetadataV2FieldType.Json),
            Field("thumbnail", MetadataV2FieldType.Binary));
        var attributes = ImmutableDictionary<string, object?>.Empty
            .Add("name", "Kahului")
            .Add("count", 7)
            .Add("total", 9_000_000_000L)
            .Add("ratio", 0.5f)
            .Add("amount", 12.25d)
            .Add("active", true)
            .Add("tags", JsonElement.Parse("""{"zone":"R-1","lots":[1,2]}"""))
            .Add("thumbnail", new byte[] { 0x00, 0xFF, 0x10 });
        var payload = FlatGeobufFeatureWriter.Write(
            [HonuaFeature.Create(1, Point(-156.47, 20.89), attributes)],
            new FlatGeobufFeatureWriter.ExportOptions
            {
                Resource = resource,
                Query = new FeatureQuery(),
                ProjectedFields = resource.SchemaFields,
                OutputSrid = 4326
            },
            CancellationToken.None);

        var feature = (await ReadAsync(payload)).Should().ContainSingle().Subject;

        feature.Geometry.Should().BeOfType<Point>().Which.X.Should().Be(-156.47);
        feature.Attributes["name"].Should().Be("Kahului");
        feature.Attributes["count"].Should().Be(7);
        feature.Attributes["total"].Should().Be(9_000_000_000L);
        feature.Attributes["ratio"].Should().Be(0.5f);
        feature.Attributes["amount"].Should().Be(12.25d);
        feature.Attributes["active"].Should().Be(true);
        var tags = feature.Attributes["tags"].Should().BeOfType<JsonElement>().Subject;
        tags.GetProperty("zone").GetString().Should().Be("R-1");
        tags.GetProperty("lots").GetArrayLength().Should().Be(2);
        feature.Attributes["thumbnail"].Should().BeOfType<byte[]>().Which.Should().Equal(0x00, 0xFF, 0x10);
    }

    [Fact]
    public async Task ReadStreamingAsync_TruncatedBinaryValue_ReportsADamagedFile()
    {
        var resource = Resource(Field("thumbnail", MetadataV2FieldType.Binary));
        var payload = FlatGeobufFeatureWriter.Write(
            [HonuaFeature.Create(1, Point(0, 0), ImmutableDictionary<string, object?>.Empty.Add("thumbnail", new byte[] { 1, 2, 3 }))],
            new FlatGeobufFeatureWriter.ExportOptions
            {
                Resource = resource,
                Query = new FeatureQuery(),
                ProjectedFields = resource.SchemaFields,
                OutputSrid = 4326
            },
            CancellationToken.None);
        var lengthPrefix = FindBinaryLengthPrefix(payload, valueLength: 3);
        BitConverter.GetBytes(1_000).CopyTo(payload, lengthPrefix);

        var act = () => ReadAsync(payload);

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*damaged*");
    }

    [Fact]
    public async Task ReadStreamingAsync_UnknownFeatureCountWithDefaultIndexNodeSize_ReadsFeaturesAfterTheHeader()
    {
        var header = new Google.FlatBuffers.FlatBufferBuilder(256);
        header.FinishSizePrefixed(FlatGeobuf.Header.Pack(header, new FlatGeobuf.HeaderT
        {
            GeometryType = FlatGeobuf.GeometryType.Point,
            FeaturesCount = 0,
            IndexNodeSize = 16
        }).Value);
        var feature = new Google.FlatBuffers.FlatBufferBuilder(256);
        feature.FinishSizePrefixed(FlatGeobuf.Feature.Pack(feature, new FlatGeobuf.FeatureT
        {
            Geometry = new FlatGeobuf.GeometryT { Type = FlatGeobuf.GeometryType.Point, Xy = [3.0, 4.0] }
        }).Value);
        byte[] payload = [.. FlatGeobuf.Constants.MagicBytes, .. header.SizedByteArray(), .. feature.SizedByteArray()];

        var point = (await ReadAsync(payload)).Should().ContainSingle().Which.Geometry.Should().BeOfType<Point>().Subject;

        (point.X, point.Y).Should().Be((3.0, 4.0));
    }

    private static int FindBinaryLengthPrefix(byte[] payload, int valueLength)
    {
        byte[] encoded = [.. BitConverter.GetBytes(valueLength), 1, 2, 3];
        return payload.AsSpan().IndexOf(encoded);
    }

    private static async Task<List<IFeature>> ReadAsync(byte[] payload)
    {
        await using var stream = new MemoryStream(payload);
        var features = new List<IFeature>();
        await foreach (var feature in FlatGeobufFormatReader.ReadStreamingAsync(stream, CancellationToken.None))
        {
            features.Add(feature);
        }

        return features;
    }

    private static byte[] Point(double x, double y)
        => new WKBWriter().Write(new GeometryFactory().CreatePoint(new Coordinate(x, y)));

    private static MetadataV2Object Resource(params MetadataV2Field[] fields)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-round-trip", Name = "Round trip" },
            Type = MetadataV2ObjectType.FeatureDataset,
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = MetadataV2GeometryType.Point,
                PrimaryGeometryField = "shape",
            },
            SchemaFields =
            [
                Field("objectid", MetadataV2FieldType.Integer),
                Field("shape", MetadataV2FieldType.Geometry),
                .. fields,
            ],
        };

    private static MetadataV2Field Field(string name, MetadataV2FieldType type)
        => new() { Name = name, Type = type, Nullable = true };
}

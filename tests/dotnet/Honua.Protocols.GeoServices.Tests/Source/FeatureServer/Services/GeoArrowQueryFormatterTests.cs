// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using static Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services.FormatterTestResources;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services;

public sealed class GeoArrowQueryFormatterTests
{
    private const string FixtureFileName = "honua-server-geoarrow-02-point.arrow";

    [UnitTheory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(7)]
    public async Task FormatAsGeoArrowAsync_EmptyXyzWithReturnZFalse_WritesXy(int type)
    {
        var input = new byte[9];
        input[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(1), (uint)(type + 1000));
        var feature = Feature.Create(1, input, ImmutableDictionary<string, object?>.Empty);
        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]), CreateResource(), true, 4326,
            false, false, new GeometryLimits());
        using var reader = new ArrowStreamReader(new MemoryStream(payload));
        using var batch = await reader.ReadNextRecordBatchAsync();
        var wkb = ((BinaryArray)batch!.Column("geometry")).GetBytes(0).ToArray();
        BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1)).Should().Be((uint)type);
    }

    [UnitTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FormatAsGeoArrowAsync_WithCorruptWkb_RejectsOnlyWhenGeometryRequested(bool returnGeometry)
    {
        var feature = Feature.Create(1, [0xFF, 0xFE, 0, 1, 2, 3], ImmutableDictionary<string, object?>.Empty);
        var action = async () => await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]), CreateResource(), returnGeometry, 4326,
            returnZ: false, returnM: false, new GeometryLimits());
        if (returnGeometry)
        {
            await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("Invalid geometry data for export.");
        }
        else
        {
            await action.Should().NotThrowAsync();
        }
    }

    [UnitTheory]
    [InlineData(3, false, "Polygon")]
    [InlineData(3, true, "Polygon")]
    [InlineData(4, false, "MultiPoint")]
    [InlineData(4, true, "MultiPoint")]
    [InlineData(5, false, "MultiLineString")]
    [InlineData(5, true, "MultiLineString")]
    [InlineData(6, false, "MultiPolygon")]
    [InlineData(6, true, "MultiPolygon")]
    [InlineData(7, false, "GeometryCollection")]
    [InlineData(7, true, "GeometryCollection")]
    public async Task FormatAsGeoArrowAsync_EmptyWkbDeclaredDimensions_PreservesTypeAndMetadata(int type, bool hasZ, string geometryType)
    {
        var input = new byte[9];
        input[0] = 1;
        var expectedType = (uint)(type + (hasZ ? 1000 : 0));
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(1, 4), expectedType);
        var feature = Feature.Create(1, input, ImmutableDictionary<string, object?>.Empty);
        var resource = CreateResourceWithGeometryType(Enum.Parse<MetadataV2GeometryType>(geometryType));
        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]), resource, true, 4326, true, false, new GeometryLimits());
        using var reader = new ArrowStreamReader(new MemoryStream(payload));
        using var batch = await reader.ReadNextRecordBatchAsync();
        var wkb = ((BinaryArray)batch!.Column("geometry")).GetBytes(0).ToArray();
        BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1, 4)).Should().Be(expectedType);
        new WKBReader().Read(wkb).IsEmpty.Should().BeTrue();
        using var geo = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        geo.RootElement.GetProperty("columns").GetProperty("geometry").GetProperty("geometry_types")
            .EnumerateArray().Select(value => value.GetString())
            .Should().Equal(geometryType + (hasZ ? " Z" : string.Empty));
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FormatAsGeoArrowAsync_XyCollectionWithEmptyPolygon_DoesNotInventZ(bool includeEmptyPolygon)
    {
        var input = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: false, emitM: false)
            .Write(new GeometryCollection(includeEmptyPolygon
                ? [new Polygon(new LinearRing(System.Array.Empty<Coordinate>())), new Point(1, 2)]
                : [new Point(1, 2)]));
        var feature = Feature.Create(1, input, ImmutableDictionary<string, object?>.Empty);
        var resource = CreateResourceWithGeometryType(MetadataV2GeometryType.GeometryCollection);
        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]), resource, true, 4326, true, false, new GeometryLimits());
        using var reader = new ArrowStreamReader(new MemoryStream(payload));
        using var batch = await reader.ReadNextRecordBatchAsync();
        var wkb = ((BinaryArray)batch!.Column("geometry")).GetBytes(0).ToArray();
        BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1, 4)).Should().Be(7);
        using var geo = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        geo.RootElement.GetProperty("columns").GetProperty("geometry").GetProperty("geometry_types")
            .EnumerateArray().Select(value => value.GetString()).Should().Equal("GeometryCollection");
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_XyCollectionWithXyzChild_PreservesNestedZ()
    {
        var child = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: true, emitM: false)
            .Write(new Point(new CoordinateZ(1, 2, 3)));
        var input = new byte[9 + child.Length];
        input[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(1, 4), 7);
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(5, 4), 1);
        child.CopyTo(input, 9);
        var feature = Feature.Create(1, input, ImmutableDictionary<string, object?>.Empty);
        var resource = CreateResourceWithGeometryType(MetadataV2GeometryType.GeometryCollection);
        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]), resource, true, 4326, true, false, new GeometryLimits());
        using var reader = new ArrowStreamReader(new MemoryStream(payload));
        using var batch = await reader.ReadNextRecordBatchAsync();
        var wkb = ((BinaryArray)batch!.Column("geometry")).GetBytes(0).ToArray();
        BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1, 4)).Should().Be(1007);
        new WKBReader().Read(wkb).Coordinate.Z.Should().Be(3);
        using var geo = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        geo.RootElement.GetProperty("columns").GetProperty("geometry").GetProperty("geometry_types")
            .EnumerateArray().Select(value => value.GetString()).Should().Equal("GeometryCollection Z");
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_XymGeometry_DoesNotAdvertiseZ()
    {
        var input = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: false, emitM: true)
            .Write(new Point(new CoordinateM(1, 2, 3)));
        var feature = Feature.Create(1, input, ImmutableDictionary<string, object?>.Empty);
        var resource = CreateResource();
        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]), resource, true, 4326, true, false, new GeometryLimits());
        using var reader = new ArrowStreamReader(new MemoryStream(payload));
        using var batch = await reader.ReadNextRecordBatchAsync();
        var wkb = ((BinaryArray)batch!.Column("geometry")).GetBytes(0).ToArray();
        BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1, 4)).Should().Be(1);
        using var geo = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        geo.RootElement.GetProperty("columns").GetProperty("geometry").GetProperty("geometry_types")
            .EnumerateArray().Select(value => value.GetString()).Should().Equal("Point");
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_ExcludedRuntimeGeometryAttribute_DoesNotAppendGeneratedColumnArray()
    {
        var resource = CreateResource(new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String });
        var feature = Feature.Create(1, CreatePointWkb(10, 20),
            new Dictionary<string, object?> { ["name"] = "retained", ["geometry"] = "excluded" }.ToImmutableDictionary());
        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]), resource, true, 4326, false, false,
            new GeometryLimits(), outFields: ["name"]);
        using var reader = new ArrowStreamReader(new MemoryStream(payload));
        using var batch = await reader.ReadNextRecordBatchAsync();
        reader.Schema.FieldsList.Select(field => field.Name).Should().Equal("objectid", "name", "geometry");
        ((StringArray)batch!.Column("name")).GetString(0).Should().Be("retained");
        var geometry = new WKBReader().Read(((BinaryArray)batch.Column("geometry")).GetBytes(0).ToArray());
        geometry.Coordinate.X.Should().Be(10);
        geometry.Coordinate.Y.Should().Be(20);
    }

    [UnitTheory]
    [InlineData("geometry", true)]
    [InlineData("Geometry", true)]
    [InlineData("geometry", false)]
    public async Task FormatAsGeoArrowAsync_AttributeMatchesGeneratedColumn_PreservesAttributeAndGeometry(string attributeName, bool declared)
    {
        var fields = new[] { attributeName, attributeName + "_1", attributeName + "_2" };
        var resource = declared
            ? CreateResource(fields.Select(name => new MetadataV2Field { Name = name, Type = MetadataV2FieldType.String }).ToArray())
            : CreateResource();
        var feature = Feature.Create(1, CreatePointWkb(10, 20),
            fields.ToImmutableDictionary(name => name, name => (object?)("retained:" + name)));
        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]), resource, true, 4326, false, false, new GeometryLimits());
        using var reader = new ArrowStreamReader(new MemoryStream(payload));
        using var batch = await reader.ReadNextRecordBatchAsync();
        foreach (var name in fields)
        {
            ((StringArray)batch!.Column(name)).GetString(0).Should().Be("retained:" + name);
        }
        reader.Schema.FieldsList.Select(field => field.Name).Should().OnlyHaveUniqueItems();
        using var geo = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        var geometryName = geo.RootElement.GetProperty("primary_column").GetString()!;
        fields.Should().NotContain(geometryName);
        var geometry = new WKBReader().Read(((BinaryArray)batch!.Column(geometryName)).GetBytes(0).ToArray());
        geometry.Coordinate.X.Should().Be(10);
        geometry.Coordinate.Y.Should().Be(20);
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_AmbiguousRuntimeAttributeNames_RejectsBeforeEncoding()
    {
        var feature = Feature.Create(1, null,
            new Dictionary<string, object?> { ["distance"] = 1d, ["Distance"] = 2d }.ToImmutableDictionary());
        var act = () => GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]), CreateResource(), false, 4326, false, false, new GeometryLimits());
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*ambiguous attribute name*");
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_DeclaredXyzWithNaNZ_PreservesWkbDimensionAndMetadata()
    {
        var input = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: true, emitM: false)
            .Write(new Point(new CoordinateZ(1, 2, double.NaN)));
        var feature = Feature.Create(1, input, ImmutableDictionary<string, object?>.Empty);
        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]), CreateResource(), true, 4326, true, false, new GeometryLimits());
        using var reader = new ArrowStreamReader(new MemoryStream(payload));
        using var batch = await reader.ReadNextRecordBatchAsync();
        var wkb = ((BinaryArray)batch!.Column("geometry")).GetBytes(0).ToArray();
        BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1, 4)).Should().Be(1001);
        using var geo = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        geo.RootElement.GetProperty("columns").GetProperty("geometry").GetProperty("geometry_types")
            .EnumerateArray().Select(value => value.GetString()).Should().Equal("Point Z");
    }

    [UnitTheory]
    [InlineData("GEOMETRYCOLLECTION Z (GEOMETRYCOLLECTION Z (POINT Z (1 2 3)))", true)]
    [InlineData("GEOMETRYCOLLECTION Z (GEOMETRYCOLLECTION Z (POINT Z (1 2 3)))", false)]
    [InlineData("GEOMETRYCOLLECTION Z (MULTIPOINT Z ((1 2 3), (4 5 6)))", true)]
    [InlineData("GEOMETRYCOLLECTION Z (MULTIPOINT Z ((1 2 3), (4 5 6)))", false)]
    [InlineData("GEOMETRYCOLLECTION Z (MULTILINESTRING Z ((1 2 3, 4 5 6)))", true)]
    [InlineData("GEOMETRYCOLLECTION Z (MULTILINESTRING Z ((1 2 3, 4 5 6)))", false)]
    [InlineData("GEOMETRYCOLLECTION Z (MULTIPOLYGON Z (((1 2 3, 4 2 6, 4 5 9, 1 2 3))))", true)]
    [InlineData("GEOMETRYCOLLECTION Z (MULTIPOLYGON Z (((1 2 3, 4 2 6, 4 5 9, 1 2 3))))", false)]
    public async Task FormatAsGeoArrowAsync_NestedXyzCollections_PreservesRequestedDimensionsAndMetadata(string wkt, bool returnZ)
    {
        var source = new WKTReader().Read(wkt);
        var inputWkb = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: true, emitM: false).Write(source);
        var feature = Feature.Create(1, inputWkb, ImmutableDictionary<string, object?>.Empty);
        var resource = CreateResourceWithGeometryType(MetadataV2GeometryType.GeometryCollection);
        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]), resource, true, 4326, returnZ, false, new GeometryLimits());
        using var reader = new ArrowStreamReader(new MemoryStream(payload));
        using var batch = await reader.ReadNextRecordBatchAsync();
        var metadata = reader.Schema.Metadata;
        reader.Schema.GetFieldByName("geometry").Metadata["ARROW:extension:name"].Should().Be("geoarrow.wkb");
        var decoded = new WKBReader().Read(((BinaryArray)batch!.Column("geometry")).GetBytes(0).ToArray());
        decoded.GeometryType.Should().Be(source.GeometryType);
        decoded.Coordinates.Select(coordinate => (coordinate.X, coordinate.Y))
            .Should().Equal(source.Coordinates.Select(coordinate => (coordinate.X, coordinate.Y)));
        if (returnZ)
        {
            decoded.Coordinates.Select(coordinate => coordinate.Z)
                .Should().Equal(source.Coordinates.Select(coordinate => coordinate.Z));
        }
        else
        {
            decoded.Coordinates.Should().OnlyContain(coordinate => double.IsNaN(coordinate.Z));
        }
        using var geo = JsonDocument.Parse(metadata["geo"]);
        geo.RootElement.GetProperty("columns").GetProperty("geometry").GetProperty("geometry_types")
            .EnumerateArray().Select(value => value.GetString())
            .Should().Equal(returnZ ? "GeometryCollection Z" : "GeometryCollection");
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_EmptyXyzPoint_PreservesEmptyGeometryDistinctFromNull()
    {
        var source = new WKTReader().Read("POINT Z EMPTY");
        var inputWkb = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: true, emitM: false).Write(source);
        var features = ImmutableArray.Create(
            Feature.Create(1, inputWkb, ImmutableDictionary<string, object?>.Empty),
            Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty));
        var resource = CreateResource();
        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(2, features), resource, true, 4326, true, false, new GeometryLimits());
        using var reader = new ArrowStreamReader(new MemoryStream(payload));
        using var batch = await reader.ReadNextRecordBatchAsync();
        var metadata = reader.Schema.Metadata;
        reader.Schema.GetFieldByName("geometry").Metadata["ARROW:extension:name"].Should().Be("geoarrow.wkb");
        var geometries = (BinaryArray)batch!.Column("geometry");
        geometries.IsNull(0).Should().BeFalse("an empty geometry is a valid value distinct from null");
        geometries.IsNull(1).Should().BeTrue();
        var emptyWkb = geometries.GetBytes(0).ToArray();
        BinaryPrimitives.ReadUInt32LittleEndian(emptyWkb.AsSpan(1, 4)).Should().Be(1001);
        using var geo = JsonDocument.Parse(metadata["geo"]);
        geo.RootElement.GetProperty("columns").GetProperty("geometry").GetProperty("geometry_types")
            .EnumerateArray().Select(value => value.GetString()).Should().Equal("Point Z");
        var decoded = new WKBReader().Read(emptyWkb);
        decoded.Should().BeOfType<Point>();
        decoded.IsEmpty.Should().BeTrue();
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_CalendarDates_UseDate32AndPreserveNulls()
    {
        var resource = CreateResource(
            new MetadataV2Field { Name = "day", Type = MetadataV2FieldType.Date },
            new MetadataV2Field { Name = "timestamp", Type = MetadataV2FieldType.DateTime });
        object?[] values = ["2024-02-28", new DateOnly(2024, 2, 29),
            new DateTimeOffset(2024, 3, 1, 0, 0, 0, TimeSpan.FromHours(14)), null];
        var timestamp = new DateTimeOffset(2024, 2, 29, 12, 0, 0, TimeSpan.Zero);
        var features = values.Select((value, index) => Feature.Create(index + 1, null,
            new Dictionary<string, object?> { ["day"] = value, ["timestamp"] = timestamp }.ToImmutableDictionary())).ToImmutableArray();
        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(features.Length, features), resource, false, null, false, false, new GeometryLimits());

        using var reader = new ArrowStreamReader(new MemoryStream(payload));
        using var batch = await reader.ReadNextRecordBatchAsync();
        reader.Schema.GetFieldByName("day").DataType.Should().BeOfType<Date32Type>();
        reader.Schema.GetFieldByName("timestamp").DataType.Should().BeOfType<TimestampType>();
        var dates = batch!.Column("day").Should().BeOfType<Date32Array>().Subject;
        dates.GetDateTime(0).Should().Be(new DateTime(2024, 2, 28));
        dates.GetDateTime(1).Should().Be(new DateTime(2024, 2, 29));
        dates.GetDateTime(2).Should().Be(new DateTime(2024, 3, 1));
        dates.IsNull(3).Should().BeTrue();
        batch.Column("timestamp").Should().BeOfType<TimestampArray>().Subject.GetTimestamp(0).Should().Be(timestamp);
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_DateTimeWithMicroseconds_PreservesMicroseconds()
    {
        var resource = CreateResource(
            new MetadataV2Field { Name = "observed_at", Type = MetadataV2FieldType.DateTime });
        // PostgreSQL timestamptz stores microseconds. 123456 µs is 1_234_560 ticks.
        var instant = new DateTimeOffset(2024, 6, 15, 12, 34, 56, TimeSpan.Zero).AddTicks(1_234_560);
        var feature = Feature.Create(
            1,
            null,
            new Dictionary<string, object?> { ["observed_at"] = instant }.ToImmutableDictionary());

        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]),
            resource,
            returnGeometry: false,
            outputSrid: null,
            returnZ: false,
            returnM: false,
            new GeometryLimits());

        using var reader = new ArrowStreamReader(new MemoryStream(payload));
        using var batch = await reader.ReadNextRecordBatchAsync();
        var stored = batch!.Column("observed_at").Should().BeOfType<TimestampArray>().Subject.GetTimestamp(0);
        stored.Should().Be(instant);
        reader.Schema.GetFieldByName("observed_at").DataType
            .Should().BeOfType<TimestampType>()
            .Which.Unit.Should().Be(TimeUnit.Microsecond);
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_WithFeatures_WritesReadableArrowStreamWithGeoMetadata()
    {
        var layer = CreateLayer(
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 255 },
            new MetadataV2Field { Name = "created", Type = MetadataV2FieldType.DateTime });
        var feature = Feature.Create(
            1,
            CreatePointWkb(-157.8583, 21.3069),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["name"] = "Honolulu Harbor",
                ["created"] = new DateTimeOffset(2024, 01, 02, 03, 04, 05, TimeSpan.Zero)
            }.ToImmutableDictionary());

        var (payload, contentType) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]),
            layer,
            returnGeometry: true,
            outputSrid: 4326,
            returnZ: false,
            returnM: false,
            geometryLimits: new GeometryLimits());

        contentType.Should().Be("application/vnd.apache.arrow.stream");

        using var stream = new MemoryStream(payload);
        using var reader = new ArrowStreamReader(stream);
        var batch = await reader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        batch!.Length.Should().Be(1);

        // Verify schema fields
        var schema = reader.Schema;
        schema.FieldsList.Select(f => f.Name)
            .Should().Equal("objectid", "name", "created", "geometry");

        // Verify GeoArrow extension metadata on geometry field (golden content)
        var geometryField = schema.GetFieldByName("geometry");
        geometryField.Metadata.Should().ContainKey("ARROW:extension:name");
        geometryField.Metadata["ARROW:extension:name"].Should().Be("geoarrow.wkb");
        geometryField.Metadata.Should().ContainKey("ARROW:extension:metadata");
        geometryField.Metadata["ARROW:extension:metadata"].Should().Be(ExpectedWgs84ExtensionMetadata());

        // Verify schema-level geo metadata
        schema.Metadata.Should().ContainKey("geo");
        using var geoDoc = JsonDocument.Parse(schema.Metadata["geo"]);
        geoDoc.RootElement.GetProperty("primary_column").GetString().Should().Be("geometry");
        geoDoc.RootElement.GetProperty("version").GetString().Should().Be("1.1.0");
        geoDoc.RootElement.GetProperty("columns").GetProperty("geometry")
            .GetProperty("geometry_types").EnumerateArray()
            .Select(e => e.GetString()).Should().Equal("Point");
        using var extensionDoc = JsonDocument.Parse(geometryField.Metadata["ARROW:extension:metadata"]);
        geoDoc.RootElement.GetProperty("columns").GetProperty("geometry").GetProperty("crs").GetRawText()
            .Should().Be(extensionDoc.RootElement.GetProperty("crs").GetRawText());

        // Verify attribute values
        var nameArray = batch.Column("name").Should().BeOfType<StringArray>().Which;
        nameArray.GetString(0).Should().Be("Honolulu Harbor");

        // Verify geometry is readable WKB
        var geometryArray = batch.Column("geometry").Should().BeOfType<BinaryArray>().Which;
        var wkb = geometryArray.GetBytes(0).ToArray();
        var point = new WKBReader().Read(wkb);
        point.Should().BeOfType<Point>();
        ((Point)point).X.Should().BeApproximately(-157.8583, 0.0001);
        ((Point)point).Y.Should().BeApproximately(21.3069, 0.0001);
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_WithMetadataV2Object_WritesReadableArrowStreamWithGeoMetadata()
    {
        var resource = CreateResource(
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 255 },
            new MetadataV2Field { Name = "created", Type = MetadataV2FieldType.DateTime });
        var feature = Feature.Create(
            1,
            CreatePointWkb(-157.8583, 21.3069),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["name"] = "Honolulu Harbor",
                ["created"] = new DateTimeOffset(2024, 01, 02, 03, 04, 05, TimeSpan.Zero)
            }.ToImmutableDictionary());

        var (payload, contentType) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]),
            resource,
            returnGeometry: true,
            outputSrid: 4326,
            returnZ: false,
            returnM: false,
            geometryLimits: new GeometryLimits());

        contentType.Should().Be("application/vnd.apache.arrow.stream");
        using var stream = new MemoryStream(payload);
        using var reader = new ArrowStreamReader(stream);
        var batch = await reader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        batch!.Length.Should().Be(1);
        reader.Schema.FieldsList.Select(f => f.Name)
            .Should().Equal("objectid", "name", "created", "geometry");

        var geometryField = reader.Schema.GetFieldByName("geometry");
        geometryField.Metadata["ARROW:extension:name"].Should().Be("geoarrow.wkb");
        reader.Schema.Metadata.Should().ContainKey("geo");
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_WithUntypedGeometry_EmitsEmptyGeometryTypes()
    {
        var resource = CreateResourceWithGeometryType(
            MetadataV2GeometryType.Mixed,
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false });
        var feature = Feature.Create(
            1,
            CreatePointWkb(1, 2),
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());

        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]),
            resource,
            returnGeometry: true,
            outputSrid: 4326,
            returnZ: false,
            returnM: false,
            geometryLimits: new GeometryLimits());

        using var reader = new ArrowStreamReader(new MemoryStream(payload));
        using var geoDoc = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        geoDoc.RootElement.GetProperty("columns").GetProperty("geometry")
            .GetProperty("geometry_types").EnumerateArray().Should().BeEmpty();
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_WithMixed2DAnd3DPage_AdvertisesBothGeometryTypes()
    {
        var resource = CreateResource(
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false });
        var features = new[]
        {
            Feature.Create(1, CreatePointWkb(1, 2),
                new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary()),
            Feature.Create(2, CreatePointWkbWithZm(3, 4, 5, double.NaN),
                new Dictionary<string, object?> { ["objectid"] = 2L }.ToImmutableDictionary())
        };

        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(2, [.. features]),
            resource,
            returnGeometry: true,
            outputSrid: 4326,
            returnZ: true,
            returnM: false,
            geometryLimits: new GeometryLimits());

        using var reader = new ArrowStreamReader(new MemoryStream(payload));
        using var geoDoc = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        geoDoc.RootElement.GetProperty("columns").GetProperty("geometry")
            .GetProperty("geometry_types").EnumerateArray()
            .Select(element => element.GetString()).Should().Equal("Point", "Point Z");
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_EmptyResult_PreservesRequestedSchema()
    {
        var layer = CreateLayer(
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 255 },
            new MetadataV2Field { Name = "created", Type = MetadataV2FieldType.DateTime });

        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Empty(),
            layer,
            returnGeometry: true,
            outputSrid: 4326,
            returnZ: false,
            returnM: false,
            geometryLimits: new GeometryLimits(),
            outFields: ["name", "created"]);

        using var stream = new MemoryStream(payload);
        using var reader = new ArrowStreamReader(stream);

        // Schema should be present even with no data
        reader.Schema.FieldsList.Select(f => f.Name)
            .Should().Equal("objectid", "name", "created", "geometry");

        var batch = await reader.ReadNextRecordBatchAsync();
        batch.Should().NotBeNull();
        batch!.Length.Should().Be(0);
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_AppliesGeometryPrecisionAndDimensionFiltering()
    {
        var layer = CreateLayer(new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false });
        var feature = Feature.Create(
            1,
            CreatePointWkbWithZm(1.2349, 2.3451, 3.4567, 4.5678),
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());

        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]),
            layer,
            returnGeometry: true,
            outputSrid: 4326,
            returnZ: false,
            returnM: false,
            geometryLimits: new GeometryLimits { MaxCoordinatePrecision = 2 });

        using var stream = new MemoryStream(payload);
        using var reader = new ArrowStreamReader(stream);
        var batch = await reader.ReadNextRecordBatchAsync();

        var geometryArray = batch!.Column("geometry") as BinaryArray;
        var wkb = geometryArray!.GetBytes(0).ToArray();
        var geometry = new WKBReader().Read(wkb);
        var point = geometry.Should().BeOfType<Point>().Subject;

        point.X.Should().Be(1.23);
        point.Y.Should().Be(2.35);
        double.IsNaN(point.Coordinate.Z).Should().BeTrue();
        double.IsNaN(point.Coordinate.M).Should().BeTrue();
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_NullGeometry_WritesNullInGeometryColumn()
    {
        var layer = CreateLayer(new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false });
        var feature = Feature.Create(
            1,
            null,
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());

        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]),
            layer,
            returnGeometry: true,
            outputSrid: 4326,
            returnZ: false,
            returnM: false,
            geometryLimits: new GeometryLimits());

        using var stream = new MemoryStream(payload);
        using var reader = new ArrowStreamReader(stream);
        var batch = await reader.ReadNextRecordBatchAsync();

        var geometryArray = batch!.Column("geometry") as BinaryArray;
        geometryArray!.IsNull(0).Should().BeTrue();
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_FieldTypeMappings_CorrectArrowTypes()
    {
        var layer = CreateLayer(
            new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.BigInteger, Nullable = false },
            new MetadataV2Field { Name = "count", Type = MetadataV2FieldType.Integer },
            new MetadataV2Field { Name = "rating", Type = MetadataV2FieldType.Float },
            new MetadataV2Field { Name = "area", Type = MetadataV2FieldType.Double },
            new MetadataV2Field { Name = "active", Type = MetadataV2FieldType.Boolean },
            new MetadataV2Field { Name = "label", Type = MetadataV2FieldType.String, Length = 100 });

        var feature = Feature.Create(
            1,
            CreatePointWkb(0, 0),
            new Dictionary<string, object?>
            {
                ["id"] = 42L,
                ["count"] = 10,
                ["rating"] = 4.5f,
                ["area"] = 123.456,
                ["active"] = true,
                ["label"] = "test"
            }.ToImmutableDictionary());

        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]),
            layer,
            returnGeometry: true,
            outputSrid: 4326,
            returnZ: false,
            returnM: false,
            geometryLimits: new GeometryLimits());

        using var stream = new MemoryStream(payload);
        using var reader = new ArrowStreamReader(stream);
        var batch = await reader.ReadNextRecordBatchAsync();

        reader.Schema.GetFieldByName("id").DataType.Should().BeOfType<Int64Type>();
        reader.Schema.GetFieldByName("count").DataType.Should().BeOfType<Int32Type>();
        reader.Schema.GetFieldByName("rating").DataType.Should().BeOfType<FloatType>();
        reader.Schema.GetFieldByName("area").DataType.Should().BeOfType<DoubleType>();
        reader.Schema.GetFieldByName("active").DataType.Should().BeOfType<BooleanType>();
        reader.Schema.GetFieldByName("label").DataType.Should().BeOfType<StringType>();
        reader.Schema.GetFieldByName("geometry").DataType.Should().BeOfType<BinaryType>();

        // Verify values round-trip
        ((Int64Array)batch!.Column("id")).GetValue(0).Should().Be(42L);
        ((Int32Array)batch.Column("count")).GetValue(0).Should().Be(10);
        ((FloatArray)batch.Column("rating")).GetValue(0).Should().Be(4.5f);
        ((DoubleArray)batch.Column("area")).GetValue(0).Should().Be(123.456);
        ((BooleanArray)batch.Column("active")).GetValue(0).Should().BeTrue();
        ((StringArray)batch.Column("label")).GetString(0).Should().Be("test");
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_ExtensionMetadata_IsGeoArrow02Conformant()
    {
        var layer = CreateLayer(new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false });
        var feature = Feature.Create(
            1,
            CreatePointWkb(0, 0),
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());

        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]),
            layer,
            returnGeometry: true,
            outputSrid: 4326,
            returnZ: false,
            returnM: false,
            geometryLimits: new GeometryLimits());

        using var stream = new MemoryStream(payload);
        using var reader = new ArrowStreamReader(stream);

        var geometryField = reader.Schema.GetFieldByName("geometry");
        var extensionMetadata = geometryField.Metadata["ARROW:extension:metadata"];

        // Golden assertion: the exact extension metadata is the authoritative EPSG:4326
        // PROJJSON paired with its declared representation, and nothing else.
        extensionMetadata.Should().Be(ExpectedWgs84ExtensionMetadata());

        using var doc = JsonDocument.Parse(extensionMetadata);

        // GeoArrow 0.2 permits crs, crs_type, and edges extension metadata keys.
        doc.RootElement.EnumerateObject().Select(p => p.Name)
            .Should().Equal("crs", "crs_type");

        // The output CRS is declared as PROJJSON resolving to EPSG:4326.
        doc.RootElement.GetProperty("crs_type").GetString().Should().Be("projjson");
        var crs = doc.RootElement.GetProperty("crs");
        crs.ValueKind.Should().Be(JsonValueKind.Object, "GeoArrow producers should write PROJJSON");
        crs.GetProperty("id").GetProperty("authority").GetString().Should().Be("EPSG");
        crs.GetProperty("id").GetProperty("code").GetInt32().Should().Be(4326);

        // Planar edges must be declared by omitting the edges key ("planar" is not a valid value).
        doc.RootElement.TryGetProperty("edges", out _).Should().BeFalse(
            "planar edges are represented by omitting the edges key per GeoArrow 0.2");

        // geometry_types is GeoParquet column metadata, not a GeoArrow extension metadata key.
        doc.RootElement.TryGetProperty("geometry_types", out _).Should().BeFalse(
            "geometry_types is not a supported GeoArrow extension metadata key");
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_WithReturnZ_IncludesZSuffix()
    {
        var layer = CreateLayer(new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false });
        var feature = Feature.Create(
            1,
            CreatePointWkbWithZm(1.0, 2.0, 3.0, double.NaN),
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());

        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]),
            layer,
            returnGeometry: true,
            outputSrid: 4326,
            returnZ: true,
            returnM: false,
            geometryLimits: new GeometryLimits());

        using var stream = new MemoryStream(payload);
        using var reader = new ArrowStreamReader(stream);

        // geometry_types lives only in schema-level GeoParquet metadata; the GeoArrow
        // extension metadata stays CRS-only.
        var extensionMetadata = reader.Schema.GetFieldByName("geometry")
            .Metadata["ARROW:extension:metadata"];
        extensionMetadata.Should().Be(ExpectedWgs84ExtensionMetadata());

        // Schema-level geo metadata should show Z
        using var geoDoc = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        var columns = geoDoc.RootElement.GetProperty("columns");
        var geomCol = columns.GetProperty("geometry");
        geomCol.GetProperty("geometry_types").EnumerateArray()
            .Select(e => e.GetString()).Should().Equal("Point Z");
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_WithoutGeometry_OmitsGeometryColumn()
    {
        var layer = CreateLayer(
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 255 });
        var feature = Feature.Create(
            1,
            CreatePointWkb(0, 0),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["name"] = "test"
            }.ToImmutableDictionary());

        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]),
            layer,
            returnGeometry: false,
            outputSrid: 4326,
            returnZ: false,
            returnM: false,
            geometryLimits: new GeometryLimits());

        using var stream = new MemoryStream(payload);
        using var reader = new ArrowStreamReader(stream);

        reader.Schema.FieldsList.Select(f => f.Name)
            .Should().Equal("objectid", "name");

        // When no geometry is included, schema metadata should either be null or not contain "geo"
        if (reader.Schema.Metadata != null)
        {
            reader.Schema.Metadata.Should().NotContainKey("geo");
        }
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_RuntimeFields_IncludedInSchema()
    {
        var layer = CreateLayer(new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false });
        // Simulate a KNN result with a runtime "distance" attribute not in the layer schema
        var feature = Feature.Create(
            1,
            CreatePointWkb(0, 0),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["distance"] = 42.5
            }.ToImmutableDictionary());

        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]),
            layer,
            returnGeometry: true,
            outputSrid: 4326,
            returnZ: false,
            returnM: false,
            geometryLimits: new GeometryLimits());

        using var stream = new MemoryStream(payload);
        using var reader = new ArrowStreamReader(stream);
        var batch = await reader.ReadNextRecordBatchAsync();

        reader.Schema.FieldsList.Select(f => f.Name)
            .Should().Contain("distance", "runtime-computed fields should appear in schema");

        var distanceArray = batch!.Column("distance").Should().BeOfType<DoubleArray>().Which;
        distanceArray.GetValue(0).Should().Be(42.5);
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_EmptyResult_PreservesKnownGeometryTypeAndCrsMetadata()
    {
        var layer = CreateLayer(
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false });

        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Empty(),
            layer,
            returnGeometry: true,
            outputSrid: 4326,
            returnZ: false,
            returnM: false,
            geometryLimits: new GeometryLimits());

        using var stream = new MemoryStream(payload);
        using var reader = new ArrowStreamReader(stream);

        // Golden assertion: extension metadata is identical for empty and populated results.
        var geometryField = reader.Schema.GetFieldByName("geometry");
        geometryField.Metadata["ARROW:extension:metadata"].Should().Be(ExpectedWgs84ExtensionMetadata());

        // The resource schema is authoritative even when no values were observed.
        using var geoDoc = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        var geoColumn = geoDoc.RootElement.GetProperty("columns").GetProperty("geometry");
        geoColumn.GetProperty("geometry_types").EnumerateArray()
            .Select(element => element.GetString()).Should().Equal("Point");

        using var extensionDoc = JsonDocument.Parse(geometryField.Metadata["ARROW:extension:metadata"]);
        geoColumn.GetProperty("crs").GetRawText()
            .Should().Be(extensionDoc.RootElement.GetProperty("crs").GetRawText());
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_ContractFixture_IsDeterministicAndEmitsGovernedArtifact()
    {
        var layer = CreateLayer(
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 255 },
            new MetadataV2Field { Name = "created", Type = MetadataV2FieldType.DateTime });
        var feature = Feature.Create(
            1,
            CreatePointWkb(-157.8583, 21.3069),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["name"] = "Honolulu Harbor",
                ["created"] = new DateTimeOffset(2024, 01, 02, 03, 04, 05, TimeSpan.Zero)
            }.ToImmutableDictionary());

        var (payload, contentType) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]),
            layer,
            returnGeometry: true,
            outputSrid: 4326,
            returnZ: false,
            returnM: false,
            geometryLimits: new GeometryLimits());

        var (secondPayload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]),
            layer,
            returnGeometry: true,
            outputSrid: 4326,
            returnZ: false,
            returnM: false,
            geometryLimits: new GeometryLimits());
        secondPayload.Should().Equal(payload, "identical formatter inputs must produce exact repeatable IPC bytes");

        var outputDirectory = Environment.GetEnvironmentVariable("HONUA_GEOARROW_FIXTURE_OUTPUT_DIR");
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            outputDirectory = Path.GetFullPath(Path.Join("artifacts", "test-results", "geoarrow-interop"));
        }

        Directory.CreateDirectory(outputDirectory);
        var fixturePath = Path.Join(outputDirectory, FixtureFileName);
        var sha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        await File.WriteAllBytesAsync(fixturePath, payload);
        await File.WriteAllTextAsync(
            Path.Join(outputDirectory, $"{FixtureFileName}.sha256"),
            $"{sha256}  {FixtureFileName}{Environment.NewLine}");

        var receipt = new
        {
            schemaVersion = "honua-geoarrow-interop-fixture-v1",
            producer = new
            {
                repository = "https://github.com/honua-io/honua-server",
                commit = Environment.GetEnvironmentVariable("HONUA_GEOARROW_PRODUCER_COMMIT") ?? "local-uncommitted",
                formatter = "src/Honua.Protocols/GeoServices/FeatureServer/Services/GeoArrowQueryFormatter.cs",
                test = $"{typeof(GeoArrowQueryFormatterTests).FullName}.{nameof(FormatAsGeoArrowAsync_ContractFixture_IsDeterministicAndEmitsGovernedArtifact)}"
            },
            artifact = new
            {
                file = FixtureFileName,
                mediaType = contentType,
                bytes = payload.Length,
                sha256
            },
            contract = new
            {
                version = "GeoArrow 0.2",
                geometryExtension = "geoarrow.wkb",
                extensionMetadataKeys = new[] { "crs", "crs_type" },
                crsType = "projjson",
                planarEdgesByOmission = true,
                geoParquetGeometryTypes = new[] { "Point" },
                rows = 1
            }
        };
        var receiptJson = JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(
            Path.Join(outputDirectory, $"{FixtureFileName}.provenance.json"),
            $"{receiptJson}{Environment.NewLine}");
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_WithNon4326GeometrySrid_ThrowsInvalidOperation()
    {
        var layer = CreateLayer(
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false });

        var act = async () => await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Empty(),
            layer,
            returnGeometry: true,
            outputSrid: 3857,
            returnZ: false,
            returnM: false,
            geometryLimits: new GeometryLimits());

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*GeoArrow*EPSG:4326*3857*");
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_WithReturnMTrue_ThrowsInvalidOperation()
    {
        var layer = CreateLayer(
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false });

        var feature = Feature.Create(
            1,
            CreatePointWkbWithZm(1.0, 2.0, 3.0, 4.0),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L
            }.ToImmutableDictionary());

        var act = async () => await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]),
            layer,
            returnGeometry: true,
            outputSrid: 4326,
            returnZ: true,
            returnM: true,
            geometryLimits: new GeometryLimits());

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*GeoArrow*returnM=true*XY and XYZ geometries*");
    }

    private static string ExpectedWgs84ExtensionMetadata()
    {
        GeoParquetProjJsonCatalog.TryGetProjJson(4326, out var projJson).Should().BeTrue(
            "the embedded PROJJSON catalog must contain EPSG:4326");
        return $@"{{""crs"":{projJson},""crs_type"":""projjson""}}";
    }

    // A resource may declare geometry only through its schema fields, with no Spatial slot;
    // the stream must still carry the geometry column rather than attribute-only Arrow.
    [UnitTest]
    public async Task FormatAsGeoArrowAsync_WhenSpatialSlotIsAbsentButSchemaDeclaresGeometry_StillWritesGeometryColumn()
    {
        // Independently chosen ordinates: written as WKB by NetTopologySuite, read back by a
        // fresh WKBReader over the Arrow stream. No captured payload is involved.
        const double ExpectedX = -157.8583;
        const double ExpectedY = 21.3069;

        var resource = CreateResourceWithoutSpatialSlot(
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 255 });
        resource.Spatial.Should().BeNull("this fixture is the no-spatial-slot shape under test");
        resource.ReadGeometryType().Should().Be(MetadataV2GeometryType.None,
            "the geometry type is unresolvable without the spatial slot - that is the trigger condition");

        var feature = Feature.Create(
            1,
            CreatePointWkb(ExpectedX, ExpectedY),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["name"] = "Honolulu Harbor"
            }.ToImmutableDictionary());

        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(1, [feature]),
            resource,
            returnGeometry: true,
            outputSrid: 4326,
            returnZ: false,
            returnM: false,
            geometryLimits: new GeometryLimits());

        using var stream = new MemoryStream(payload);
        using var reader = new ArrowStreamReader(stream);
        var batch = await reader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        reader.Schema.FieldsList.Select(f => f.Name)
            .Should().Contain("geometry", "a GeoArrow stream without a geometry column is data loss");

        var geometryField = reader.Schema.GetFieldByName("geometry");
        geometryField.Metadata["ARROW:extension:name"].Should().Be("geoarrow.wkb");

        var geometryArray = batch!.Column("geometry").Should().BeOfType<BinaryArray>().Which;
        geometryArray.IsNull(0).Should().BeFalse();
        var decoded = new WKBReader().Read(geometryArray.GetBytes(0).ToArray());
        decoded.Should().BeOfType<Point>();
        ((Point)decoded).X.Should().BeApproximately(ExpectedX, 1e-9);
        ((Point)decoded).Y.Should().BeApproximately(ExpectedY, 1e-9);
    }

    private static MetadataV2ObjectMetadata HarborsMetadata() => new()
    {
        Id = "harbors",
        Name = "harbors",
        Description = "Harbors"
    };

    private static MetadataV2Object CreateResourceWithoutSpatialSlot(params MetadataV2Field[] fields)
        => FormatterTestResources.WithoutSpatialSlot(HarborsMetadata(), fields);

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_WithReflectionDisabled_WritesConcreteGeometryTypesAndValues()
    {
        var run = await ReflectionDisabledCloudNativeProbe.RunAsync(ReflectionDisabledCloudNativeProbe.GeoArrowFormat);

        run.StandardOutput.Should().Contain($"{ReflectionDisabledCloudNativeProbe.ReflectionStatePrefix}False",
            "the probe is only meaningful when the child really runs without reflection. {0}", run.Transcript);
        run.StandardOutput.Should().Contain($"{ReflectionDisabledCloudNativeProbe.CanaryPrefix}threw",
            "a reflection-based serializer call must fail in the child, as it does on the image. {0}", run.Transcript);
        run.ExitCode.Should().Be(0, "the formatter must not depend on reflection metadata. {0}", run.Transcript);

        var rows = ReflectionDisabledCloudNativeProbe.Rows;
        using var stream = new MemoryStream(run.Payload);
        using var reader = new ArrowStreamReader(stream);
        var batch = await reader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        batch!.Length.Should().Be(rows.Length);
        reader.Schema.FieldsList.Select(f => f.Name).Should().Equal("objectid", "name", "population", "geometry");

        var objectIds = batch.Column("objectid").Should().BeOfType<Int64Array>().Which;
        var names = batch.Column("name").Should().BeOfType<StringArray>().Which;
        var populations = batch.Column("population").Should().BeOfType<Int32Array>().Which;
        var geometries = batch.Column("geometry").Should().BeOfType<BinaryArray>().Which;
        for (var index = 0; index < rows.Length; index++)
        {
            var row = rows[index];
            objectIds.GetValue(index).Should().Be(row.ObjectId);
            names.GetString(index).Should().Be(row.Name);
            populations.GetValue(index).Should().Be(row.Population);

            var point = new WKBReader().Read(geometries.GetBytes(index).ToArray())
                .Should().BeOfType<Point>().Which;
            point.X.Should().BeApproximately(row.X, 1e-9);
            point.Y.Should().BeApproximately(row.Y, 1e-9);
            if (row.Z is { } z)
            {
                point.Coordinate.Z.Should().BeApproximately(z, 1e-9);
            }
            else
            {
                double.IsNaN(point.Coordinate.Z).Should().BeTrue("row {0} is a 2D point", row.ObjectId);
            }
        }

        reader.Schema.GetFieldByName("geometry").Metadata["ARROW:extension:name"].Should().Be("geoarrow.wkb");
        using var geoDoc = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        geoDoc.RootElement.GetProperty("primary_column").GetString().Should().Be("geometry");
        var geometryColumn = geoDoc.RootElement.GetProperty("columns").GetProperty("geometry");
        geometryColumn.GetProperty("encoding").GetString().Should().Be("WKB");
        geometryColumn.GetProperty("geometry_types").EnumerateArray()
            .Select(element => element.GetString()).Should().Equal("Point", "Point Z");
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_WithOutOfRangeEpochTimestamps_WritesNulls()
    {
        using var jsonDoc = JsonDocument.Parse("99999999999999999");
        var features = new[]
        {
            Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("ts", long.MaxValue)),
            Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty.Add("ts", 1e20)),
            Feature.Create(3, null, ImmutableDictionary<string, object?>.Empty.Add("ts", double.NaN)),
            Feature.Create(4, null, ImmutableDictionary<string, object?>.Empty.Add("ts", jsonDoc.RootElement.Clone())),
        };
        var resource = CreateResource(new MetadataV2Field { Name = "ts", Type = MetadataV2FieldType.DateTime });

        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(features.Length, [.. features]), resource, returnGeometry: false, 4326,
            returnZ: false, returnM: false, new GeometryLimits());

        using var reader = new ArrowStreamReader(new MemoryStream(payload));
        using var batch = await reader.ReadNextRecordBatchAsync();
        var column = batch!.Column("ts").Should().BeOfType<TimestampArray>().Which;
        column.NullCount.Should().Be(4);
    }

    [UnitTest]
    public async Task FormatAsGeoArrowAsync_IntegerDeclaredObjectIdAbove32Bits_WidensToInt64WithoutNulls()
    {
        const long firstId = (long)int.MaxValue + 1L;
        const long secondId = (long)int.MaxValue + 42L;
        const long thirdId = 7L;
        var resource = CreateResource(
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
            new MetadataV2Field { Name = "count", Type = MetadataV2FieldType.Integer });
        var features = ImmutableArray.Create(
            Feature.Create(firstId, null, ImmutableDictionary<string, object?>.Empty.Add("count", 1)),
            Feature.Create(secondId, null, ImmutableDictionary<string, object?>.Empty
                .Add("objectid", secondId)
                .Add("count", 2)),
            Feature.Create(thirdId, null, ImmutableDictionary<string, object?>.Empty
                .Add("objectid", (int)thirdId)
                .Add("count", 3)));

        var (payload, _) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            QueryResult<Feature>.Create(features.Length, features), resource, returnGeometry: false, 4326,
            returnZ: false, returnM: false, new GeometryLimits());

        using var reader = new ArrowStreamReader(new MemoryStream(payload));
        using var batch = await reader.ReadNextRecordBatchAsync();
        reader.Schema.GetFieldByName("objectid").DataType.Should().BeOfType<Int64Type>();
        reader.Schema.GetFieldByName("count").DataType.Should().BeOfType<Int32Type>();
        var objectIds = batch!.Column("objectid").Should().BeOfType<Int64Array>().Which;
        objectIds.NullCount.Should().Be(0);
        objectIds.GetValue(0).Should().Be(firstId);
        objectIds.GetValue(1).Should().Be(secondId);
        objectIds.GetValue(2).Should().Be(thirdId);
        var counts = batch.Column("count").Should().BeOfType<Int32Array>().Which;
        counts.GetValue(0).Should().Be(1);
        counts.GetValue(1).Should().Be(2);
        counts.GetValue(2).Should().Be(3);
    }

    private static MetadataV2Object CreateLayer(params MetadataV2Field[] fields)
        => CreateResource(fields);

    private static MetadataV2Object CreateResource(params MetadataV2Field[] fields)
        => CreateResourceWithGeometryType(MetadataV2GeometryType.Point, fields);

    private static MetadataV2Object CreateResourceWithGeometryType(
        MetadataV2GeometryType geometryType,
        params MetadataV2Field[] fields)
        => FormatterTestResources.WithGeometryType(HarborsMetadata(), geometryType, fields);
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using Apache.Arrow;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Services;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Tests.ParquetUnitSupport;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Honua.TestKit.Attributes;
using Xunit.Abstractions;
using static Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services.FormatterTestResources;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services;

public sealed partial class GeoParquetQueryFormatterTests(ITestOutputHelper output)
{
    [UnitTheory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(7)]
    public async Task FormatAsGeoParquet_EmptyXyzWithReturnZFalse_WritesXy(int type)
    {
        var input = new byte[9];
        input[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(1), (uint)(type + 1000));
        var feature = Feature.Create(1, input, ImmutableDictionary<string, object?>.Empty);
        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), CreateLayer(Field("objectid", MetadataV2FieldType.BigInteger, nullable: false))),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });
        using var reader = ArrowParquetTestReader.Open(payload);
        using var batchReader = reader.GetRecordBatchReader();
        using var batch = await batchReader.ReadNextRecordBatchAsync();
        var wkb = ((BinaryArray)batch!.Column("geometry")).GetBytes(0).ToArray();
        BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1)).Should().Be((uint)type);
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
    public async Task FormatAsGeoParquet_EmptyWkbDeclaredDimensions_PreservesTypeAndMetadata(int type, bool hasZ, string geometryType)
    {
        var input = new byte[9];
        input[0] = 1;
        var expectedType = (uint)(type + (hasZ ? 1000 : 0));
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(1, 4), expectedType);
        var feature = Feature.Create(1, input, ImmutableDictionary<string, object?>.Empty);
        var resource = CreateResourceWithGeometryType(Enum.Parse<MetadataV2GeometryType>(geometryType));
        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), resource),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326, ReturnZ = true });
        using var reader = ArrowParquetTestReader.Open(payload);
        using var batches = reader.GetRecordBatchReader();
        using var batch = await batches.ReadNextRecordBatchAsync();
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
    public async Task FormatAsGeoParquet_XyCollectionWithEmptyPolygon_DoesNotInventZ(bool includeEmptyPolygon)
    {
        var input = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: false, emitM: false)
            .Write(new GeometryCollection(includeEmptyPolygon
                ? [new Polygon(new LinearRing(System.Array.Empty<Coordinate>())), new Point(1, 2)]
                : [new Point(1, 2)]));
        var feature = Feature.Create(1, input, ImmutableDictionary<string, object?>.Empty);
        var resource = CreateResourceWithGeometryType(MetadataV2GeometryType.GeometryCollection);
        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), resource),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326, ReturnZ = true });
        using var reader = ArrowParquetTestReader.Open(payload);
        using var batches = reader.GetRecordBatchReader();
        using var batch = await batches.ReadNextRecordBatchAsync();
        var wkb = ((BinaryArray)batch!.Column("geometry")).GetBytes(0).ToArray();
        BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1, 4)).Should().Be(7);
        using var geo = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        geo.RootElement.GetProperty("columns").GetProperty("geometry").GetProperty("geometry_types")
            .EnumerateArray().Select(value => value.GetString()).Should().Equal("GeometryCollection");
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_XyCollectionWithXyzChild_PreservesNestedZ()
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
        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), resource),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326, ReturnZ = true });
        using var reader = ArrowParquetTestReader.Open(payload);
        using var batches = reader.GetRecordBatchReader();
        using var batch = await batches.ReadNextRecordBatchAsync();
        var wkb = ((BinaryArray)batch!.Column("geometry")).GetBytes(0).ToArray();
        BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1, 4)).Should().Be(1007);
        new WKBReader().Read(wkb).Coordinate.Z.Should().Be(3);
        using var geo = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        geo.RootElement.GetProperty("columns").GetProperty("geometry").GetProperty("geometry_types")
            .EnumerateArray().Select(value => value.GetString()).Should().Equal("GeometryCollection Z");
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_XymGeometry_DoesNotAdvertiseZ()
    {
        var input = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: false, emitM: true)
            .Write(new Point(new CoordinateM(1, 2, 3)));
        var feature = Feature.Create(1, input, ImmutableDictionary<string, object?>.Empty);
        var resource = CreateResource();
        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), resource),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326, ReturnZ = true });
        using var reader = ArrowParquetTestReader.Open(payload);
        using var batches = reader.GetRecordBatchReader();
        using var batch = await batches.ReadNextRecordBatchAsync();
        var wkb = ((BinaryArray)batch!.Column("geometry")).GetBytes(0).ToArray();
        BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1, 4)).Should().Be(1);
        using var geo = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        geo.RootElement.GetProperty("columns").GetProperty("geometry").GetProperty("geometry_types")
            .EnumerateArray().Select(value => value.GetString()).Should().Equal("Point");
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_AmbiguousRuntimeAttributeNames_RejectsBeforeEncoding()
    {
        var feature = Feature.Create(1, null,
            new Dictionary<string, object?> { ["distance"] = 1d, ["Distance"] = 2d }.ToImmutableDictionary());
        var act = () => GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), CreateResource()),
            new GeoParquetStreamEncodingOptions { OutputSrid = 4326 });
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*ambiguous attribute name*");
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_DeclaredXyzWithNaNZ_PreservesWkbDimensionAndMetadata()
    {
        var input = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: true, emitM: false)
            .Write(new Point(new CoordinateZ(1, 2, double.NaN)));
        var feature = Feature.Create(1, input, ImmutableDictionary<string, object?>.Empty);
        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), CreateResource()),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326, ReturnZ = true });
        using var reader = ArrowParquetTestReader.Open(payload);
        using var batches = reader.GetRecordBatchReader();
        using var batch = await batches.ReadNextRecordBatchAsync();
        var wkb = ((BinaryArray)batch!.Column("geometry")).GetBytes(0).ToArray();
        BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1, 4)).Should().Be(1001);
        using var geo = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        geo.RootElement.GetProperty("columns").GetProperty("geometry").GetProperty("geometry_types")
            .EnumerateArray().Select(value => value.GetString()).Should().Equal("Point Z");
    }

    [UnitTheory]
    [InlineData("geometry")]
    [InlineData("Geometry")]
    [InlineData("bbox")]
    [InlineData("BBOX")]
    public async Task FormatAsGeoParquet_AttributeMatchesGeneratedColumn_PreservesAttributeAndGeometry(string attributeName)
    {
        var names = new[] { attributeName, attributeName + "_1", attributeName + "_2" };
        var resource = CreateResource(names.Select(name => Field(name, MetadataV2FieldType.String)).ToArray());
        var feature = Feature.Create(1, CreatePointWkb(10, 20),
            names.ToImmutableDictionary(name => name, name => (object?)("retained:" + name)));
        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), resource),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });
        using var reader = ArrowParquetTestReader.Open(payload);
        using var batches = reader.GetRecordBatchReader();
        using var batch = await batches.ReadNextRecordBatchAsync();
        foreach (var name in names)
        {
            ((StringArray)batch!.Column(name)).GetString(0).Should().Be("retained:" + name);
        }
        reader.Schema.FieldsList.Select(field => field.Name).Should().OnlyHaveUniqueItems();
        using var geo = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        var geometryName = geo.RootElement.GetProperty("primary_column").GetString()!;
        geometryName.Should().NotBe(attributeName);
        var geometryMetadata = geo.RootElement.GetProperty("columns").GetProperty(geometryName);
        var decoded = new WKBReader().Read(((BinaryArray)batch.Column(geometryName)).GetBytes(0).ToArray());
        decoded.Coordinate.X.Should().Be(10);
        decoded.Coordinate.Y.Should().Be(20);
        var bboxPath = geometryMetadata.GetProperty("covering").GetProperty("bbox").GetProperty("xmin")
            .EnumerateArray().Select(value => value.GetString()).ToArray();
        bboxPath[0].Should().NotBe(attributeName);
        var bbox = (StructArray)batch.Column(bboxPath[0]!);
        bbox.IsNull(0).Should().BeFalse();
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
    public async Task FormatAsGeoParquet_NestedXyzCollections_PreservesRequestedDimensionsAndMetadata(string wkt, bool returnZ)
    {
        var source = new WKTReader().Read(wkt);
        var inputWkb = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: true, emitM: false).Write(source);
        var feature = Feature.Create(1, inputWkb, ImmutableDictionary<string, object?>.Empty);
        var resource = CreateResourceWithGeometryType(MetadataV2GeometryType.GeometryCollection);
        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), resource),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326, ReturnZ = returnZ });
        using var reader = ArrowParquetTestReader.Open(payload);
        using var batches = reader.GetRecordBatchReader();
        using var batch = await batches.ReadNextRecordBatchAsync();
        var metadata = reader.Schema.Metadata;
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

    [UnitTheory]
    [InlineData(MetadataV2FieldType.Geography, 4326, "spherical")]
    [InlineData(MetadataV2FieldType.Geography, 3857, null)]
    [InlineData(MetadataV2FieldType.Geometry, 4326, null)]
    public async Task FormatAsGeoParquet_PrimaryGeometryFieldType_DeclaresSphericalEdgesOnlyForGeography(
        MetadataV2FieldType geometryFieldType, int outputSrid, string? expectedEdges)
    {
        var wkb = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false).Write(new Point(-122.4194, 37.7749));
        var resource = CreateResource(Field("shape", geometryFieldType));
        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(
                QueryResult<Feature>.Create(1, [Feature.Create(1, wkb, ImmutableDictionary<string, object?>.Empty)]),
                resource),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = outputSrid });

        using var reader = ArrowParquetTestReader.Open(payload);
        using var geo = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        var column = geo.RootElement.GetProperty("columns").GetProperty("geometry");
        var actualEdges = column.TryGetProperty("edges", out var edges) ? edges.GetString() : null;
        actualEdges.Should().Be(expectedEdges);
        var expectCovering = expectedEdges is null;
        column.TryGetProperty("covering", out _).Should().Be(expectCovering);
        reader.Schema.FieldsList.Any(static field => field.Name == "bbox").Should().Be(expectCovering);
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_EmptyXyzPoint_PreservesEmptyGeometryDistinctFromNull()
    {
        var source = new WKTReader().Read("POINT Z EMPTY");
        var inputWkb = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: true, emitM: false).Write(source);
        var features = ImmutableArray.Create(
            Feature.Create(1, inputWkb, ImmutableDictionary<string, object?>.Empty),
            Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty));
        var resource = CreateResource();
        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(2, features), resource),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326, ReturnZ = true });
        using var reader = ArrowParquetTestReader.Open(payload);
        using var batches = reader.GetRecordBatchReader();
        using var batch = await batches.ReadNextRecordBatchAsync();
        var metadata = reader.Schema.Metadata;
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
        geo.RootElement.GetProperty("columns").GetProperty("geometry").TryGetProperty("covering", out _)
            .Should().BeFalse("non-null empty geometries have no bbox value satisfying the covering contract");
        reader.Schema.FieldsList.Should().NotContain(field => field.Name == "bbox");
    }

    [UnitTheory]
    [InlineData(7)]
    [InlineData(1024)]
    public async Task FormatAsGeoParquet_MultipleRowGroups_PreservesOrderFieldsAndFinalGeometryType(int batchSize)
    {
        const int rowCount = 2051;
        var resource = CreateResource(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("name", MetadataV2FieldType.String),
            Field("excluded", MetadataV2FieldType.String));
        var features = Enumerable.Range(1, rowCount).Reverse().Select(id => Feature.Create(id,
            id == 1 ? CreatePointWkbWithZm(10, 20, 42, 9) : CreatePointWkb(10, 20),
            new Dictionary<string, object?> { ["name"] = $"row-{id}", ["excluded"] = "private" }.ToImmutableDictionary()))
            .ToImmutableArray();
        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(rowCount, features), resource),
            new GeoParquetStreamEncodingOptions
            {
                ReturnGeometry = true,
                OutputSrid = 4326,
                ReturnZ = true,
                OutFields = ["name"],
                EncodingLimits = new GeoParquetLimits { MaxRowsPerBatch = batchSize },
            });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        reader.NumRowGroups.Should().Be((rowCount + batchSize - 1) / batchSize);
        using var batches = reader.GetRecordBatchReader();
        var ids = new List<long?>();
        while (await batches.ReadNextRecordBatchAsync() is { } batch)
        {
            using (batch)
            {
                batch.Schema.FieldsList.Select(field => field.Name).Should().Equal("objectid", "geometry", "name", "bbox");
                var objectIds = (Int64Array)batch.Column("objectid");
                var names = (StringArray)batch.Column("name");
                for (var row = 0; row < batch.Length; row++)
                {
                    var id = objectIds.GetValue(row);
                    ids.Add(id);
                    names.GetString(row).Should().Be($"row-{id}");
                    var point = new WKBReader().Read(((BinaryArray)batch.Column("geometry")).GetBytes(row).ToArray());
                    point.Coordinate.X.Should().Be(10);
                    point.Coordinate.Y.Should().Be(20);
                    if (id == 1)
                    {
                        point.Coordinate.Z.Should().Be(42);
                    }
                }
            }
        }
        ids.Should().Equal(Enumerable.Range(1, rowCount).Reverse().Select(id => (long?)id));
        using var metadata = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        metadata.RootElement.GetProperty("columns").GetProperty("geometry").GetProperty("geometry_types")
            .EnumerateArray().Select(value => value.GetString()).Should().Equal("Point", "Point Z");
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_UndefinedJsonAttribute_PreservesEmptyString()
    {
        var resource = CreateResource(Field("name", MetadataV2FieldType.String));
        var feature = Feature.Create(1, null,
            ImmutableDictionary<string, object?>.Empty.Add("name", default(JsonElement)));
        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), resource),
            new GeoParquetStreamEncodingOptions { OutputSrid = 4326 });
        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        using var batches = reader.GetRecordBatchReader();
        using var batch = await batches.ReadNextRecordBatchAsync();
        ((StringArray)batch!.Column("name")).GetString(0).Should().BeEmpty();
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_WideSingleRow_RejectsBeforeNativeEncoding()
    {
        var feature = Feature.Create(1, null,
            new Dictionary<string, object?> { ["name"] = new string('x', 4096) }.ToImmutableDictionary());
        var resource = CreateResource(Field("name", MetadataV2FieldType.String));
        var act = () => GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), resource),
            new GeoParquetStreamEncodingOptions
            {
                OutputSrid = 4326,
                EncodingLimits = new GeoParquetLimits { MaxEstimatedBatchBytes = 1024 },
            });
        await act.Should().ThrowAsync<GeoParquetLimitExceededException>().WithMessage(GeoParquetLimitExceededException.ClientMessage);
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_InputBudget_RejectsCumulativeRows()
    {
        var resource = CreateResource(Field("name", MetadataV2FieldType.String));
        var features = Enumerable.Range(1, 20).Select(id => Feature.Create(id, null,
            new Dictionary<string, object?> { ["name"] = new string('x', 100) }.ToImmutableDictionary())).ToImmutableArray();
        var act = () => GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(20, features), resource),
            new GeoParquetStreamEncodingOptions
            {
                OutputSrid = 4326,
                EncodingLimits = new GeoParquetLimits { MaxEstimatedInputBytes = 4096 },
            });
        await act.Should().ThrowAsync<GeoParquetLimitExceededException>();
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_FooterExceedsOutputBudget_UsesSharedBudgetRejection()
    {
        var resource = CreateResource(Field("name", MetadataV2FieldType.String));
        var act = () => GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(0, []), resource),
            new GeoParquetStreamEncodingOptions
            {
                OutputSrid = 4326,
                EncodingLimits = new GeoParquetLimits { MaxResponseBytes = 32 },
            });
        await act.Should().ThrowAsync<GeoParquetLimitExceededException>();
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_ByteBoundSplitsBeforeRowBound()
    {
        var resource = CreateResource(Field("name", MetadataV2FieldType.String));
        var features = Enumerable.Range(1, 10).Select(id => Feature.Create(id, null,
            new Dictionary<string, object?> { ["name"] = new string('x', 100) }.ToImmutableDictionary())).ToImmutableArray();
        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(10, features), resource),
            new GeoParquetStreamEncodingOptions
            {
                OutputSrid = 4326,
                EncodingLimits = new GeoParquetLimits { MaxEstimatedBatchBytes = 2048 },
            });
        using var reader = ArrowParquetTestReader.Open(payload);
        reader.NumRowGroups.Should().BeGreaterThan(1);
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_WideGeometryPage_RecordsMemoryAndBoundsRowGroups()
    {
        const int rowCount = 10000;
        var resource = CreateResource(Field("name", MetadataV2FieldType.String));
        var line = new LineString(Enumerable.Range(0, 32).Select(i => new Coordinate(-120 + i * 0.001, 35 + i * 0.001)).ToArray());
        var geometry = new WKBWriter().Write(line);
        var features = Enumerable.Range(1, rowCount).Select(id => Feature.Create(id, geometry.ToArray(),
            new Dictionary<string, object?> { ["name"] = $"{id}:" + new string('x', 512) }.ToImmutableDictionary())).ToImmutableArray();
        using var process = Process.GetCurrentProcess();
        var before = GC.GetTotalMemory(false);
        var allocatedBefore = GC.GetTotalAllocatedBytes();
        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(rowCount, features), resource),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });
        process.Refresh();
        output.WriteLine($"GeoParquet memory receipt: rows={rowCount}; inputWkbBytes={geometry.Length}; textChars=512; " +
            $"managedBefore={before}; managedAfter={GC.GetTotalMemory(false)}; " +
            $"allocatedDuring={GC.GetTotalAllocatedBytes() - allocatedBefore}; processPeakWorkingSet={process.PeakWorkingSet64}; payloadBytes={payload.Length}");
        payload.Length.Should().BeLessThanOrEqualTo(new GeoParquetLimits().MaxResponseBytes);
        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        reader.NumRowGroups.Should().BeGreaterThanOrEqualTo(10);
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_WithFeatures_WritesReadableParquetWithGeoMetadata()
    {
        var layer = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("name", MetadataV2FieldType.String, length: 255),
            Field("population", MetadataV2FieldType.Integer));
        var feature = Feature.Create(
            1,
            CreatePointWkb(-157.8583, 21.3069),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["name"] = "Honolulu Harbor",
                ["population"] = 350000
            }.ToImmutableDictionary());

        var (payload, contentType) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        contentType.Should().Be("application/vnd.apache.parquet");
        payload.Should().NotBeEmpty();

        // Verify magic bytes: Parquet files start with "PAR1"
        payload[0].Should().Be((byte)'P');
        payload[1].Should().Be((byte)'A');
        payload[2].Should().Be((byte)'R');
        payload[3].Should().Be((byte)'1');

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        using var batchReader = reader.GetRecordBatchReader();
        var batch = await batchReader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        batch!.Length.Should().Be(1);
        batch.Schema.FieldsList.Select(f => f.Name)
            .Should().Equal("objectid", "geometry", "name", "population", "bbox");

        reader.Schema.Metadata.Should().ContainKey("geo");
        using var geoDoc = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        geoDoc.RootElement.GetProperty("version").GetString().Should().Be("1.1.0");
        geoDoc.RootElement.GetProperty("primary_column").GetString().Should().Be("geometry");
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_WithMetadataV2Object_WritesReadableParquetWithGeoMetadata()
    {
        var resource = CreateResource(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("name", MetadataV2FieldType.String, length: 255),
            Field("population", MetadataV2FieldType.Integer));
        var feature = Feature.Create(
            1,
            CreatePointWkb(-157.8583, 21.3069),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["name"] = "Honolulu Harbor",
                ["population"] = 350000
            }.ToImmutableDictionary());

        var (payload, contentType) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), resource),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        contentType.Should().Be("application/vnd.apache.parquet");
        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        using var batchReader = reader.GetRecordBatchReader();
        var batch = await batchReader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        batch!.Length.Should().Be(1);
        batch.Schema.FieldsList.Select(f => f.Name)
            .Should().Equal("objectid", "geometry", "name", "population", "bbox");

        reader.Schema.Metadata.Should().ContainKey("geo");
        using var geoDoc = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        geoDoc.RootElement.GetProperty("version").GetString().Should().Be("1.1.0");
        geoDoc.RootElement.GetProperty("primary_column").GetString().Should().Be("geometry");
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_WithUntypedGeometry_EmitsEmptyGeometryTypes()
    {
        var resource = CreateResourceWithGeometryType(
            MetadataV2GeometryType.Mixed,
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false));
        var feature = Feature.Create(
            1,
            CreatePointWkb(1, 2),
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), resource),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        using var reader = ArrowParquetTestReader.Open(payload);
        using var geoDoc = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        geoDoc.RootElement.GetProperty("columns").GetProperty("geometry")
            .GetProperty("geometry_types").EnumerateArray().Should().BeEmpty();
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_WithMixed2DAnd3DPage_AdvertisesBothGeometryTypes()
    {
        var resource = CreateResource(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false));
        var features = new[]
        {
            Feature.Create(1, CreatePointWkb(1, 2),
                new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary()),
            Feature.Create(2, CreatePointWkbWithZm(3, 4, 5, double.NaN),
                new Dictionary<string, object?> { ["objectid"] = 2L }.ToImmutableDictionary())
        };

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(2, [.. features]), resource),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326, ReturnZ = true });

        using var reader = ArrowParquetTestReader.Open(payload);
        using var geoDoc = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        geoDoc.RootElement.GetProperty("columns").GetProperty("geometry")
            .GetProperty("geometry_types").EnumerateArray()
            .Select(element => element.GetString()).Should().Equal("Point", "Point Z");
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_EmptyResult_ReturnsValidParquetWithEmptyGeometryTypes()
    {
        var layer = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("name", MetadataV2FieldType.String, length: 255));

        var (payload, contentType) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Empty(), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        contentType.Should().Be("application/vnd.apache.parquet");
        payload.Should().NotBeEmpty();

        // Verify magic bytes: Parquet files start with "PAR1"
        payload[0].Should().Be((byte)'P');
        payload[1].Should().Be((byte)'A');
        payload[2].Should().Be((byte)'R');
        payload[3].Should().Be((byte)'1');

        // GeoParquet 1.1.0 §4.1: geometry_types must be [] for an empty file
        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        reader.Schema.Metadata.Should().ContainKey("geo");
        using var geoDoc = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        var geomCol = geoDoc.RootElement.GetProperty("columns").GetProperty("geometry");
        geomCol.GetProperty("geometry_types").EnumerateArray().Should().BeEmpty(
            "empty GeoParquet file must have geometry_types:[] per spec §4.1");
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_AppliesGeometryPrecisionAndDimensionFiltering()
    {
        var layer = CreateLayer(Field("objectid", MetadataV2FieldType.BigInteger, nullable: false));
        var feature = Feature.Create(
            1,
            CreatePointWkbWithZm(1.2349, 2.3451, 3.4567, 4.5678),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L
            }.ToImmutableDictionary());

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions
            {
                ReturnGeometry = true,
                OutputSrid = 4326,
                GeometryLimits = new GeometryLimits { MaxCoordinatePrecision = 2 },
            });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        using var batchReader = reader.GetRecordBatchReader();
        var batch = await batchReader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        var geometryColumn = (BinaryArray)batch!.Column("geometry");
        geometryColumn.IsNull(0).Should().BeFalse();

        var geometry = new WKBReader().Read(geometryColumn.GetBytes(0).ToArray());
        var point = geometry.Should().BeOfType<Point>().Subject;

        point.X.Should().Be(1.23);
        point.Y.Should().Be(2.35);
        double.IsNaN(point.Coordinate.Z).Should().BeTrue();
        double.IsNaN(point.Coordinate.M).Should().BeTrue();
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_WithZmGeometryAndReturnMTrue_ThrowsInvalidOperation()
    {
        var layer = CreateLayer(Field("objectid", MetadataV2FieldType.BigInteger, nullable: false));
        var feature = Feature.Create(
            1,
            CreatePointWkbWithZm(1.0, 2.0, 3.0, 4.0),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L
            }.ToImmutableDictionary());

        var act = () => GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326, ReturnZ = true, ReturnM = true });

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*GeoParquet*returnM=true*XY and XYZ geometries*");
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_WithoutGeometry_OmitsGeometryColumn()
    {
        var layer = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("name", MetadataV2FieldType.String, length: 255));
        var feature = Feature.Create(
            1,
            CreatePointWkb(-157.8583, 21.3069),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["name"] = "Test Feature"
            }.ToImmutableDictionary());

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions { OutputSrid = 4326 });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        using var batchReader = reader.GetRecordBatchReader();
        var batch = await batchReader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        batch!.Schema.FieldsList.Select(f => f.Name)
            .Should().NotContain("geometry");
        // No geometry means no geo metadata (metadata may be null or empty)
        var hasGeoKey = reader.Schema.Metadata?.ContainsKey("geo") ?? false;
        hasGeoKey.Should().BeFalse();
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_WithOutFields_IncludesOnlyRequestedFields()
    {
        var layer = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("name", MetadataV2FieldType.String, length: 255),
            Field("population", MetadataV2FieldType.Integer),
            Field("area", MetadataV2FieldType.Double));
        var feature = Feature.Create(
            1,
            CreatePointWkb(0, 0),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["name"] = "Test",
                ["population"] = 100,
                ["area"] = 1.5
            }.ToImmutableDictionary());

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326, OutFields = ["name"] });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        using var batchReader = reader.GetRecordBatchReader();
        var batch = await batchReader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        batch!.Schema.FieldsList.Select(f => f.Name)
            .Should().Equal("objectid", "geometry", "name", "bbox");
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_GeoMetadata_IncludesCrsAndGeometryType()
    {
        var layer = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false));
        var feature = Feature.Create(
            1,
            CreatePointWkb(0, 0),
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        // Read a batch to populate schema fully
        using var batchReader = reader.GetRecordBatchReader();

        reader.Schema.Metadata.Should().ContainKey("geo");
        using var geoDoc = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        var columns = geoDoc.RootElement.GetProperty("columns");
        var geomCol = columns.GetProperty("geometry");

        geomCol.GetProperty("encoding").GetString().Should().Be("WKB");
        geomCol.GetProperty("geometry_types").EnumerateArray().First().GetString().Should().Be("Point");

        // GeoParquet 1.1.0: omitting `crs` key implies OGC:CRS84 (WGS84 lon/lat)
        geomCol.TryGetProperty("crs", out _).Should().BeFalse("EPSG:4326 should omit crs key (implies OGC:CRS84)");
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_WithDateTimeField_MapsToTimestampType()
    {
        var layer = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("updated_at", MetadataV2FieldType.DateTime));
        var timestamp = new DateTime(2024, 6, 15, 12, 30, 0, DateTimeKind.Utc);
        var feature = Feature.Create(
            1,
            CreatePointWkb(0, 0),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["updated_at"] = timestamp
            }.ToImmutableDictionary());

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        using var batchReader = reader.GetRecordBatchReader();
        var batch = await batchReader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        var updatedAtField = batch!.Schema.GetFieldByName("updated_at");
        updatedAtField.DataType.Should().BeOfType<Apache.Arrow.Types.TimestampType>();
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_WithUnspecifiedDateTimeKind_TreatsAsUtc()
    {
        var layer = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("created_at", MetadataV2FieldType.DateTime));
        // DateTimeKind.Unspecified — common for PostgreSQL "timestamp without time zone"
        var unspecifiedTimestamp = new DateTime(2024, 6, 15, 12, 30, 0, DateTimeKind.Unspecified);
        var feature = Feature.Create(
            1,
            CreatePointWkb(0, 0),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["created_at"] = unspecifiedTimestamp
            }.ToImmutableDictionary());

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        using var batchReader = reader.GetRecordBatchReader();
        var batch = await batchReader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        var tsArray = (TimestampArray)batch!.Column("created_at");
        var storedValue = tsArray.GetTimestamp(0);
        // Must match the original value interpreted as UTC, not shifted by local timezone
        storedValue.Should().NotBeNull();
        storedValue!.Value.DateTime.Should().Be(unspecifiedTimestamp);
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_WithEpochMillisecondTemporalValues_PreservesDateAndTimestampColumns()
    {
        var layer = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("updated_at", MetadataV2FieldType.DateTime),
            Field("event_date", MetadataV2FieldType.Date));
        const long updatedAtEpochMs = 1718454600000;
        const long eventDateEpochMs = 1718409600000;
        var feature = Feature.Create(
            1,
            CreatePointWkb(0, 0),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["updated_at"] = updatedAtEpochMs,
                ["event_date"] = eventDateEpochMs
            }.ToImmutableDictionary());

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        using var batchReader = reader.GetRecordBatchReader();
        var batch = await batchReader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();

        var timestampArray = (TimestampArray)batch!.Column("updated_at");
        timestampArray.GetTimestamp(0)!.Value.ToUnixTimeMilliseconds().Should().Be(updatedAtEpochMs);

        var dateArray = (Date32Array)batch.Column("event_date");
        var epoch = DateOnly.FromDateTime(DateTime.UnixEpoch);
        var expectedDate = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(eventDateEpochMs).UtcDateTime);
        dateArray.GetValue(0).Should().Be(expectedDate.DayNumber - epoch.DayNumber);
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_DateTimeWithMicroseconds_PreservesMicroseconds()
    {
        var layer = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("observed_at", MetadataV2FieldType.DateTime));
        // PostgreSQL timestamptz stores microseconds. 123456 µs is 1_234_560 ticks.
        var instant = new DateTime(2024, 6, 15, 12, 34, 56, DateTimeKind.Utc).AddTicks(1_234_560);
        var feature = Feature.Create(
            1,
            CreatePointWkb(0, 0),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["observed_at"] = instant
            }.ToImmutableDictionary());

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        using var batchReader = reader.GetRecordBatchReader();
        var batch = await batchReader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        var stored = ((TimestampArray)batch!.Column("observed_at")).GetTimestamp(0);
        stored.Should().Be(new DateTimeOffset(instant, TimeSpan.Zero));
        batch.Schema.GetFieldByName("observed_at").DataType
            .Should().BeOfType<Apache.Arrow.Types.TimestampType>()
            .Which.Unit.Should().Be(Apache.Arrow.Types.TimeUnit.Microsecond);
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_EmptyResultWithUnresolvableSrid_ThrowsInvalidOperation()
    {
        var layer = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false));

        // 987654 has no PROJJSON definition in the catalog, so it cannot carry spec-compliant
        // CRS metadata and must fail with a precise error.
        var act = () => GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Empty(), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 987654 });

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*SRID 987654*no PROJJSON*");
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_WithNon4326Srid_EmitsProjJsonCrs()
    {
        var layer = CreateLayer(Field("objectid", MetadataV2FieldType.BigInteger, nullable: false));
        // Web Mercator easting/northing (x, y) for central London; stored in the WKB in (x, y)
        // order per the GeoParquet spec, which overrides the CRS axis order.
        const double easting = -14000.0;
        const double northing = 6711000.0;
        var feature = Feature.Create(
            1,
            new WKBWriter().Write(new Point(easting, northing) { SRID = 3857 }),
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 3857 });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        using var batchReader = reader.GetRecordBatchReader();
        var batch = await batchReader.ReadNextRecordBatchAsync();

        // geo.crs must carry the authoritative PROJJSON for EPSG:3857.
        reader.Schema.Metadata.Should().ContainKey("geo");
        using var geoDoc = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        var geomCol = geoDoc.RootElement.GetProperty("columns").GetProperty("geometry");
        geomCol.TryGetProperty("crs", out var crs).Should().BeTrue("non-4326 output must carry a PROJJSON crs");
        crs.GetProperty("type").GetString().Should().NotBeNullOrEmpty();
        var id = crs.GetProperty("id");
        id.GetProperty("authority").GetString().Should().Be("EPSG");
        id.GetProperty("code").GetInt32().Should().Be(3857);

        // Coordinates are stored in (x, y) order regardless of the CRS axis order.
        batch.Should().NotBeNull();
        var geometryColumn = (BinaryArray)batch!.Column("geometry");
        var point = new WKBReader().Read(geometryColumn.GetBytes(0).ToArray()).Should().BeOfType<Point>().Subject;
        point.X.Should().BeApproximately(easting, 1e-6);
        point.Y.Should().BeApproximately(northing, 1e-6);
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_WithWebMercatorAliasSrid_EmitsEpsg3857Crs()
    {
        var layer = CreateLayer(Field("objectid", MetadataV2FieldType.BigInteger, nullable: false));
        var feature = Feature.Create(
            1,
            new WKBWriter().Write(new Point(0.0, 0.0) { SRID = 102100 }),
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());

        // 102100 is the GSR Web Mercator alias; it must resolve to the canonical EPSG:3857 CRS.
        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 102100 });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);

        reader.Schema.Metadata.Should().ContainKey("geo");
        using var geoDoc = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        var geomCol = geoDoc.RootElement.GetProperty("columns").GetProperty("geometry");
        var id = geomCol.GetProperty("crs").GetProperty("id");
        id.GetProperty("authority").GetString().Should().Be("EPSG");
        id.GetProperty("code").GetInt32().Should().Be(3857);
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_WithNon4326SridEmptyResult_EmitsProjJsonCrs()
    {
        var layer = CreateLayer(Field("objectid", MetadataV2FieldType.BigInteger, nullable: false));

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Empty(), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 25832 });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);

        reader.Schema.Metadata.Should().ContainKey("geo");
        using var geoDoc = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        var geomCol = geoDoc.RootElement.GetProperty("columns").GetProperty("geometry");
        geomCol.GetProperty("geometry_types").EnumerateArray().Should().BeEmpty();
        geomCol.GetProperty("crs").GetProperty("id").GetProperty("code").GetInt32().Should().Be(25832);
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_WithUnresolvableSrid_ThrowsPreciseError()
    {
        var layer = CreateLayer(Field("objectid", MetadataV2FieldType.BigInteger, nullable: false));
        var feature = Feature.Create(
            1,
            CreatePointWkb(0, 0),
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());

        var act = () => GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 987654 });

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*SRID 987654*no PROJJSON*");
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_WithRuntimeDistanceAttribute_IncludesDistanceColumn()
    {
        var layer = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("name", MetadataV2FieldType.String, length: 255));
        // Simulate a KNN query result where the Postgres reader injects a "distance" runtime attribute.
        var feature = Feature.Create(
            1,
            CreatePointWkb(-157.8583, 21.3069),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["name"] = "Nearest Point",
                ["distance"] = 42.5 // runtime-computed by ST_Distance
            }.ToImmutableDictionary());

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        using var batchReader = reader.GetRecordBatchReader();
        var batch = await batchReader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        batch!.Schema.FieldsList.Select(f => f.Name)
            .Should().Contain("distance");
        var distanceArray = (DoubleArray)batch.Column("distance");
        distanceArray.GetValue(0).Should().BeApproximately(42.5, 1e-9);
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_WithRuntimeDistanceOnlyOnLaterRow_IncludesDistanceColumn()
    {
        var layer = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("name", MetadataV2FieldType.String, length: 255));
        var firstFeature = Feature.Create(
            1,
            CreatePointWkb(-157.8583, 21.3069),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["name"] = "First Row"
            }.ToImmutableDictionary());
        var secondFeature = Feature.Create(
            2,
            CreatePointWkb(-157.8580, 21.3071),
            new Dictionary<string, object?>
            {
                ["objectid"] = 2L,
                ["name"] = "Second Row",
                ["distance"] = 42.5
            }.ToImmutableDictionary());

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(2, [firstFeature, secondFeature]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        using var batchReader = reader.GetRecordBatchReader();
        var batch = await batchReader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        batch!.Schema.FieldsList.Select(f => f.Name)
            .Should().Contain("distance");
        var distanceArray = (DoubleArray)batch.Column("distance");
        distanceArray.GetValue(0).Should().BeNull();
        distanceArray.GetValue(1).Should().BeApproximately(42.5, 1e-9);
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_WithOutFieldsAndRuntimeDistance_ExcludesUnrequestedRuntimeFields()
    {
        var layer = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("name", MetadataV2FieldType.String, length: 255));
        // Simulate a KNN result with a runtime "distance" attribute, but outFields only requests "name".
        var feature = Feature.Create(
            1,
            CreatePointWkb(-157.8583, 21.3069),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["name"] = "Nearest Point",
                ["distance"] = 42.5
            }.ToImmutableDictionary());

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326, OutFields = ["name"] });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        using var batchReader = reader.GetRecordBatchReader();
        var batch = await batchReader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        batch!.Schema.FieldsList.Select(f => f.Name)
            .Should().Equal("objectid", "geometry", "name", "bbox")
            .And.NotContain("distance",
                "runtime fields not in outFields should be excluded, matching JSON/GeoJSON behavior");
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_WithBase64ByteaAttribute_DecodesBytes()
    {
        var layer = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("data", MetadataV2FieldType.Binary));
        var rawBytes = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        // Simulate the JSON round-trip: BYTEA values from the JSONB attributes column
        // arrive as base64 strings after deserialization.
        var base64Value = Convert.ToBase64String(rawBytes);
        var feature = Feature.Create(
            1,
            CreatePointWkb(0, 0),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["data"] = base64Value // string, not byte[]
            }.ToImmutableDictionary());

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        using var batchReader = reader.GetRecordBatchReader();
        var batch = await batchReader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        var dataArray = (BinaryArray)batch!.Column("data");
        dataArray.IsNull(0).Should().BeFalse("base64 string should be decoded to bytes");
        dataArray.GetBytes(0).ToArray().Should().Equal(rawBytes);
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_WithNativeByteArrayAttribute_PreservesBytes()
    {
        var layer = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("data", MetadataV2FieldType.Binary));
        var rawBytes = new byte[] { 0x01, 0x02, 0x03 };
        var feature = Feature.Create(
            1,
            CreatePointWkb(0, 0),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["data"] = rawBytes // already byte[] (e.g. from direct column read)
            }.ToImmutableDictionary());

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        using var batchReader = reader.GetRecordBatchReader();
        var batch = await batchReader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        var dataArray = (BinaryArray)batch!.Column("data");
        dataArray.IsNull(0).Should().BeFalse();
        dataArray.GetBytes(0).ToArray().Should().Equal(rawBytes);
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_AllSqlTypes_SchemaAndBuilderTypesAreConsistent()
    {
        var layer = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("text_field", MetadataV2FieldType.String, sqlType: "TEXT"),
            Field("varchar_field", MetadataV2FieldType.String, length: 100, sqlType: "VARCHAR(100)"),
            Field("int_field", MetadataV2FieldType.Integer, sqlType: "INTEGER"),
            Field("double_field", MetadataV2FieldType.Double, sqlType: "DOUBLE PRECISION"),
            Field("float_field", MetadataV2FieldType.Float, sqlType: "REAL"),
            Field("bool_field", MetadataV2FieldType.Boolean, sqlType: "BOOLEAN"),
            Field("datetime_field", MetadataV2FieldType.DateTime, sqlType: "TIMESTAMP WITH TIME ZONE"),
            Field("date_field", MetadataV2FieldType.Date, sqlType: "DATE"),
            Field("time_field", MetadataV2FieldType.Time, sqlType: "TIME"),
            Field("json_field", MetadataV2FieldType.Json, sqlType: "JSONB"),
            Field("binary_field", MetadataV2FieldType.Binary, sqlType: "BYTEA"),
            Field("uuid_field", MetadataV2FieldType.Uuid, sqlType: "UUID"));

        var feature = Feature.Create(
            1,
            CreatePointWkb(0, 0),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["text_field"] = "hello",
                ["varchar_field"] = "world",
                ["int_field"] = 42,
                ["double_field"] = 3.14,
                ["float_field"] = 1.5f,
                ["bool_field"] = true,
                ["datetime_field"] = new DateTime(2024, 6, 15, 12, 0, 0, DateTimeKind.Utc),
                ["date_field"] = new DateTime(2024, 6, 15, 0, 0, 0, DateTimeKind.Utc),
                ["time_field"] = "14:30:00",
                ["json_field"] = "{\"key\":\"value\"}",
                ["binary_field"] = new byte[] { 0x01, 0x02 },
                ["uuid_field"] = "550e8400-e29b-41d4-a716-446655440000"
            }.ToImmutableDictionary());

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        // Read back. A MapToArrowType / BuildAttributeArray mismatch causes
        // InvalidCastException or corrupt column data here.
        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        using var batchReader = reader.GetRecordBatchReader();
        var batch = await batchReader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        batch!.Length.Should().Be(1);

        // Verify each column's Arrow type matches its expected schema mapping.
        batch.Column("objectid").Should().BeOfType<Int64Array>();
        batch.Column("geometry").Should().BeOfType<BinaryArray>();
        batch.Column("text_field").Should().BeOfType<StringArray>();
        batch.Column("varchar_field").Should().BeOfType<StringArray>();
        batch.Column("int_field").Should().BeOfType<Int32Array>();
        batch.Column("double_field").Should().BeOfType<DoubleArray>();
        batch.Column("float_field").Should().BeOfType<FloatArray>();
        batch.Column("bool_field").Should().BeOfType<BooleanArray>();
        batch.Column("datetime_field").Should().BeOfType<TimestampArray>();
        batch.Column("date_field").Should().BeOfType<Date32Array>();
        batch.Column("time_field").Should().BeOfType<Time64Array>();
        batch.Column("json_field").Should().BeOfType<StringArray>();
        batch.Column("binary_field").Should().BeOfType<BinaryArray>();
        batch.Column("uuid_field").Should().BeOfType<StringArray>();

        var timeArray = (Time64Array)batch.Column("time_field");
        timeArray.GetTime(0).Should().Be(new TimeOnly(14, 30, 0));
        timeArray.Data.DataType.Should().BeOfType<Apache.Arrow.Types.Time64Type>()
            .Which.Unit.Should().Be(Apache.Arrow.Types.TimeUnit.Microsecond);
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_TimeWithMicroseconds_PreservesMicroseconds()
    {
        var layer = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("sampled_at", MetadataV2FieldType.Time));
        // PostgreSQL time stores microseconds. 123456 µs is 1_234_560 ticks.
        var time = new TimeOnly(12, 34, 56).Add(TimeSpan.FromTicks(1_234_560));
        var feature = Feature.Create(
            1,
            CreatePointWkb(0, 0),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["sampled_at"] = time
            }.ToImmutableDictionary());

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        using var batchReader = reader.GetRecordBatchReader();
        var batch = await batchReader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        var column = batch!.Column("sampled_at");
        var stored = column switch
        {
            Time64Array time64 => time64.GetTime(0),
            Time32Array time32 => TimeOnly.FromTimeSpan(TimeSpan.FromMilliseconds(time32.GetValue(0)!.Value)),
            _ => null
        };
        stored.Should().NotBeNull();
        // TimeOnly.ToString stops at milliseconds, so compare ticks. 123456 µs is 1_234_560 ticks.
        stored!.Value.Ticks.Should().Be(time.Ticks);
        column.Data.DataType.Should().BeOfType<Apache.Arrow.Types.Time64Type>()
            .Which.Unit.Should().Be(Apache.Arrow.Types.TimeUnit.Microsecond);
    }

    [UnitTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FormatAsGeoParquet_WithCorruptWkb_RejectsOnlyWhenGeometryRequested(bool returnGeometry)
    {
        var layer = CreateLayer(Field("objectid", MetadataV2FieldType.BigInteger, nullable: false));
        var feature = Feature.Create(1, [0xFF, 0xFE, 0, 1, 2, 3],
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());
        var action = () => GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = returnGeometry, OutputSrid = 4326 });
        if (returnGeometry)
        {
            await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("Invalid geometry data for export.");
        }
        else
        {
            await action.Should().NotThrowAsync();
        }
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_With2DGeometryAndReturnZTrue_DoesNotAdvertiseZ()
    {
        // A 2D-only layer/feature with returnZ=true must not claim "Point Z" in metadata
        // because the actual WKB payload is 2D.
        var layer = CreateLayer(Field("objectid", MetadataV2FieldType.BigInteger, nullable: false));
        var feature = Feature.Create(
            1,
            CreatePointWkb(1.0, 2.0),
            new Dictionary<string, object?>
            {
                ["objectid"] = 1L
            }.ToImmutableDictionary());

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326, ReturnZ = true });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);

        reader.Schema.Metadata.Should().ContainKey("geo");
        using var geoDoc = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        var geomCol = geoDoc.RootElement.GetProperty("columns").GetProperty("geometry");
        geomCol.GetProperty("geometry_types").EnumerateArray().First().GetString()
            .Should().Be("Point", "2D geometry should not advertise Z even when returnZ=true");
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_GeoMetadata_DeclaresCoveringBbox()
    {
        var layer = CreateLayer(Field("objectid", MetadataV2FieldType.BigInteger, nullable: false));
        var feature = Feature.Create(
            1,
            CreatePointWkb(-157.8583, 21.3069),
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);

        reader.Schema.Metadata.Should().ContainKey("geo");
        using var geoDoc = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        var geomCol = geoDoc.RootElement.GetProperty("columns").GetProperty("geometry");

        // GeoParquet 1.1 covering.bbox maps each ordinate to the [column, field] path of the bbox struct.
        var covering = geomCol.GetProperty("covering").GetProperty("bbox");
        AssertCoveringPath(covering, "xmin");
        AssertCoveringPath(covering, "ymin");
        AssertCoveringPath(covering, "xmax");
        AssertCoveringPath(covering, "ymax");

        // The referenced bbox column exists as a struct with the four ordinate fields.
        var bboxField = reader.Schema.GetFieldByName("bbox");
        bboxField.Should().NotBeNull();
        var structType = bboxField.DataType.Should().BeOfType<Apache.Arrow.Types.StructType>().Subject;
        structType.Fields.Select(f => f.Name).Should().Equal("xmin", "ymin", "xmax", "ymax");
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_PerRowBbox_EqualsGeometryEnvelope()
    {
        var layer = CreateLayer(Field("objectid", MetadataV2FieldType.BigInteger, nullable: false));
        // A line string so xmin != xmax and ymin != ymax, proving a real envelope is stored.
        var coordinates = new[] { new Coordinate(-122.5, 37.1), new Coordinate(-122.1, 37.9) };
        var line = new LineString(coordinates) { SRID = 4326 };
        var feature = Feature.Create(
            1,
            new WKBWriter().Write(line),
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        using var batchReader = reader.GetRecordBatchReader();
        var batch = await batchReader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        var bbox = (StructArray)batch!.Column("bbox");
        bbox.IsNull(0).Should().BeFalse();

        var expected = line.EnvelopeInternal;
        BboxOrdinate(bbox, "xmin", 0).Should().Be(expected.MinX);
        BboxOrdinate(bbox, "ymin", 0).Should().Be(expected.MinY);
        BboxOrdinate(bbox, "xmax", 0).Should().Be(expected.MaxX);
        BboxOrdinate(bbox, "ymax", 0).Should().Be(expected.MaxY);
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_NullOrEmptyGeometry_ProducesNullBbox()
    {
        var layer = CreateLayer(Field("objectid", MetadataV2FieldType.BigInteger, nullable: false));
        var withGeometry = Feature.Create(
            1,
            CreatePointWkb(10.0, 20.0),
            new Dictionary<string, object?> { ["objectid"] = 1L }.ToImmutableDictionary());
        var withoutGeometry = Feature.Create(
            2,
            geometry: null,
            new Dictionary<string, object?> { ["objectid"] = 2L }.ToImmutableDictionary());

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(2, [withGeometry, withoutGeometry]), layer),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        using var batchReader = reader.GetRecordBatchReader();
        var batch = await batchReader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        var bbox = (StructArray)batch!.Column("bbox");

        bbox.IsNull(0).Should().BeFalse("row with geometry must have a bbox");
        BboxOrdinate(bbox, "xmin", 0).Should().Be(10.0);
        BboxOrdinate(bbox, "ymax", 0).Should().Be(20.0);

        bbox.IsNull(1).Should().BeTrue("row without geometry must have a null bbox");
        BboxOrdinate(bbox, "xmin", 1).Should().BeNull();
        BboxOrdinate(bbox, "ymin", 1).Should().BeNull();
        BboxOrdinate(bbox, "xmax", 1).Should().BeNull();
        BboxOrdinate(bbox, "ymax", 1).Should().BeNull();
    }

    private static void AssertCoveringPath(JsonElement covering, string ordinate)
    {
        var path = covering.GetProperty(ordinate).EnumerateArray().Select(e => e.GetString()).ToArray();
        path.Should().Equal("bbox", ordinate);
    }

    private static double? BboxOrdinate(StructArray bbox, string ordinate, int row)
    {
        var index = ordinate switch
        {
            "xmin" => 0,
            "ymin" => 1,
            "xmax" => 2,
            "ymax" => 3,
            _ => throw new ArgumentOutOfRangeException(nameof(ordinate))
        };
        return ((DoubleArray)bbox.Fields[index]).GetValue(row);
    }

    // A resource may declare geometry through its schema alone: the Spatial slot is nullable, so a
    // graph compiled from a source with a geometry column but no declared layer geometry type leaves
    // it unset. Reading only the typed slot would serve an attribute-only Parquet file and silently
    // drop the geometry for every consumer.
    [UnitTest]
    public async Task FormatAsGeoParquet_WhenSpatialSlotIsAbsentButSchemaDeclaresGeometry_StillWritesGeometryColumn()
    {
        // The expected ordinates are chosen here, encoded to WKB by NetTopologySuite and read back
        // by ParquetSharp + a fresh WKBReader — the oracle is this literal, not a captured payload.
        const double ExpectedX = -157.8583;
        const double ExpectedY = 21.3069;

        var resource = CreateResourceWithoutSpatialSlot(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("name", MetadataV2FieldType.String, length: 255));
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

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), resource),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        using var stream = new MemoryStream(payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        using var batchReader = reader.GetRecordBatchReader();
        var batch = await batchReader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        batch!.Schema.FieldsList.Select(f => f.Name)
            .Should().Contain("geometry", "a GeoParquet payload without a geometry column is data loss");

        var geometryArray = batch.Column("geometry").Should().BeOfType<BinaryArray>().Which;
        geometryArray.IsNull(0).Should().BeFalse();
        var decoded = new WKBReader().Read(geometryArray.GetBytes(0).ToArray());
        decoded.Should().BeOfType<Point>();
        ((Point)decoded).X.Should().BeApproximately(ExpectedX, 1e-9);
        ((Point)decoded).Y.Should().BeApproximately(ExpectedY, 1e-9);

        // The `geo` key is what tells a reader the binary column is geometry; a file carrying the
        // column but not the metadata is still a plain Parquet file to GDAL/GeoPandas.
        reader.Schema.Metadata.Should().ContainKey("geo");
        using var geoDoc = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        geoDoc.RootElement.GetProperty("primary_column").GetString().Should().Be("geometry");
        geoDoc.RootElement.GetProperty("columns").GetProperty("geometry")
            .GetProperty("encoding").GetString().Should().Be("WKB");
        geoDoc.RootElement.GetProperty("columns").GetProperty("geometry")
            .GetProperty("geometry_types").EnumerateArray()
            .Select(e => e.GetString()).Should().Equal("Point");
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_WithReflectionDisabled_WritesConcreteGeometryTypesValuesAndMetadata()
    {
        var run = await ReflectionDisabledCloudNativeProbe.RunAsync(ReflectionDisabledCloudNativeProbe.GeoParquetFormat);

        run.StandardOutput.Should().Contain($"{ReflectionDisabledCloudNativeProbe.ReflectionStatePrefix}False",
            "the probe is only meaningful when the child really runs without reflection. {0}", run.Transcript);
        run.StandardOutput.Should().Contain($"{ReflectionDisabledCloudNativeProbe.CanaryPrefix}threw",
            "a reflection-based serializer call must fail in the child, as it does on the image. {0}", run.Transcript);
        run.ExitCode.Should().Be(0, "the writer must not depend on reflection metadata. {0}", run.Transcript);

        var rows = ReflectionDisabledCloudNativeProbe.Rows;
        using var stream = new MemoryStream(run.Payload);
        using var reader = ArrowParquetTestReader.Open(stream);
        using var batchReader = reader.GetRecordBatchReader();
        var batch = await batchReader.ReadNextRecordBatchAsync();

        batch.Should().NotBeNull();
        batch!.Length.Should().Be(rows.Length);
        batch.Schema.FieldsList.Select(f => f.Name)
            .Should().Equal("objectid", "geometry", "name", "population", "bbox");

        var objectIds = batch.Column("objectid").Should().BeOfType<Int64Array>().Which;
        var names = batch.Column("name").Should().BeOfType<StringArray>().Which;
        var populations = batch.Column("population").Should().BeOfType<Int32Array>().Which;
        var geometries = batch.Column("geometry").Should().BeOfType<BinaryArray>().Which;
        var bbox = batch.Column("bbox").Should().BeOfType<StructArray>().Which;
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

            BboxOrdinate(bbox, "xmin", index).Should().BeApproximately(row.X, 1e-9);
            BboxOrdinate(bbox, "ymin", index).Should().BeApproximately(row.Y, 1e-9);
            BboxOrdinate(bbox, "xmax", index).Should().BeApproximately(row.X, 1e-9);
            BboxOrdinate(bbox, "ymax", index).Should().BeApproximately(row.Y, 1e-9);
        }

        using var geoDoc = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        geoDoc.RootElement.GetProperty("version").GetString().Should().Be("1.1.0");
        geoDoc.RootElement.GetProperty("primary_column").GetString().Should().Be("geometry");
        var geometryColumn = geoDoc.RootElement.GetProperty("columns").GetProperty("geometry");
        geometryColumn.GetProperty("encoding").GetString().Should().Be("WKB");
        geometryColumn.GetProperty("geometry_types").EnumerateArray()
            .Select(element => element.GetString()).Should().Equal("Point", "Point Z");
        geometryColumn.TryGetProperty("crs", out _).Should().BeFalse("EPSG:4326 output keeps the OGC:CRS84 default");
        geometryColumn.GetProperty("covering").GetProperty("bbox").GetProperty("xmin").EnumerateArray()
            .Select(element => element.GetString()).Should().Equal("bbox", "xmin");
    }

    [UnitTest]
    public void SerializeGeometryTypes_SortsOrdinallyAndEscapesLikeTheDefaultSerializer()
    {
        string[] geometryTypes = ["Polygon", "Point Z", "Point", "\"odd\\<type>+"];

        var encoded = GeoParquetFeatureWriter.SerializeGeometryTypes(geometryTypes);

        // JSON text: [""odd\\<type>+","Point","Point Z","Polygon"]
        encoded.Should().Be("[\"\\u0022odd\\\\\\u003Ctype\\u003E\\u002B\",\"Point\",\"Point Z\",\"Polygon\"]");
        JsonElement.Parse(encoded).EnumerateArray().Select(element => element.GetString())
            .Should().Equal("\"odd\\<type>+", "Point", "Point Z", "Polygon");
        GeoParquetFeatureWriter.SerializeGeometryTypes([]).Should().Be("[]");
    }

    private static MetadataV2ObjectMetadata TestLayerMetadata() => new()
    {
        Id = "test-layer",
        Name = "test_layer",
        Description = "Test Layer"
    };

    [UnitTest]
    public async Task FormatAsGeoParquet_FileMetadata_IsWrittenBesideGeoMetadata()
    {
        var feature = Feature.Create(1, new WKBWriter().Write(new Point(1, 2)), ImmutableDictionary<string, object?>.Empty);
        var (payload, _) = await GeoParquetFeatureWriter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), CreateLayer()),
            new GeoParquetStreamEncodingOptions
            {
                ObjectIdFieldName = "objectid",
                ReturnGeometry = true,
                OutputSrid = 4326,
                FileMetadata = new Dictionary<string, string> { ["honua:captureId"] = "capture-1" },
            });

        using var reader = ArrowParquetTestReader.Open(payload.ToArray());
        reader.Schema.Metadata["honua:captureId"].Should().Be("capture-1");
        reader.Schema.Metadata.Should().ContainKey("geo");
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FormatAsGeoParquetStream_FileMetadata_IsWrittenForEmptyAndPopulatedResults(bool empty)
    {
        var feature = Feature.Create(1, new WKBWriter().Write(new Point(1, 2)), ImmutableDictionary<string, object?>.Empty);
        var result = QueryResult<Feature>.Create(empty ? 0 : 1, empty ? [] : [feature]);
        var (payload, _) = await GeoParquetFeatureWriter.FormatAsGeoParquetStreamAsync(new GeoParquetPage(result, CreateLayer()), new GeoParquetStreamEncodingOptions
        {
            ObjectIdFieldName = "objectid",
            ReturnGeometry = true,
            OutputSrid = 4326,
            FileMetadata = new Dictionary<string, string> { ["honua:captureId"] = "capture-1" }
        });
        using (payload)
        using (var reader = ArrowParquetTestReader.Open(payload))
        {
            reader.Schema.Metadata["honua:captureId"].Should().Be("capture-1");
            reader.Schema.Metadata.Should().ContainKey("geo");
        }
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_FileMetadataNamedGeo_IsRejected()
    {
        var feature = Feature.Create(1, new WKBWriter().Write(new Point(1, 2)), ImmutableDictionary<string, object?>.Empty);
        var act = () => GeoParquetFeatureWriter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), CreateLayer()),
            new GeoParquetStreamEncodingOptions
            {
                ObjectIdFieldName = "objectid",
                ReturnGeometry = true,
                OutputSrid = 4326,
                FileMetadata = new Dictionary<string, string> { ["geo"] = "{}" },
            });

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_DeclaredNumericPrecisionAndScale_WritesParquetDecimalWithExactValues()
    {
        var bigWhole = 9_007_199_254_740_993m;
        var preciseDecimal = 1_234_567_890_123_456.12345678m;
        var feature = Feature.Create(
            1,
            new WKBWriter().Write(new Point(0, 0)),
            new Dictionary<string, object?>
            {
                ["big_whole"] = bigWhole,
                ["amount"] = preciseDecimal
            }.ToImmutableDictionary());
        var resource = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("big_whole", MetadataV2FieldType.Decimal, sqlType: "numeric(20,0)"),
            Field("amount", MetadataV2FieldType.Decimal, sqlType: "numeric(24,8)"));

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), resource),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        using var reader = ArrowParquetTestReader.Open(payload);
        using var batchReader = reader.GetRecordBatchReader();
        using var batch = await batchReader.ReadNextRecordBatchAsync();
        batch!.Schema.GetFieldByName("big_whole").DataType.Should().BeEquivalentTo(new Apache.Arrow.Types.Decimal128Type(20, 0));
        batch.Schema.GetFieldByName("amount").DataType.Should().BeEquivalentTo(new Apache.Arrow.Types.Decimal128Type(24, 8));
        ((Decimal128Array)batch.Column("big_whole")).GetValue(0).Should().Be(bigWhole);
        ((Decimal128Array)batch.Column("amount")).GetValue(0).Should().Be(preciseDecimal);
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_UnboundedNumeric_WritesUtf8StringWithExactDigits()
    {
        const string unsignedLongMax = "18446744073709551615";
        const string highPrecision = "12345678901234567890.123456789";
        var feature = Feature.Create(
            1,
            new WKBWriter().Write(new Point(0, 0)),
            new Dictionary<string, object?>
            {
                ["unsigned_id"] = unsignedLongMax,
                ["precise_text"] = highPrecision
            }.ToImmutableDictionary());
        var resource = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("unsigned_id", MetadataV2FieldType.Decimal, sqlType: "numeric"),
            Field("precise_text", MetadataV2FieldType.Decimal));

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), resource),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        using var reader = ArrowParquetTestReader.Open(payload);
        using var batchReader = reader.GetRecordBatchReader();
        using var batch = await batchReader.ReadNextRecordBatchAsync();
        batch!.Schema.GetFieldByName("unsigned_id").DataType.Should().Be(Apache.Arrow.Types.StringType.Default);
        batch.Schema.GetFieldByName("precise_text").DataType.Should().Be(Apache.Arrow.Types.StringType.Default);
        ((StringArray)batch.Column("unsigned_id")).GetString(0).Should().Be(unsignedLongMax);
        ((StringArray)batch.Column("precise_text")).GetString(0).Should().Be(highPrecision);
    }

    private static MetadataV2Object CreateResourceWithoutSpatialSlot(params MetadataV2Field[] fields)
        => FormatterTestResources.WithoutSpatialSlot(TestLayerMetadata(), fields);

    internal static MetadataV2Object CreateLayer(params MetadataV2Field[] fields)
        => CreateResource(fields);

    internal static MetadataV2Field Field(
        string name,
        MetadataV2FieldType type,
        int? length = null,
        bool nullable = true,
        string? sqlType = null)
        => new()
        {
            Name = name,
            Type = type,
            Length = length,
            Nullable = nullable,
            SqlType = sqlType
        };

    private static MetadataV2Object CreateResource(params MetadataV2Field[] fields)
        => CreateResourceWithGeometryType(MetadataV2GeometryType.Point, fields);

    private static MetadataV2Object CreateResourceWithGeometryType(
        MetadataV2GeometryType geometryType,
        params MetadataV2Field[] fields)
        => FormatterTestResources.WithGeometryType(TestLayerMetadata(), geometryType, fields);
}

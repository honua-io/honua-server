// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Infrastructure.Services;
using Honua.Io.Export;
using Honua.Io.Export.Writers;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.IO;
using Feature = Honua.Core.Features.FeatureStore.Domain.Feature;

namespace Honua.Server.Tests.Features.Export.Writers;

public sealed partial class GeoParquetExportInteropTests
{
    private const short ZMinField = 5;
    private const short ZMaxField = 6;
    private const long OgcPointZType = 1001;
    private const long OgcLineStringZType = 1002;

    // Stored exports are Hilbert-ordered before row groups of two are cut, so the groups are matched
    // by content: Z points, a Z line beside an empty point, and empty points alone.
    private static readonly (string Name, string Wkt)[] ZAndEmptyRows =
    [
        ("first", "POINT Z (1 2 3)"),
        ("second", "POINT Z (4 -5 6)"),
        ("empty-a", "POINT Z EMPTY"),
        ("empty-b", "POINT Z EMPTY"),
        ("line", "LINESTRING Z (7 8 -9, 10 11 12)"),
        ("empty-c", "POINT Z EMPTY"),
    ];

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task Export_V2_RowGroupStatisticsCarryZRangeAndSkipEmptyGeometryExtents()
    {
        var retainedRoot = Environment.GetEnvironmentVariable("HONUA_GEOPARQUET_INTEROP_DIR");
        var directory = retainedRoot ?? Path.Join(Path.GetTempPath(), $"honua-geoparquet-z-empty-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Join(directory, "honua-2.0-z-empty.parquet");
        var request = Request(GeoParquetOutputVersion.V2_0, 3857) with { GeometryType = ExportGeometryType.Mixed };
        try
        {
            (await GeoParquetExportWriter.WriteAsync(path, ZAndEmptyFeatures(), request, CancellationToken.None))
                .Should().Be(ZAndEmptyRows.Length);

            await using var stream = File.OpenRead(path);
            var (footer, _) = ParquetFooter.Read(stream);
            var statistics = ParquetFooter.RowGroups(footer)
                .Select(rowGroup => ParquetFooter.ColumnMetadata(rowGroup, "geometry").StructField(GeospatialStatisticsField))
                .ToList();
            statistics.Should().HaveCount(3);
            var emptyGroup = statistics.Should().ContainSingle(group => !group.Has(BoundingBoxField),
                "the group holding only empty geometries has no extent").Subject;
            emptyGroup.ListField(GeometryTypesField).Should().Equal(OgcPointZType);
            var boxedGroups = statistics.Where(group => group.Has(BoundingBoxField))
                .OrderBy(group => group.StructField(BoundingBoxField).DoubleField(1)).ToList();
            AssertZBoundingBox(boxedGroups[0], (1, 4, -5, 2), (3, 6));
            boxedGroups[0].ListField(GeometryTypesField).Should().Equal(OgcPointZType);
            AssertZBoundingBox(boxedGroups[1], (7, 10, 8, 11), (-9, 12));
            boxedGroups[1].ListField(GeometryTypesField).Should().Equal(OgcPointZType, OgcLineStringZType);
            await AssertReimportKeepsZAndEmptiesAsync(stream);
        }
        finally
        {
            if (retainedRoot is null)
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static void AssertZBoundingBox(
        ThriftCompactStruct statistics, (double XMin, double XMax, double YMin, double YMax) box, (double ZMin, double ZMax) z)
    {
        var boundingBox = statistics.StructField(BoundingBoxField);
        (boundingBox.DoubleField(1), boundingBox.DoubleField(2), boundingBox.DoubleField(3), boundingBox.DoubleField(4))
            .Should().Be((box.XMin, box.XMax, box.YMin, box.YMax));
        (boundingBox.DoubleField(ZMinField), boundingBox.DoubleField(ZMaxField)).Should().Be((z.ZMin, z.ZMax));
    }

    private static async Task AssertReimportKeepsZAndEmptiesAsync(Stream stream)
    {
        var imported = new Dictionary<string, string>();
        await foreach (var feature in GeoParquetReader.ReadStreamingAsync(stream, new ImportLimits(), CancellationToken.None))
        {
            imported.Add((string)feature.Attributes["name"], new WKTWriter(3).Write(feature.Geometry));
        }

        var reader = new WKTReader();
        imported.Should().Equal(ZAndEmptyRows.ToDictionary(row => row.Name, row => new WKTWriter(3).Write(reader.Read(row.Wkt))));
    }

    private static async IAsyncEnumerable<Feature> ZAndEmptyFeatures()
    {
        var reader = new WKTReader();
        var writer = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: true);
        for (var index = 0; index < ZAndEmptyRows.Length; index++)
        {
            var (name, wkt) = ZAndEmptyRows[index];
            yield return Feature.Create(index + 1, writer.Write(reader.Read(wkt)), ImmutableDictionary<string, object?>.Empty.Add("name", name));
        }

        await Task.CompletedTask;
    }
}

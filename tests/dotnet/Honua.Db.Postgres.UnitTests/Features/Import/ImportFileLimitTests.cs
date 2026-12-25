// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using System.Text;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Db.Postgres.Features.FileImport;
using Honua.Db.Postgres.Tests.Features.Import;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Data.Sqlite;
using NetTopologySuite.Geometries;

namespace Honua.Db.Postgres.UnitTests.Features.Import;

[Collection(ProcessMeasurement.Name)]
public sealed class ImportFileLimitTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("honua-import-limit-").FullName;

    [UnitTheory]
    [InlineData("data.zip")]
    [InlineData("data.gdb.zip")]
    [InlineData("data.kmz")]
    public async Task PreviewFileAsync_ArchiveWithManyEntries_IsRefusedWithoutLoadingThem(string fileName)
    {
        const long allocationAllowance = 60_000_000;
        using var archive = ZipDirectoryFiles.WithEmptyEntries(500_000);
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);

        var preview = () => PreviewImportServiceFactory.Create().PreviewFileAsync(archive, fileName);

        await preview.Should().ThrowAsync<InvalidDataException>().WithMessage("*maximum of 10,000 entries*");
        (GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore).Should().BeLessThan(allocationAllowance);
    }

    [UnitTest]
    public async Task PreviewFileAsync_Zip64ArchiveWithManyEntries_IsRefusedWithoutLoadingThem()
    {
        const long allocationAllowance = 60_000_000;
        using var archive = ZipDirectoryFiles.WithEmptyEntriesInZip64(500_000);
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);

        var preview = () => PreviewImportServiceFactory.Create().PreviewFileAsync(archive, "data.zip");

        await preview.Should().ThrowAsync<InvalidDataException>().WithMessage("*maximum of 10,000 entries*");
        (GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore).Should().BeLessThan(allocationAllowance);
    }

    [UnitTest]
    public async Task PreviewFileAsync_GeodatabaseArchiveWithDeepFolders_IsRefused()
    {
        using var archive = ArchiveOf(string.Concat(Enumerable.Repeat("a/", 20)) + "file");

        var preview = () => PreviewImportServiceFactory.Create().PreviewFileAsync(archive, "data.gdb.zip");

        await preview.Should().ThrowAsync<InvalidDataException>().WithMessage("*16 levels*");
    }

    [UnitTest]
    public async Task PreviewFileAsync_GeodatabaseArchiveWithManyFolders_IsRefused()
    {
        using var archive = ArchiveOf([.. Enumerable.Range(0, 1_001).Select(index => $"f{index}/file")]);

        var preview = () => PreviewImportServiceFactory.Create().PreviewFileAsync(archive, "data.gdb.zip");

        await preview.Should().ThrowAsync<InvalidDataException>().WithMessage("*1,000 folders*");
    }

    [UnitTest]
    public async Task PreviewFileAsync_LargeCoordinateSystemFile_IsRefused()
    {
        var files = ShapefileTestFiles.Points(1).Build();
        files[".prj"] = [.. files[".prj"], .. Enumerable.Repeat((byte)' ', 64 * 1024)];
        using var archive = ShapefileTestFiles.Zip(files);

        var preview = () => PreviewImportServiceFactory.Create().PreviewFileAsync(archive, "data.zip");

        await preview.Should().ThrowAsync<InvalidDataException>().WithMessage("*data.prj*65,536 bytes*");
    }

    [UnitTest]
    public async Task PreviewFileAsync_LargeTextEncodingFile_IsRefused()
    {
        var files = ShapefileTestFiles.Points(1).Build();
        files[".cpg"] = [.. "UTF-8"u8, .. Enumerable.Repeat((byte)' ', 64 * 1024)];
        using var archive = ShapefileTestFiles.Zip(files);

        var preview = () => PreviewImportServiceFactory.Create().PreviewFileAsync(archive, "data.zip");

        await preview.Should().ThrowAsync<InvalidDataException>().WithMessage("*data.cpg*65,536 bytes*");
    }

    [UnitTest]
    public void Validate_MoreShapesThanAttributeRecords_KeepsOnlyTheRecordsItNeeds()
    {
        const int shapes = 1_000_000;
        const long allocationAllowance = 5_000_000;
        var files = new ShapefileTestFiles { ShapeType = 1 };
        files.Rows.Add(["only"]);
        files.Shapes.AddRange(Enumerable.Repeat(new byte[4], shapes));
        var shpPath = ShapefileTestFiles.WriteToDirectory(files.Build());
        try
        {
            var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();

            var validate = () => ShapefileStructure.Validate(shpPath, Encoding.UTF8);

            validate.Should().Throw<InvalidDataException>().WithMessage("*holds 1,000,000 shapes but the .dbf file holds 1 *");
            (GC.GetAllocatedBytesForCurrentThread() - allocatedBefore).Should().BeLessThan(allocationAllowance);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(shpPath)!, recursive: true);
        }
    }

    [UnitTest]
    public async Task ReadAsync_LargeShapefile_ReadsEveryRecord()
    {
        const int records = 20_000;

        var features = await ShapefileTestFiles.Points(records).ReadFeaturesAsync();

        features.Should().HaveCount(records).And.OnlyContain(feature => feature.Geometry is Point);
    }

    [UnitTest]
    public async Task ReadAsync_PolygonWithManyRings_AssignsEveryHole()
    {
        const int bands = 200;

        var geometry = await ReadBandsAsync(bands);

        var polygons = geometry.Should().BeOfType<MultiPolygon>().Subject;
        polygons.IsValid.Should().BeTrue();
        polygons.Geometries.Cast<Polygon>().Should().HaveCount(bands).And.OnlyContain(polygon => polygon.NumInteriorRings == 1);
    }

    [UnitTest]
    public async Task ReadAsync_PolygonOverRingLimit_IsReadWithoutAssigningItsHoles()
    {
        const int bands = 2_000;

        var (geometry, used) = await ProcessorTime.MeasureAsync(() => ReadBandsAsync(bands));

        used.Should().BeLessThan(TimeSpan.FromSeconds(3));
        geometry!.IsEmpty.Should().BeFalse();
    }

    [UnitTest]
    public async Task ReadAsync_PolygonThatCrossesItselfOverTheLimit_IsARejectedRow()
    {
        var feature = await ReadSinglePolygonAsync(CrossingRings.Weave(strokes: 150));

        var rejected = feature.Should().BeOfType<RejectedSourceRow>().Subject;
        rejected.Category.Should().Be(ImportRowCategories.GeometryTooLarge);
        rejected.Reason.Should().Contain("10,000 crossings");
        rejected.Attributes["NAME"].Should().Be("weave");
    }

    [UnitTest]
    public async Task ReadAsync_PolygonOverSegmentComparisonLimit_NamesThatLimit()
    {
        var feature = await ReadSinglePolygonAsync(ParallelDiagonals(strokes: 7_000));

        feature.Should().BeOfType<RejectedSourceRow>().Which.Reason.Should().Contain("20,000,000 comparisons").And.NotContain("crossings)");
    }

    [UnitTest]
    public async Task ReadAsync_RingsThatTouchInTooManyPlaces_IsARejectedRow()
    {
        var shell = Staircase(steps: 24_000);
        var files = new ShapefileTestFiles { ShapeType = 5 };
        files.Rows.Add(["stairs"]);
        files.Shapes.Add(ShapefileTestFiles.PolygonRecord([shell, [.. shell.Reverse()]]));

        var feature = (await files.ReadFeaturesAsync()).Should().ContainSingle().Subject;

        var rejected = feature.Should().BeOfType<RejectedSourceRow>().Subject;
        rejected.Category.Should().Be(ImportRowCategories.GeometryTooLarge);
        rejected.Reason.Should().Contain("complexity limit of 10,000,000 comparisons");
    }

    [UnitTest]
    public async Task ReadAsync_HoleThatCrossesItsShell_IsCutOutOfThatShell()
    {
        var files = new ShapefileTestFiles { ShapeType = 5 };
        files.Rows.Add(["corner"]);
        files.Shapes.Add(ShapefileTestFiles.PolygonRecord(
            [[(0, 0), (0, 10), (10, 10), (10, 0), (0, 0)], [(8, 8), (13, 8), (13, 13), (8, 13), (8, 8)]]));

        var feature = (await files.ReadFeaturesAsync()).Should().ContainSingle().Subject;

        var repaired = feature.Should().BeOfType<RepairedSourceGeometryFeature>().Subject.Geometry!;
        repaired.IsValid.Should().BeTrue();
        repaired.Area.Should().BeApproximately(96, 1e-9);
    }

    [UnitTest]
    public async Task ReadAsync_PolygonThatCrossesItselfOften_IsRepaired()
        => (await ReadSinglePolygonAsync(CrossingRings.Weave(strokes: 60)))
            .Should().BeOfType<RepairedSourceGeometryFeature>().Which.Geometry!.IsValid.Should().BeTrue();

    [UnitTest]
    public async Task PreviewFileAsync_GeoPackageWithLargeSchema_IsRefused()
    {
        var path = GeoPackage(connection =>
        {
            for (var table = 0; table < 18; table++)
            {
                Execute(connection, $"CREATE TABLE notes_{table} (id INTEGER /* {new string('x', 1024 * 1024)} */)");
            }
        });

        var preview = () => PreviewGeoPackageAsync(path);

        await preview.Should().ThrowAsync<InvalidDataException>().WithMessage("*table definitions*16,777,216 bytes*");
    }

    [UnitTest]
    public async Task PreviewFileAsync_GeoPackageWithManyTables_IsRead()
    {
        var path = GeoPackage(connection =>
        {
            using var transaction = connection.BeginTransaction();
            for (var table = 0; table < 3_000; table++)
            {
                Execute(connection, $"CREATE TABLE extra_table_with_a_long_name_{table} (id INTEGER PRIMARY KEY, first TEXT, second TEXT, third REAL)", transaction);
            }

            transaction.Commit();
        });

        (await PreviewGeoPackageAsync(path)).TotalFeatureCount.Should().BePositive();
    }

    [UnitTest]
    public async Task PreviewFileAsync_GeoPackageWithManyLayersAndCoordinateSystems_IsReadInOnePass()
    {
        const int layers = 500;
        const int coordinateSystems = 15_000;
        var path = GeoPackage(connection => ReplaceCoordinateSystems(connection, layers, coordinateSystems));

        // The tables of the listed layers are missing, which is found once every coordinate system is resolved.
        var preview = () => PreviewGeoPackageAsync(path);
        var (_, used) = await ProcessorTime.MeasureAsync(async () => await preview.Should().ThrowAsync<InvalidDataException>().WithMessage("*it has no layer_1 table*"));

        used.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static async Task<NetTopologySuite.Features.IFeature> ReadSinglePolygonAsync((double X, double Y)[] ring)
    {
        var files = new ShapefileTestFiles { ShapeType = 5 };
        files.Rows.Add(["weave"]);
        files.Shapes.Add(ShapefileTestFiles.PolygonRecord(ring));
        return (await files.ReadFeaturesAsync()).Should().ContainSingle().Subject;
    }

    private static async Task<NetTopologySuite.Geometries.Geometry?> ReadBandsAsync(int bands)
    {
        var files = new ShapefileTestFiles { ShapeType = 5 };
        files.Rows.Add(["bands"]);
        files.Shapes.Add(ShapefileTestFiles.PolygonRecord([.. DiagonalBandRings.Create(bands).Select(ring => ring.Select(point => ((double)point.X, (double)point.Y)).ToArray())]));
        return (await files.ReadFeaturesAsync()).Should().ContainSingle().Subject.Geometry;
    }

    // One ring of parallel strokes whose envelopes all overlap; only its closing edge crosses them.
    private static (double X, double Y)[] ParallelDiagonals(int strokes)
    {
        const double length = 1_000_000;
        var strokeEnds = Enumerable.Range(0, strokes).SelectMany(stroke =>
        {
            (double, double) bottom = (stroke, 0);
            (double, double) top = (stroke + length, length);
            return stroke % 2 == 0 ? new[] { bottom, top } : [top, bottom];
        });
        return [.. strokeEnds, (strokes, 0.5), (-1, 0.5), (0, 0)];
    }

    // Clockwise.
    private static (double X, double Y)[] Staircase(int steps)
        => [.. Enumerable.Range(0, steps).SelectMany(step => new (double, double)[] { (step, step), (step, step + 1) }), (steps, steps), (steps, 0), (0, 0)];

    private static MemoryStream ArchiveOf(params string[] entryNames)
    {
        var archive = new MemoryStream();
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in entryNames)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.WriteByte(1);
            }
        }

        archive.Position = 0;
        return archive;
    }

    private string GeoPackage(Action<SqliteConnection> change)
    {
        var path = Path.Join(_directory, "data.gpkg");
        GeoPackageTestFiles.Create(path);
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        change(connection);
        return path;
    }

    private static async Task<Honua.Core.Features.FileImport.Abstractions.FilePreview> PreviewGeoPackageAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        return await PreviewImportServiceFactory.Create().PreviewFileAsync(stream, "data.gpkg");
    }

    // No key or index on srs_id, and a long text stored before it.
    private static void ReplaceCoordinateSystems(SqliteConnection connection, int layers, int coordinateSystems)
    {
        Execute(connection, "DROP TABLE gpkg_spatial_ref_sys");
        Execute(connection, "CREATE TABLE gpkg_spatial_ref_sys (srs_name TEXT, definition TEXT, srs_id INTEGER, organization TEXT, organization_coordsys_id INTEGER)");
        Execute(connection, $"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {coordinateSystems})
            INSERT INTO gpkg_spatial_ref_sys SELECT 'srs', hex(zeroblob(1000)), 100000 + i, 'EPSG', 4326 FROM n
            """);
        Execute(connection, $"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {layers})
            INSERT INTO gpkg_contents (table_name, data_type, last_change, srs_id) SELECT 'layer_' || i, 'features', '2026-01-01', 900000 + i FROM n
            """);
        Execute(connection, $"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {layers})
            INSERT INTO gpkg_geometry_columns SELECT 'layer_' || i, 'geom', 'POINT', 900000 + i, 0, 0 FROM n
            """);
    }

    private static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }
}

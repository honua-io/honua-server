// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using FluentAssertions;
using Honua.Core.Features.FileImport.Services.FileGdb;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Features;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed class FileGdbSourceSridTests
{
    private const string StatePlaneName = "NAD_1983_StatePlane_California_III_FIPS_0403_Feet";

    private static readonly string FixturePath = Path.Join(
        AppContext.BaseDirectory, "Features", "Import", "Fixtures", "FileGdb", "stateplane-parcels.gdb.zip");

    [UnitTest]
    public async Task Reader_ProjectedGsrWktWithoutAuthority_LeavesSridUnknownInsteadOf4326()
    {
        using var extracted = ExtractedGdb.Create();

        var layers = FileGdbReader.DiscoverLayers(extracted.GdbPath);
        layers.Should().ContainSingle();
        layers[0].Srid.Should().Be(0, "the reader alone cannot resolve ESRI WKT without an AUTHORITY node");
        layers[0].SpatialReferenceWkt.Should().Contain(StatePlaneName,
            "the layer must expose its WKT so the import service can resolve it");

        var features = new List<IFeature>();
        await foreach (var feature in FileGdbReader.ReadStreamingAsync(extracted.GdbPath, sourceLayer: null, CancellationToken.None))
        {
            features.Add(feature);
        }

        features.Should().HaveCount(2);
        features.Should().OnlyContain(feature => feature.Geometry.SRID == 0,
            "State Plane feet must never be stamped as EPSG:4326 degrees");
        features[0].Geometry.Coordinate.X.Should().BeApproximately(6010000.0, 0.01);
    }

    [UnitTest]
    public async Task Preview_ProjectedGsrWktWithoutAuthority_ResolvesThroughCrsDetectionService()
    {
        var crs = new StatePlaneCrsDetectionService();
        var service = CreateService(crs);

        await using var stream = File.OpenRead(FixturePath);
        var preview = await service.PreviewFileAsync(stream, "stateplane-parcels.gdb.zip");

        crs.PrjInputs.Should().ContainSingle().Which.Should().Contain(StatePlaneName,
            "FileGDB ESRI WKT must be resolved the same way as a shapefile .prj sidecar");
        preview.DetectedSrid.Should().Be(2227);
    }

    [UnitTest]
    public async Task Import_UnresolvableProjectedCrsWithoutSourceSrid_FailsWithSourceSridRequired()
    {
        // NoopCrsDetectionService resolves nothing: the import must refuse instead of
        // silently assuming TargetSrid (4326) for State Plane coordinates.
        var service = CreateService(new NoopCrsDetectionService());

        await using var stream = File.OpenRead(FixturePath);
        var result = await service.ImportFileAsync(new ImportRequest
        {
            FileStream = stream,
            FileName = "stateplane-parcels.gdb.zip",
            TableName = "stateplane_parcels",
            TargetSrid = 4326,
        });

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(ImportValidationErrorCodes.SourceSridRequired, result.ErrorMessage);
    }

    [UnitTest]
    public async Task PreviewAndImport_FeatureClassThatCannotBeRead_WarnWithItsName()
    {
        const string fileName = "stateplane-parcels.gdb.zip";
        const string warning = "File Geodatabase tables that could not be read are left out: parcels.";
        var service = CreateService(new NoopCrsDetectionService());
        var archive = await ArchiveWithCorruptFeatureClassAsync();

        var preview = await service.PreviewFileAsync(new MemoryStream(archive), fileName);
        var result = await service.ImportFileAsync(new ImportRequest
        {
            FileStream = new MemoryStream(archive),
            FileName = fileName,
            TableName = "stateplane_parcels",
        });

        preview.Warnings.Should().Contain(warning);
        result.Success.Should().BeFalse();
        result.Warnings.Should().Contain(warning);
    }

    private static async Task<byte[]> ArchiveWithCorruptFeatureClassAsync()
    {
        using var extracted = ExtractedGdb.Create();
        var layer = FileGdbReader.DiscoverLayers(extracted.GdbPath).Single();
        await File.WriteAllBytesAsync(Path.Join(extracted.GdbPath, $"a{layer.FileNumber:x8}.gdbtable"), [0, 1, 2, 3]);

        using var archive = new MemoryStream();
        await ZipFile.CreateFromDirectoryAsync(extracted.Root, archive);
        return archive.ToArray();
    }

    private static StreamingFileImportService CreateService(ICrsDetectionService crs)
        => new(
            new ThrowingConnectionProvider(),
            crs,
            new TestFileFormatDetectionService(),
            new NoopPerformanceMonitor(),
            NullLogger<StreamingFileImportService>.Instance);

    private sealed class StatePlaneCrsDetectionService : ICrsDetectionService
    {
        public List<string> PrjInputs { get; } = [];

        public Task<int?> DetectFromPrjAsync(string prjContent, CancellationToken cancellationToken = default)
        {
            PrjInputs.Add(prjContent);
            return Task.FromResult<int?>(prjContent.Contains(StatePlaneName, StringComparison.Ordinal) ? 2227 : null);
        }

        public Task<int?> DetectFromWktAsync(string wktContent, CancellationToken cancellationToken = default)
            => DetectFromPrjAsync(wktContent, cancellationToken);

        public int? DetectFromEpsgCode(string epsgCode) => null;

        public Task<int?> DetectFromGeoJsonCrsAsync(string crsObject, CancellationToken cancellationToken = default)
            => Task.FromResult<int?>(null);

        public Task<int?> DetectFromShapefilePrjAsync(string shapefilePath, CancellationToken cancellationToken = default)
            => Task.FromResult<int?>(null);

        public Task<bool> ValidateSridAsync(int srid, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }

    private sealed class ExtractedGdb : IDisposable
    {
        private ExtractedGdb(string root) => Root = root;

        public string Root { get; }

        public string GdbPath => Path.Join(Root, "stateplane_parcels.gdb");

        public static ExtractedGdb Create()
        {
            var root = Path.Join(Path.GetTempPath(), "honua-6114-" + Guid.NewGuid().ToString("N"));
            ZipFile.ExtractToDirectory(FixturePath, root);
            return new ExtractedGdb(root);
        }

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }
}

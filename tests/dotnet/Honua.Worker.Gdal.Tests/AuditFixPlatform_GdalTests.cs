// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed class AuditFixPlatform_GdalTests
{
    [UnitTest]
    public void IMP04_GdalOutputGridGuard_1DExtentExceedingMaxRasterWidth_MustReject()
    {
        var opts = new GdalWorkerOptions
        {
            MaxRasterWidth = 1_000,
            MaxRasterHeight = 1_000,
            MaxRasterPixels = 1_000_000,
            MaxDecodedRasterBytes = 8 * 1024 * 1024
        };

        var admitted = GdalOutputGridGuard.TryAdmitResolution(
            extentX: 1e8,
            extentY: 0d,
            cellSizeX: 0.1,
            cellSizeY: 0.1,
            opts,
            out var error);

        admitted.Should().BeFalse("1D horizontal extent exceeding MaxRasterWidth must be rejected");
        error.Should().Contain("MaxRasterWidth");

        var admittedVertical = GdalOutputGridGuard.TryAdmitResolution(
            extentX: 0d,
            extentY: 1e8,
            cellSizeX: 0.1,
            cellSizeY: 0.1,
            opts,
            out var errorVertical);

        admittedVertical.Should().BeFalse("1D vertical extent exceeding MaxRasterHeight must be rejected");
        errorVertical.Should().Contain("MaxRasterHeight");
    }

    [UnitTest]
    public async Task IMP08_GdalRasterClipJobExecutor_OversizedCutlineExtent_RejectsBeforeGdalWarp()
    {
        var gdalInfoJson = """{"size":[16,16],"geoTransform":[0,1,0,16,0,-1],"bands":[{"band":1}]}""";
        var runner = new ScriptedGdalRunner(tool => tool == "gdalinfo"
            ? new GdalCommandResult { ExitCode = 0, StandardOutput = gdalInfoJson }
            : new GdalCommandResult { ExitCode = 0 });
        var scratch = GdalCli.NewScratch("honua-imp08-clip");
        var opts = GdalJobFactory.Options(scratch, maxRasterPixels: 1_000_000, maxRasterWidth: 1_000);
        opts.CurrentValue.MaxRasterHeight = 1_000;

        var executor = new GdalRasterClipJobExecutor(
            runner,
            opts,
            NullLogger<GdalRasterClipJobExecutor>.Instance);
        try
        {
            var giantPolygon = new GeometryFactory().CreatePolygon(
            [
                new Coordinate(0, 0),
                new Coordinate(100_000, 0),
                new Coordinate(100_000, 100_000),
                new Coordinate(0, 100_000),
                new Coordinate(0, 0)
            ]);
            var job = GdalJobFactory.Job(
                GdalRasterClipJobExecutor.HandledProcessId,
                ("source", GdalCli.RasterBase64("fake-raster")),
                ("boundary", Convert.ToBase64String(new WKBWriter().Write(giantPolygon))));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            runner.Invocations.Select(i => i.Tool).Should().NotContain("gdalwarp");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task IMP08_GdalRasterZonalStatisticsJobExecutor_OversizedZoneCutlineExtent_RejectsBeforeGdalWarp()
    {
        var gdalInfoJson = """{"size":[16,16],"geoTransform":[0,1,0,16,0,-1],"bands":[{"band":1}]}""";
        var runner = new ScriptedGdalRunner(tool => tool == "gdalinfo"
            ? new GdalCommandResult { ExitCode = 0, StandardOutput = gdalInfoJson }
            : new GdalCommandResult { ExitCode = 0 });
        var scratch = GdalCli.NewScratch("honua-imp08-zonal");
        var opts = GdalJobFactory.Options(scratch, maxRasterPixels: 1_000_000, maxRasterWidth: 1_000);
        opts.CurrentValue.MaxRasterHeight = 1_000;

        var executor = new GdalRasterZonalStatisticsJobExecutor(
            runner,
            opts,
            NullLogger<GdalRasterZonalStatisticsJobExecutor>.Instance);
        try
        {
            var zonesGeoJson = """
                {
                  "type": "FeatureCollection",
                  "features": [{
                    "type": "Feature",
                    "properties": { "id": "z1" },
                    "geometry": {
                      "type": "Polygon",
                      "coordinates": [[[0,0],[100000,0],[100000,100000],[0,100000],[0,0]]]
                    }
                  }]
                }
                """;
            var job = GdalJobFactory.Job(
                GdalRasterZonalStatisticsJobExecutor.HandledProcessId,
                ("source", GdalCli.RasterBase64("fake-raster")),
                ("zones", Convert.ToBase64String(Encoding.UTF8.GetBytes(zonesGeoJson))));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            runner.Invocations.Select(i => i.Tool).Should().NotContain("gdalwarp");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task RIMP03_MultidimCoverage_LocalWithoutLocalCoverageRoot_FailsClosedAndDoesNotAccessScratchRoot()
    {
        var scratch = GdalCli.NewScratch("honua-rimp03");
        var opts = GdalJobFactory.Options(scratch);
        opts.CurrentValue.LocalCoverageRoot = null;
        var runner = FakeGdalCommandRunner.Failing(1, "must-not-run");

        var executor = new GdalMultidimCoverageMetadataJobExecutor(
            runner,
            opts,
            NullLogger<GdalMultidimCoverageMetadataJobExecutor>.Instance);
        try
        {
            var job = GdalJobFactory.Job(
                GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
                ("storageProvider", "Local"),
                ("bucket", "."),
                ("objectKey", "victim-op/secret.nc"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            runner.Invocations.Should().BeEmpty("Local storage without LocalCoverageRoot must fail closed before running gdalmdiminfo");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public void RIMP09_GdalVsiPath_IntermediateDirectorySymlink_RejectsExistingAndNonExistentTargets()
    {
        var baseDir = GdalCli.NewScratch("honua-rimp09");
        var allowedRoot = Path.Join(baseDir, "allowed");
        var outsideDir = Path.Join(baseDir, "outside");
        Directory.CreateDirectory(allowedRoot);
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Join(outsideDir, "secret.nc"), "secret");

        var linkDir = Path.Join(allowedRoot, "escape-link");
        Directory.CreateSymbolicLink(linkDir, outsideDir);

        var safeSubDir = Path.Join(allowedRoot, "sub");
        Directory.CreateDirectory(safeSubDir);
        var danglingLeaf = Path.Join(safeSubDir, "dangling-out.tif");
        File.CreateSymbolicLink(danglingLeaf, Path.Join(outsideDir, "nonexistent.tif"));

        var danglingDir = Path.Join(allowedRoot, "dangling-dir");
        Directory.CreateSymbolicLink(danglingDir, Path.Join(outsideDir, "nonexistent-subdir"));

        try
        {
            var existingAct = () => GdalVsiPath.Build(
                CloudStorageProvider.Local,
                "escape-link",
                "secret.nc",
                allowedRoot);
            existingAct.Should().Throw<InvalidOperationException>().WithMessage("*symlink*");

            var nonExistentAct = () => GdalVsiPath.Build(
                CloudStorageProvider.Local,
                "escape-link",
                "new-output.zarr",
                allowedRoot);
            nonExistentAct.Should().Throw<InvalidOperationException>().WithMessage("*symlink*");

            var danglingLeafAct = () => GdalVsiPath.Build(
                CloudStorageProvider.Local,
                "sub",
                "dangling-out.tif",
                allowedRoot);
            danglingLeafAct.Should().Throw<InvalidOperationException>().WithMessage("*symlink*");

            var danglingDirAct = () => GdalVsiPath.Build(
                CloudStorageProvider.Local,
                "dangling-dir",
                "out.tif",
                allowedRoot);
            danglingDirAct.Should().Throw<InvalidOperationException>().WithMessage("*symlink*");
        }
        finally
        {
            GdalCli.CleanupScratch(baseDir);
        }
    }

    private sealed class ScriptedGdalRunner(Func<string, GdalCommandResult> handler) : IGdalCommandRunner
    {
        public List<(string Tool, IReadOnlyList<string> Arguments)> Invocations { get; } = [];

        public Task<GdalCommandResult> RunAsync(
            string tool,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            CancellationToken cancellationToken)
        {
            Invocations.Add((tool, arguments));
            return Task.FromResult(handler(tool));
        }
    }
}

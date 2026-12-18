// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Worker.Gdal.Tests;

public sealed class GdalSecurityWave3Tests
{
    private const string ScratchSuite = "honua-gdal-wave3-security-test";

    // --- GDAL-1: Cutline CRS mismatch ---

    [UnitTest]
    public async Task Gdal1_RasterClip_GeographicCutlineAgainstWebMercatorRaster_RejectsBeforeGdalWarp()
    {
        var runner = new FakeGdalCommandRunner((_, _, _) =>
            throw new InvalidOperationException("gdalwarp must not run when cutline CRS expands beyond output grid caps"));
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var sourceTiff = TiffHeaderBuilder.ClassicGeoTiff(new TiffHeaderBuilder.GeoTiffHeaderSpec
            {
                Width = 2,
                Height = 2,
                OriginX = 0,
                OriginY = 2,
                ScaleX = 1.0,
                ScaleY = 1.0,
                EpsgCode = 3857,
                CrsKind = TiffHeaderBuilder.GeoTiffCrsKind.Projected,
            });
            var boundary = CreateBox(-10, -10, 10, 10, srid: 0);
            var wkb = new WKBWriter().Write(boundary);

            var executor = new GdalRasterClipJobExecutor(
                runner,
                GdalJobFactory.Options(scratch, maxRasterWidth: 4096, maxRasterHeight: 4096),
                NullLogger<GdalRasterClipJobExecutor>.Instance);

            // Both explicit boundarySrid=4326 and omitted SRID (RFC 7946 default EPSG:4326) must be rejected.
            foreach (var includeSrid in new[] { true, false })
            {
                var inputs = new List<(string, string)>
                {
                    ("source", Convert.ToBase64String(sourceTiff)),
                    ("boundary", Convert.ToBase64String(wkb)),
                };
                if (includeSrid)
                {
                    inputs.Add(("boundarySrid", "4326"));
                }

                var job = GdalJobFactory.Job(GdalRasterClipJobExecutor.HandledProcessId, inputs.ToArray());
                var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

                result.Status.Should().Be(ExecutionJobStatus.Failed);
                result.ErrorMessage.Should().Contain("MaxRasterWidth");
            }

            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Gdal1_RasterZonalStatistics_GeographicZoneAgainstWebMercatorRaster_RejectsBeforeGdalWarp()
    {
        var runner = new FakeGdalCommandRunner((_, _, _) =>
            throw new InvalidOperationException("gdalwarp must not run when zone CRS expands beyond output grid caps"));
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var sourceTiff = TiffHeaderBuilder.ClassicGeoTiff(new TiffHeaderBuilder.GeoTiffHeaderSpec
            {
                Width = 2,
                Height = 2,
                OriginX = 0,
                OriginY = 2,
                ScaleX = 1.0,
                ScaleY = 1.0,
                EpsgCode = 3857,
                CrsKind = TiffHeaderBuilder.GeoTiffCrsKind.Projected,
            });
            var zonesGeoJson = """
                {
                  "type": "FeatureCollection",
                  "features": [{
                    "type": "Feature",
                    "properties": { "id": "z1" },
                    "geometry": {
                      "type": "Polygon",
                      "coordinates": [[[-10,-10],[10,-10],[10,10],[-10,10],[-10,-10]]]
                    }
                  }]
                }
                """;

            var executor = new GdalRasterZonalStatisticsJobExecutor(
                runner,
                GdalJobFactory.Options(scratch, maxRasterWidth: 4096, maxRasterHeight: 4096),
                NullLogger<GdalRasterZonalStatisticsJobExecutor>.Instance);
            var job = GdalJobFactory.Job(
                GdalRasterZonalStatisticsJobExecutor.HandledProcessId,
                ("source", Convert.ToBase64String(sourceTiff)),
                ("zones", GdalCli.Base64(zonesGeoJson)));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("MaxRasterWidth");
            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Gdal1_RasterClip_UnsupportedCutlineCrsPair_ProbesVrtAndRejectsOversizedGridBeforeGTiff()
    {
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalinfo")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = FakeGdalCommandRunner.DefaultGdalInfoJson };
            }

            if (tool == "gdalwarp" && args.Contains("VRT"))
            {
                var vrtPath = args[^1];
                File.WriteAllText(
                    vrtPath,
                    """<VRTDataset rasterXSize="500000" rasterYSize="500000"><VRTRasterBand dataType="Byte" band="1" /></VRTDataset>""");
                return new GdalCommandResult { ExitCode = 0 };
            }

            throw new InvalidOperationException("gdalwarp -of GTiff must not run after VRT probe rejects oversized grid");
        });
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var utmTiff = TiffHeaderBuilder.ClassicGeoTiff(new TiffHeaderBuilder.GeoTiffHeaderSpec
            {
                Width = 2,
                Height = 2,
                OriginX = 500_000,
                OriginY = 4_100_002,
                ScaleX = 1.0,
                ScaleY = 1.0,
                EpsgCode = 32633,
                CrsKind = TiffHeaderBuilder.GeoTiffCrsKind.Projected,
            });
            var boundary = CreateBox(14, 36, 16, 38, srid: 4326);
            var job = GdalJobFactory.Job(
                GdalRasterClipJobExecutor.HandledProcessId,
                ("source", Convert.ToBase64String(utmTiff)),
                ("boundary", Convert.ToBase64String(new WKBWriter().Write(boundary))),
                ("boundarySrid", "4326"));
            var executor = new GdalRasterClipJobExecutor(
                runner,
                GdalJobFactory.Options(scratch, maxRasterWidth: 4096, maxRasterHeight: 4096),
                NullLogger<GdalRasterClipJobExecutor>.Instance);

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("MaxRasterWidth");
            runner.Invocations.Where(i => i.Tool == "gdalwarp")
                .Should().ContainSingle()
                .Which.Arguments.Should().ContainInOrder("-of", "VRT");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public void Gdal1_TryParseGdalInfoCrs_ExtractsRootProjectedEpsgIgnoringInnerGeographicBase()
    {
        const string gdalInfoJson = """
            {
              "coordinateSystem": {
                "wkt": "PROJCRS[\"WGS 84 / Pseudo-Mercator\",BASEGEOGCRS[\"WGS 84\",DATUM[\"World Geodetic System 1984\",ELLIPSOID[\"WGS 84\",6378137,298.257223563]],ID[\"EPSG\",4326]],CONVERSION[\"Popular Visualisation Pseudo-Mercator\",METHOD[\"Popular Visualisation Pseudo Mercator\",ID[\"EPSG\",1024]]],CS[Cartesian,2],ID[\"EPSG\",3857]]"
              }
            }
            """;

        var parsed = GdalOutputGridGuard.TryParseGdalInfoCrs(gdalInfoJson, out var hasCrs, out var epsg);

        parsed.Should().BeTrue();
        hasCrs.Should().BeTrue();
        epsg.Should().Be(3857);
    }

    // --- GDAL-2: EvaluateReproject & EvaluateMosaic fail-closed on unsupported CRS pairs & referenced rasters ---

    [UnitTest]
    public void Gdal2_EvaluateReproject_UnsupportedCrsPairAndReferencedSource_FailClosedRequiringProbe()
    {
        var opts = new GdalWorkerOptions
        {
            MaxRasterWidth = 4096,
            MaxRasterHeight = 4096,
            MaxRasterPixels = 16_000_000,
            MaxDecodedRasterBytes = 128L * 1024L * 1024L,
        };
        var polarGeoTiff = TiffHeaderBuilder.ClassicGeoTiff(new TiffHeaderBuilder.GeoTiffHeaderSpec
        {
            Width = 10,
            Height = 10,
            OriginX = -10,
            OriginY = 90,
            ScaleX = 0.1,
            ScaleY = 0.1,
            EpsgCode = 4326,
        });

        var worldMercatorDecision = GdalOutputGridGuard.EvaluateReproject(new GdalOutputGridGuard.ReprojectGridCheck
        {
            Source = GdalRasterInput.Inline(polarGeoTiff),
            SourceSrs = "EPSG:4326",
            TargetSrs = "EPSG:3395",
            Options = opts,
        });
        worldMercatorDecision.IsAdmitted.Should().BeFalse();
        worldMercatorDecision.RequiresProbe.Should().BeTrue();

        var utmDecision = GdalOutputGridGuard.EvaluateReproject(new GdalOutputGridGuard.ReprojectGridCheck
        {
            Source = GdalRasterInput.Inline(polarGeoTiff),
            SourceSrs = "EPSG:4326",
            TargetSrs = "EPSG:32633",
            Options = opts,
        });
        utmDecision.IsAdmitted.Should().BeFalse();
        utmDecision.RequiresProbe.Should().BeTrue();

        var referencedDecision = GdalOutputGridGuard.EvaluateReproject(new GdalOutputGridGuard.ReprojectGridCheck
        {
            Source = GdalRasterInput.Referenced(
                "/vsis3/bucket/polar.tif",
                "etag-1",
                new RasterSourceDimensions(10, 10, 1, 8),
                new RasterSourcePixelScale(0.1, 0.1)),
            SourceSrs = "EPSG:4326",
            TargetSrs = "EPSG:3857",
            Options = opts,
        });
        referencedDecision.IsAdmitted.Should().BeFalse();
        referencedDecision.RequiresProbe.Should().BeTrue();
    }

    [UnitTest]
    public async Task Gdal2_RasterReproject_UnsupportedCrsPair_ProbesVrtAndRejectsOversizedOutputBeforeGTiff()
    {
        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalinfo")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = FakeGdalCommandRunner.DefaultGdalInfoJson };
            }

            if (tool == "gdalwarp" && args.Contains("VRT"))
            {
                File.WriteAllText(
                    args[^1],
                    """<VRTDataset rasterXSize="200000" rasterYSize="200000"><VRTRasterBand dataType="Float32" band="1" /></VRTDataset>""");
                return new GdalCommandResult { ExitCode = 0 };
            }

            throw new InvalidOperationException("gdalwarp -of GTiff must not run after VRT probe rejects oversized output");
        });
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var tiff = TiffHeaderBuilder.ClassicGeoTiff(new TiffHeaderBuilder.GeoTiffHeaderSpec
            {
                Width = 10,
                Height = 10,
                OriginX = -10,
                OriginY = 89.99999,
                ScaleX = 0.1,
                ScaleY = 0.1,
                EpsgCode = 4326,
            });
            var executor = new GdalRasterReprojectJobExecutor(
                runner,
                GdalJobFactory.Options(scratch, maxRasterWidth: 4096, maxRasterHeight: 4096),
                NullLogger<GdalRasterReprojectJobExecutor>.Instance);
            var job = GdalJobFactory.Job(
                GdalRasterReprojectJobExecutor.HandledProcessId,
                ("source", Convert.ToBase64String(tiff)),
                ("sourceSrs", "EPSG:4326"),
                ("targetSrs", "EPSG:3395"));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("MaxRasterWidth");
            runner.Invocations.Where(i => i.Tool == "gdalwarp").Should().ContainSingle().Which.Arguments.Should().ContainInOrder("-of", "VRT");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Gdal2_RasterMosaic_UnsupportedMixedCrsPair_FailsClosedOnOversizedVrtProbe()
    {
        var wgsTile = TiffHeaderBuilder.ClassicGeoTiff(new TiffHeaderBuilder.GeoTiffHeaderSpec
        {
            Width = 2,
            Height = 2,
            OriginX = 0,
            OriginY = 0.00002,
            ScaleX = 1e-5,
            ScaleY = 1e-5,
            EpsgCode = 4326,
        });
        var utmTile = TiffHeaderBuilder.ClassicGeoTiff(new TiffHeaderBuilder.GeoTiffHeaderSpec
        {
            Width = 2,
            Height = 2,
            OriginX = 500_000,
            OriginY = 500_002,
            ScaleX = 1.0,
            ScaleY = 1.0,
            EpsgCode = 32633,
            CrsKind = TiffHeaderBuilder.GeoTiffCrsKind.Projected,
        });

        var decision = GdalOutputGridGuard.EvaluateMosaic([wgsTile, utmTile], new GdalWorkerOptions());
        decision.IsAdmitted.Should().BeFalse();
        decision.RequiresProbe.Should().BeTrue();

        var runner = new FakeGdalCommandRunner((tool, args, _) =>
        {
            if (tool == "gdalinfo")
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = FakeGdalCommandRunner.DefaultGdalInfoJson };
            }

            if (tool == "gdalwarp" && args.Contains("VRT"))
            {
                File.WriteAllText(
                    args[^1],
                    """<VRTDataset rasterXSize="1500000" rasterYSize="1000"><VRTRasterBand dataType="Byte" band="1" /></VRTDataset>""");
                return new GdalCommandResult { ExitCode = 0 };
            }

            throw new InvalidOperationException("gdalwarp -of GTiff must not run after VRT probe rejects oversized mosaic");
        });
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var executor = new GdalRasterMosaicJobExecutor(
                runner,
                GdalJobFactory.Options(scratch, maxRasterWidth: 4096, maxRasterHeight: 4096),
                NullLogger<GdalRasterMosaicJobExecutor>.Instance);
            var encoded = Convert.ToBase64String(wgsTile)
                + GdalRasterMosaicJobExecutor.SourceSeparator
                + Convert.ToBase64String(utmTile);
            var job = GdalJobFactory.Job(GdalRasterMosaicJobExecutor.HandledProcessId, ("sources", encoded));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("MaxRasterWidth");
            runner.Invocations.Where(i => i.Tool == "gdalwarp").Should().ContainSingle().Which.Arguments.Should().ContainInOrder("-of", "VRT");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Gdal1And2_VrtProbeScope_OmitsVrtFromGdalSkipOnlyForAuthorizedProbeInvocation()
    {
        var hardening = new GdalHardeningOptions();
        var normalSkip = GdalRuntimeHardening.BuildEnvironment(hardening, inputReferencesRemoteVsi: false)["GDAL_SKIP"]
            .Split([',', ' '], StringSplitOptions.RemoveEmptyEntries);
        normalSkip.Should().Contain("VRT");
        normalSkip.Should().Contain("OGR_VRT");
        normalSkip.Should().Contain("GDALG");

        var probeSkip = GdalRuntimeHardening.BuildEnvironment(
                hardening, inputReferencesRemoteVsi: false, allowVrtOutputProbe: true)["GDAL_SKIP"]
            .Split([',', ' '], StringSplitOptions.RemoveEmptyEntries);
        probeSkip.Should().NotContain("VRT");
        probeSkip.Should().Contain("OGR_VRT");
        probeSkip.Should().Contain("GDALG");
        probeSkip.Should().Contain("WMS");
        probeSkip.Should().Contain("JP2OpenJPEG");

        var scratch = GdalCli.NewScratch(ScratchSuite);
        Directory.CreateDirectory(scratch);
        try
        {
            var invoker = new RecordingDockerInvoker(args =>
            {
                var outputArg = args[^1];
                if (outputArg.EndsWith(".vrt", StringComparison.OrdinalIgnoreCase))
                {
                    File.WriteAllText(
                        outputArg,
                        """<VRTDataset rasterXSize="16" rasterYSize="16"><VRTRasterBand dataType="Byte" band="1" /></VRTDataset>""");
                }
            });
            var dockerRunner = new DockerGdalCommandRunner(
                invoker,
                Microsoft.Extensions.Options.Options.Create(new GdalContainerExecutionOptions { Image = "honua-gdal:test" }),
                Microsoft.Extensions.Options.Options.Create(hardening),
                Microsoft.Extensions.Options.Options.Create(new AwsS3Options()),
                Microsoft.Extensions.Options.Options.Create(new AzureBlobOptions()),
                NullLogger<DockerGdalCommandRunner>.Instance);

            var workerOpts = GdalJobFactory.Options(scratch).CurrentValue;

            // 1. Normal gdalwarp -of GTiff must keep VRT in GDAL_SKIP.
            await dockerRunner.RunAsync("gdalwarp", ["-of", "GTiff", "in.tif", "out.tif"], scratch, CancellationToken.None);
            invoker.Recorded[^1].Environment!["GDAL_SKIP"]
                .Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Should().Contain("VRT");

            // 2. Unscoped gdalwarp -of VRT (outside GdalOutputGridProbe) must STILL keep VRT in GDAL_SKIP.
            await dockerRunner.RunAsync("gdalwarp", ["-of", "VRT", "in.tif", Path.Join(scratch, "unscoped.vrt")], scratch, CancellationToken.None);
            invoker.Recorded[^1].Environment!["GDAL_SKIP"]
                .Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Should().Contain("VRT");

            // 3. Scoped GdalOutputGridProbe invocation omits ONLY "VRT" and restricts input drivers via -if.
            var probeFailure = await GdalOutputGridProbe.VerifyWarpOutputGridAsync(
                dockerRunner,
                ["-overwrite", "-of", "GTiff", "-t_srs", "EPSG:32633", Path.Join(scratch, "in.tif"), Path.Join(scratch, "out.tif")],
                scratch,
                workerOpts,
                minBytesPerPixel: 1L,
                "Invalid reprojection inputs",
                CancellationToken.None);
            probeFailure.Should().BeNull();
            var probeCall = invoker.Recorded[^1];
            var probeCallSkip = probeCall.Environment!["GDAL_SKIP"].Split([',', ' '], StringSplitOptions.RemoveEmptyEntries);
            probeCallSkip.Should().NotContain("VRT");
            probeCallSkip.Should().Contain("OGR_VRT");
            probeCallSkip.Should().Contain("GDALG");
            probeCall.Arguments.Should().ContainInOrder("-if", "GTiff");
            probeCall.Arguments.Should().ContainInOrder("-of", "VRT");

            // 4. After probe completes, scope is restored and VRT is back in GDAL_SKIP.
            await dockerRunner.RunAsync("gdalwarp", ["-of", "GTiff", "in.tif", "out.tif"], scratch, CancellationToken.None);
            invoker.Recorded[^1].Environment!["GDAL_SKIP"]
                .Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Should().Contain("VRT");

            // 5. Scope refuses mismatched tool or mismatched output path even while active.
            using (GdalVrtProbeScope.AllowForProbeOutput("/tmp/probe-1.vrt"))
            {
                GdalVrtProbeScope.IsAuthorizedProbeInvocation("gdal_translate", ["-of", "VRT", "a.tif", "/tmp/probe-1.vrt"]).Should().BeFalse();
                GdalVrtProbeScope.IsAuthorizedProbeInvocation("gdalwarp", ["-of", "VRT", "a.tif", "/tmp/other.vrt"]).Should().BeFalse();
                GdalVrtProbeScope.IsAuthorizedProbeInvocation("gdalwarp", ["-of", "GTiff", "a.tif", "/tmp/probe-1.vrt"]).Should().BeFalse();
                GdalVrtProbeScope.IsAuthorizedProbeInvocation("gdalwarp", ["-if", "GTiff", "-of", "VRT", "a.tif", "/tmp/probe-1.vrt"]).Should().BeTrue();
            }
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    // --- GDAL-3: Per-zone scratch file cleanup ---

    [UnitTest]
    public async Task Gdal3_RasterZonalStatistics_DeletesPerZoneClippedAndCutlineFilesAfterEachIteration()
    {
        var maxConcurrentClippedFiles = 0;
        var maxConcurrentCutlineFiles = 0;
        var warpCalls = 0;
        var runner = new FakeGdalCommandRunner((tool, args, workingDir) =>
        {
            if (tool == "gdalwarp")
            {
                warpCalls++;
                maxConcurrentCutlineFiles = Math.Max(
                    maxConcurrentCutlineFiles,
                    Directory.GetFiles(workingDir, "cutline-*.geojson").Length);
                maxConcurrentClippedFiles = Math.Max(
                    maxConcurrentClippedFiles,
                    Directory.GetFiles(workingDir, "clipped-*.tif").Length);

                // Zone 2 fails after writing a partial clipped file to exercise the continue branch cleanup too.
                File.WriteAllBytes(args[^1], Encoding.UTF8.GetBytes("clipped-zone-data"));
                if (warpCalls == 2)
                {
                    return new GdalCommandResult { ExitCode = 1, StandardError = "clip failed for zone 2" };
                }

                return new GdalCommandResult { ExitCode = 0 };
            }

            if (tool == "python3")
            {
                return new GdalCommandResult
                {
                    ExitCode = 0,
                    StandardOutput = """{"bands":[{"band":1,"minimum":1.0,"maximum":2.0,"mean":1.5,"stdDev":0.5,"validCount":4}]}""",
                };
            }

            return new GdalCommandResult { ExitCode = 0, StandardOutput = FakeGdalCommandRunner.DefaultGdalInfoJson };
        });

        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            const string zonesGeoJson = """
                {
                  "type": "FeatureCollection",
                  "features": [
                    { "type": "Feature", "properties": { "id": "z1" }, "geometry": { "type": "Polygon", "coordinates": [[[0,0],[1,0],[1,1],[0,1],[0,0]]] } },
                    { "type": "Feature", "properties": { "id": "z2" }, "geometry": { "type": "Polygon", "coordinates": [[[1,0],[2,0],[2,1],[1,1],[1,0]]] } },
                    { "type": "Feature", "properties": { "id": "z3" }, "geometry": { "type": "Polygon", "coordinates": [[[2,0],[3,0],[3,1],[2,1],[2,0]]] } }
                  ]
                }
                """;
            var executor = new GdalRasterZonalStatisticsJobExecutor(
                runner,
                GdalJobFactory.Options(scratch),
                NullLogger<GdalRasterZonalStatisticsJobExecutor>.Instance);
            var job = GdalJobFactory.Job(
                GdalRasterZonalStatisticsJobExecutor.HandledProcessId,
                ("source", GdalCli.RasterBase64("fake-raster")),
                ("zones", GdalCli.Base64(zonesGeoJson)));

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            warpCalls.Should().Be(3);
            maxConcurrentCutlineFiles.Should().Be(1, "previous zone cutline-*.geojson must be deleted before the next iteration");
            maxConcurrentClippedFiles.Should().Be(0, "previous zone clipped-*.tif must be deleted before the next gdalwarp starts");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    // --- GDAL-4: ModelPixelScaleTag early-exit bypassing ModelTransformationTag ---

    [UnitTest]
    public async Task Gdal4_Resample_ZeroOrTiepointlessModelPixelScaleWithModelTransformation_RejectsBeforeGdalWarp()
    {
        var runner = new FakeGdalCommandRunner((_, _, _) =>
            throw new InvalidOperationException("gdalwarp must not run when ModelTransformationTag implies a massive resample grid"));
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var executor = new GdalRasterResampleJobExecutor(
                runner,
                GdalJobFactory.Options(scratch, maxRasterWidth: 4096, maxRasterHeight: 4096),
                NullLogger<GdalRasterResampleJobExecutor>.Instance);

            var zeroScaleWithTransform = BuildClassicTiffWithScaleAndTransform(
                width: 10, height: 10, scaleX: 0.0, scaleY: 0.0, transformScale: 100_000.0);
            var tiepointlessScaleWithTransform = BuildClassicTiffWithScaleAndTransform(
                width: 10, height: 10, scaleX: 1.0, scaleY: 1.0, transformScale: 100_000.0);
            var bigTiffZeroScaleWithTransform = BuildBigTiffWithScaleAndTransform(
                width: 10, height: 10, scaleX: 0.0, scaleY: 0.0, transformScale: 100_000.0);

            foreach (var payload in new[] { zeroScaleWithTransform, tiepointlessScaleWithTransform, bigTiffZeroScaleWithTransform })
            {
                GdalRasterDimensionGuard.ReadGeoTiffPixelScale(payload, out var sx, out var sy);
                sx.Should().Be(100_000.0);
                sy.Should().Be(100_000.0);

                var job = GdalJobFactory.Job(
                    GdalRasterResampleJobExecutor.HandledProcessId,
                    ("source", Convert.ToBase64String(payload)),
                    ("cellSize", "1"));
                var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

                result.Status.Should().Be(ExecutionJobStatus.Failed);
                result.ErrorMessage.Should().Contain("MaxRasterWidth");
            }

            runner.Invocations.Should().BeEmpty();
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    // --- GDAL-5: Unbounded remap count / length and O(N) calc construction ---

    [UnitTest]
    public void Gdal5_RasterReclassify_RejectsExcessiveRemapEntriesAndLength_AndBuildsLinearCalc()
    {
        var tooManyEntries = string.Join(
            ';',
            Enumerable.Range(1, GdalRasterReclassifyJobExecutor.MaxRemapEntries + 1)
                .Select(i => string.Create(CultureInfo.InvariantCulture, $"{i}:{i}")));
        GdalRasterReclassifyJobExecutor.TryBuildCalc(
                tooManyEntries,
                new Dictionary<string, string>(),
                out _,
                out var entriesError)
            .Should().BeFalse();
        entriesError.Should().Contain("maximum");

        var oversizedLength = new string(' ', GdalRasterReclassifyJobExecutor.MaxRemapLength + 1) + "1:2";
        GdalRasterReclassifyJobExecutor.TryBuildCalc(
                oversizedLength,
                new Dictionary<string, string>(),
                out _,
                out var lengthError)
            .Should().BeFalse();
        lengthError.Should().Contain("maximum length");

        GdalRasterReclassifyJobExecutor.TryBuildCalc(
                "0..10:1;10..20:2",
                new Dictionary<string, string> { [GdalWorkerParameterKeys.StepInputPrefix + "defaultValue"] = "99" },
                out var calc,
                out var okError)
            .Should().BeTrue(okError);
        calc.Should().Be("where((A>=0)&(A<10),1,where((A>=10)&(A<20),2,99))");
    }

    // --- GDAL-6: Spectral-index staging timeout classification ---

    [UnitTest]
    public async Task Gdal6_SpectralIndex_RemoteCogStagingTimeout_ReturnsFailedInsteadOfThrowingOce()
    {
        var runner = new BlockingGdalCommandRunner();
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            var opts = GdalJobFactory.Options(scratch);
            opts.CurrentValue.ToolTimeout = TimeSpan.FromMilliseconds(50);

            var executor = new GdalRasterSpectralIndexJobExecutor(
                runner,
                opts,
                NullLogger<GdalRasterSpectralIndexJobExecutor>.Instance);

            var nirDescriptor = new ObjectStoreCogRasterSourceDescriptor
            {
                Provider = CloudStorageProvider.AwsS3,
                StoreReference = "imagery",
                ObjectKey = "nir.tif",
                DeclaredDimensions = new RasterSourceDimensions(16, 16, 1, 16),
                Version = "v1",
                Content = new RasterContentIdentity
                {
                    SizeBytes = 1024,
                    MediaType = "image/tiff",
                    ETag = "etag-nir",
                },
                SecurityContext = new RasterSecurityContextReference
                {
                    TenantId = "tenant-a",
                    AuthorizationSnapshotReference = "catalog:1",
                },
            };

            var job = GdalJobFactory.Job(
                GdalRasterSpectralIndexJobExecutor.HandledProcessId,
                ("index", "NDVI"),
                ("red", GdalCli.RasterBase64("red-raster")));
            var parameters = (Dictionary<string, string>)job.Spec.Parameters;
            parameters[GdalWorkerParameterKeys.StepRasterSourcePrefix + "nir"] =
                RasterSourceJson.Serialize(nirDescriptor);

            var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), CancellationToken.None);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("timed out");
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    private static Polygon CreateBox(double minX, double minY, double maxX, double maxY, int srid)
        => new GeometryFactory(new PrecisionModel(), srid).CreatePolygon(
        [
            new Coordinate(minX, minY),
            new Coordinate(maxX, minY),
            new Coordinate(maxX, maxY),
            new Coordinate(minX, maxY),
            new Coordinate(minX, minY),
        ]);

    private static byte[] BuildClassicTiffWithScaleAndTransform(
        long width,
        long height,
        double scaleX,
        double scaleY,
        double transformScale)
    {
        var bytes = new List<byte> { 0x49, 0x49 };
        WriteU16(bytes, 42);
        WriteU32(bytes, 8);

        const int entryCount = 6;
        long scaleOffset = 8 + 2 + (entryCount * 12) + 4;
        long matrixOffset = scaleOffset + 24;

        WriteU16(bytes, entryCount);
        WriteClassicScalar(bytes, 256, 4, width);
        WriteClassicScalar(bytes, 257, 4, height);
        WriteClassicScalar(bytes, 258, 3, 8);
        WriteClassicScalar(bytes, 277, 3, 1);
        WriteClassicArray(bytes, 33550, 12, 3, scaleOffset);
        WriteClassicArray(bytes, 34264, 12, 16, matrixOffset);
        WriteU32(bytes, 0);

        WriteDouble(bytes, scaleX);
        WriteDouble(bytes, scaleY);
        WriteDouble(bytes, 0d);

        double[] matrix =
        [
            transformScale, 0, 0, 0,
            0, -transformScale, 0, transformScale * height,
            0, 0, 0, 0,
            0, 0, 0, 1,
        ];
        foreach (var d in matrix)
        {
            WriteDouble(bytes, d);
        }

        return bytes.ToArray();
    }

    private static byte[] BuildBigTiffWithScaleAndTransform(
        long width,
        long height,
        double scaleX,
        double scaleY,
        double transformScale)
    {
        var bytes = new List<byte> { 0x49, 0x49 };
        WriteU16(bytes, 43);
        WriteU16(bytes, 8);
        WriteU16(bytes, 0);
        WriteU64(bytes, 16);

        const int entryCount = 6;
        long scaleOffset = 16 + 8 + (entryCount * 20) + 8;
        long matrixOffset = scaleOffset + 24;

        WriteU64(bytes, entryCount);
        WriteBigScalar(bytes, 256, 16, width);
        WriteBigScalar(bytes, 257, 16, height);
        WriteBigScalar(bytes, 258, 3, 8);
        WriteBigScalar(bytes, 277, 3, 1);
        WriteBigArray(bytes, 33550, 12, 3, scaleOffset);
        WriteBigArray(bytes, 34264, 12, 16, matrixOffset);
        WriteU64(bytes, 0);

        WriteDouble(bytes, scaleX);
        WriteDouble(bytes, scaleY);
        WriteDouble(bytes, 0d);

        double[] matrix =
        [
            transformScale, 0, 0, 0,
            0, -transformScale, 0, transformScale * height,
            0, 0, 0, 0,
            0, 0, 0, 1,
        ];
        foreach (var d in matrix)
        {
            WriteDouble(bytes, d);
        }

        return bytes.ToArray();
    }

    private static void WriteClassicScalar(List<byte> bytes, int tag, int type, long value)
    {
        WriteU16(bytes, tag);
        WriteU16(bytes, type);
        WriteU32(bytes, 1);
        if (type == 3)
        {
            WriteU16(bytes, (int)value);
            WriteU16(bytes, 0);
        }
        else
        {
            WriteU32(bytes, value);
        }
    }

    private static void WriteClassicArray(List<byte> bytes, int tag, int type, long count, long offset)
    {
        WriteU16(bytes, tag);
        WriteU16(bytes, type);
        WriteU32(bytes, count);
        WriteU32(bytes, offset);
    }

    private static void WriteBigScalar(List<byte> bytes, int tag, int type, long value)
    {
        WriteU16(bytes, tag);
        WriteU16(bytes, type);
        WriteU64(bytes, 1);
        if (type == 3)
        {
            WriteU16(bytes, (int)value);
            WriteU16(bytes, 0);
            WriteU32(bytes, 0);
        }
        else
        {
            WriteU64(bytes, value);
        }
    }

    private static void WriteBigArray(List<byte> bytes, int tag, int type, long count, long offset)
    {
        WriteU16(bytes, tag);
        WriteU16(bytes, type);
        WriteU64(bytes, count);
        WriteU64(bytes, offset);
    }

    private static void WriteU16(List<byte> bytes, int value)
    {
        bytes.Add((byte)(value & 0xFF));
        bytes.Add((byte)((value >> 8) & 0xFF));
    }

    private static void WriteU32(List<byte> bytes, long value)
    {
        for (var i = 0; i < 4; i++)
        {
            bytes.Add((byte)((value >> (8 * i)) & 0xFF));
        }
    }

    private static void WriteU64(List<byte> bytes, long value)
    {
        for (var i = 0; i < 8; i++)
        {
            bytes.Add((byte)((value >> (8 * i)) & 0xFF));
        }
    }

    private static void WriteDouble(List<byte> bytes, double value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(buf, value);
        foreach (var b in buf)
        {
            bytes.Add(b);
        }
    }

    private sealed class RecordingDockerInvoker(Action<IReadOnlyList<string>>? onRun = null) : IDockerCommandInvoker
    {
        public List<(IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string>? Environment)> Recorded { get; } = [];

        public Task<GdalCommandResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            IReadOnlyDictionary<string, string>? environment,
            CancellationToken cancellationToken)
        {
            Recorded.Add((arguments, environment));
            onRun?.Invoke(arguments);
            return Task.FromResult(new GdalCommandResult { ExitCode = 0 });
        }

        public Task<bool> ImageExistsAsync(string executable, string image, CancellationToken cancellationToken)
            => Task.FromResult(true);
    }

    private sealed class BlockingGdalCommandRunner : IGdalCommandRunner
    {
        public async Task<GdalCommandResult> RunAsync(
            string tool,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return new GdalCommandResult { ExitCode = 0 };
        }
    }
}

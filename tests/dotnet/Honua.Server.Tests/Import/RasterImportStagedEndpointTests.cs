// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Raster.Domain;
using Honua.Import.RasterImport;
using Honua.Server.Tests.Features.StagedUploads;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Import;

[Collection("Database")]
[Protocol(TestProtocols.Admin, TestProtocols.ImageServer, TestProtocols.Wms13)]
[Operation(Operations.Import)]
public sealed partial class RasterImportStagedEndpointTests : IAsyncLifetime
{
    private const string AdminPassword = "staged-raster-import-test-admin";
    private StagedRasterHost _host = null!;

    public async Task InitializeAsync()
    {
        _host = new StagedRasterHost(AdminPassword);
        await _host.InitializeAsync();
    }

    public Task DisposeAsync() => _host.DisposeAsync();

    // protects=large (>50 MiB) resumable staged raster uploads stream with bounded memory, load tiled into PostGIS atomically with overviews+stats, and serve via ImageServer/WMS; fails_when=a >50 MiB upload buffers in web memory, skips pyramids/stats, or fails to serve; no_claim=deployed 1 GB S3 cluster throughput
    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster/staged")]
    [Endpoint("GET /api/v1/admin/import/raster/jobs/{jobId}")]
    public async Task StagedRasterImport_Above50MiB_StreamsWithBoundedMemoryLoadsTiledPostgisAndServesImageServerAndWms()
    {
        var (layerId, serviceName) = await _host.CreateRasterLayerAsync("large_staged");
        using var admin = _host.CreateAdminClient();
        using var uploads = new UploadSessionClient(admin);

        // 1536x1536, 3-band float64 = 54 MiB base (>50 MiB MaxDirectRasterImportSize) + 2x/4x/8x overviews = ~75 MiB tiled GeoTIFF.
        await using var largeTiff = await CreateLargeFloat64FixtureAsync();
        largeTiff.SizeBytes.Should().BeGreaterThan(52_428_800L, "fixture must exceed the 50 MiB direct import ceiling");

        var stagedRef = await UploadFileInPartsAsync(uploads, new UploadPartSpec(largeTiff.FilePath, "large-ortho.tif"));
        var submitBody = BuildLargeStagedSubmitRequest(layerId, stagedRef.Reference);

        var heapBefore = MeasureManagedHeapBytes();
        var submitted = await SubmitStagedImportAsync(admin, submitBody);
        (MeasureManagedHeapBytes() - heapBefore).Should().BeLessThan(largeTiff.SizeBytes / 2, "staging must stream in bounded chunks rather than buffering the 54+ MiB raster");
        (await SubmitStagedImportAsync(admin, submitBody)).JobId.Should().Be(submitted.JobId, "idempotent retries must converge on the same durable job");

        await _host.SimulateWorkerNormalizeAndCompleteAsync(submitted.JobId);
        using var statusResp = await admin.GetAsync($"/api/v1/admin/import/raster/jobs/{submitted.JobId}");
        var completed = await ReadJobStatusAsync(statusResp);
        AssertCompletedLargeRasterStatus(completed, layerId);
        await AssertPostgisRowsAndIdempotentReplayAsync(submitted.JobId, layerId, completed.RasterId!.Value);
        await AssertImageServerAndWmsServePngAsync(admin, serviceName);
    }

    // protects=injected database failure mid-tile-load rolls back atomically with zero visible raster rows; fails_when=partial raster_data or raster_blocks rows remain after failure; no_claim=PostgreSQL crash recovery
    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster/staged")]
    public async Task StagedRasterImport_InjectedDatabaseFailureMidTileLoad_RollsBackAtomicallyWithZeroVisibleRows()
    {
        var (layerId, _) = await _host.CreateRasterLayerAsync("db_fail_staged");
        await using var tiff = await CreateByteFixtureAsync(512);
        var (objectStore, descriptor) = await _host.PutStagedOutputAsync("job-db-fail", tiff.FilePath);

        var loader = _host.CreateFailingPostgisLoader(failOnBlockInsertNumber: 3);
        var loadRequest = new StagedRasterPostgisLoadRequest
        {
            LayerId = layerId,
            Name = "should-rollback",
            SourceJobKey = "gp-output:job-db-fail:raster",
            Descriptor = descriptor,
            OutputStore = objectStore,
            ExplicitSrid = 4326,
            OverviewFactors = [2],
        };

        var act = () => loader.LoadFromStagedObjectAsync(loadRequest, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*injected tile insert failure*");

        var counts = await _host.CountRasterRowsAsync(layerId);
        counts.DataRows.Should().Be(0, "failed tile load must roll back raster_data atomically");
        counts.BlockRows.Should().Be(0, "failed tile load must roll back raster_blocks atomically");
        counts.StatRows.Should().Be(0, "failed tile load must leave zero raster_statistics rows");
    }

    // protects=worker failure and caller cancellation release resumable upload leases, leave zero catalog rows, and allow orphan staging cleanup; fails_when=leases or staging objects leak on failure/cancel; no_claim=S3 lifecycle policies
    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster/staged")]
    [Endpoint("POST /api/v1/admin/import/raster/jobs/{jobId}/cancel")]
    public async Task StagedRasterImport_WorkerFailureAndCancel_ReleaseUploadLeaseAndSweepStagedObjects()
    {
        var (layerId, _) = await _host.CreateRasterLayerAsync("cancel_fail_staged");
        using var admin = _host.CreateAdminClient();
        using var uploads = new UploadSessionClient(admin);
        await using var tiff = await CreateByteFixtureAsync(256);

        var failRef = await UploadFileInPartsAsync(uploads, new UploadPartSpec(tiff.FilePath, "will-fail.tif"));
        var failedJob = await SubmitStagedImportAsync(admin, new RasterImportEndpoints.SubmitStagedRasterImportRequest
        {
            LayerId = layerId,
            Name = "worker-fail-raster",
            StagedReference = failRef.Reference,
            Srid = 4326,
        });
        await _host.SimulateWorkerFailureAsync(failedJob.JobId, "Simulated GDAL worker crash");
        (await _host.CountActiveUploadLeasesAsync(failRef.Reference)).Should().Be(0, "terminal failure must release staged upload lease");

        var swept = await _host.SweepStagedOutputsAsync();
        swept.Should().BeGreaterThanOrEqualTo(1, "failed job staging objects must be reclaimed by orphan sweep");

        var cancelRef = await UploadFileInPartsAsync(uploads, new UploadPartSpec(tiff.FilePath, "will-cancel.tif"));
        var cancelJob = await SubmitStagedImportAsync(admin, new RasterImportEndpoints.SubmitStagedRasterImportRequest
        {
            LayerId = layerId,
            Name = "cancelled-raster",
            StagedReference = cancelRef.Reference,
            Srid = 4326,
        });
        using var cancelResp = await admin.PostAsync($"/api/v1/admin/import/raster/jobs/{cancelJob.JobId}/cancel", null);
        cancelResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var cancelled = (await cancelResp.Content.ReadFromJsonAsync(RasterImportJsonContext.Default.StagedRasterImportJobStatus))!;
        cancelled.Status.Should().Be("Cancelled");
        (await _host.CountActiveUploadLeasesAsync(cancelRef.Reference)).Should().Be(0, "cancelling queued job must release staged upload lease");
        (await _host.CountRasterRowsAsync(layerId)).DataRows.Should().Be(0);
    }

    // protects=cross-caller stagedReference isolation and registered COG object-source submission without reading payload bytes into web memory; fails_when=another caller can claim a staged upload or registered source fails to bind; no_claim=external S3 bucket IAM
    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster/staged")]
    [Endpoint("GET /api/v1/admin/import/raster/jobs/{jobId}")]
    public async Task StagedRasterImport_CrossCallerIsolationAndRegisteredObjectSource_EnforceContracts()
    {
        var (layerId, _) = await _host.CreateRasterLayerAsync("isolation_cog_staged");
        using var adminA = _host.CreateAdminClient();
        using var uploadsA = new UploadSessionClient(adminA);
        await using var tiff = await CreateByteFixtureAsync(256);
        var refA = await UploadFileInPartsAsync(uploadsA, new UploadPartSpec(tiff.FilePath, "owner-a.tif"));

        var secondAdminKey = await _host.CreatePlatformAdminApiKeyAsync();
        using var adminB = _host.CreateClient(secondAdminKey);
        using var stolenAttempt = await adminB.PostAsJsonAsync(
            "/api/v1/admin/import/raster/staged",
            new RasterImportEndpoints.SubmitStagedRasterImportRequest
            {
                LayerId = layerId,
                Name = "stolen-ref",
                StagedReference = refA.Reference,
            },
            RasterImportJsonContext.Default.SubmitStagedRasterImportRequest);
        stolenAttempt.StatusCode.Should().BeOneOf(HttpStatusCode.NotFound, HttpStatusCode.Forbidden);

        var cogId = await _host.RegisterStubCloudCogAsync(layerId, tiff.FilePath);
        await AssertInvalidSidecarSubmissionsRejectedAsync(adminA, (layerId, cogId, refA.Reference));
        var submitted = await SubmitStagedImportAsync(adminA, new RasterImportEndpoints.SubmitStagedRasterImportRequest
        {
            LayerId = layerId,
            Name = "from-registered-cog",
            SourceLayerId = layerId,
            SourceCogRasterId = cogId,
            Target = "postgis",
        });

        submitted.Status.Should().Be("Queued");
        var job = await _host.GetExecutionJobAsync(submitted.JobId);
        job.Should().NotBeNull();
        var sourceJson = job!.Spec.Parameters["honua.geoprocessing.raster_source.source"];
        RasterSourceJson.Deserialize(sourceJson).Should().BeOfType<ObjectStoreCogRasterSourceDescriptor>();
    }

    private static void AssertCompletedLargeRasterStatus(StagedRasterImportJobStatus status, int layerId)
    {
        status.Status.Should().Be("Succeeded");
        status.LayerId.Should().Be(layerId);
        status.RasterId.Should().BeGreaterThan(0);
        status.Width.Should().Be(1536);
        status.Height.Should().Be(1536);
        status.BandCount.Should().Be(3);
        status.Srid.Should().Be(4326);
        status.StatisticsBands.Should().Be(3);
        status.OverviewFactorsBuilt.Should().Contain([2, 4, 8]);
        status.StatusUrl.Should().NotContain("s3://").And.NotContain("/tmp/");
    }

    private async Task AssertPostgisRowsAndIdempotentReplayAsync(string jobId, int layerId, long rasterId)
    {
        var counts = await _host.CountRasterRowsAsync(layerId);
        counts.DataRows.Should().Be(1);
        counts.BlockRows.Should().Be(50, "36 base + 9 (2x) + 4 (4x) + 1 (8x) tiled blocks");
        counts.StatRows.Should().Be(3);
        counts.FootprintRows.Should().Be(1);

        var replayed = await _host.ReplayPostgisRegistrationAsync(jobId);
        replayed.Should().Be(rasterId);
        (await _host.CountRasterRowsAsync(layerId)).DataRows.Should().Be(1, "replayed registration must never duplicate raster_data");
    }

    private static async Task AssertImageServerAndWmsServePngAsync(HttpClient client, string serviceName)
    {
        byte[] pngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        using var exportResp = await client.GetAsync(
            $"/rest/services/{serviceName}/ImageServer/exportImage?bbox=-122.5,37.5,-122.0,38.0&bboxSR=4326&imageSR=4326&size=64,64&format=png&f=image");
        exportResp.StatusCode.Should().Be(HttpStatusCode.OK, await exportResp.Content.ReadAsStringAsync());
        (await exportResp.Content.ReadAsByteArrayAsync()).AsSpan(0, 8).ToArray().Should().Equal(pngMagic);

        using var wmsResp = await client.GetAsync(
            $"/ogc/services/{serviceName}/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS={Uri.EscapeDataString($"{serviceName}:{serviceName}")}&STYLES=&CRS=EPSG:4326&BBOX=37.5,-122.5,38.0,-122.0&WIDTH=64&HEIGHT=64&FORMAT=image/png");
        wmsResp.StatusCode.Should().Be(HttpStatusCode.OK, await wmsResp.Content.ReadAsStringAsync());
        (await wmsResp.Content.ReadAsByteArrayAsync()).AsSpan(0, 8).ToArray().Should().Equal(pngMagic);
    }

    private static Task<TiledGeoTiffFixtureFile> CreateLargeFloat64FixtureAsync()
        => TiledGeoTiffFixtureFile.CreateAsync(new TiledGeoTiffFixtureFile.FixtureImageSpec
        {
            Width = 1536,
            Height = 1536,
            Bands = 3,
            BitsPerSample = 64,
        });

    private static Task<TiledGeoTiffFixtureFile> CreateByteFixtureAsync(int size)
        => TiledGeoTiffFixtureFile.CreateAsync(new TiledGeoTiffFixtureFile.FixtureImageSpec
        {
            Width = size,
            Height = size,
            Bands = 1,
            BitsPerSample = 8,
        });

    private static RasterImportEndpoints.SubmitStagedRasterImportRequest BuildLargeStagedSubmitRequest(
        int layerId,
        string stagedReference) => new()
        {
            LayerId = layerId,
            Name = "large-ortho",
            StagedReference = stagedReference,
            Srid = 4326,
            OverviewFactors = [2, 4],
            Target = "postgis",
            IdempotencyKey = $"large-{Guid.NewGuid():N}",
        };

    private static async Task AssertInvalidSidecarSubmissionsRejectedAsync(
        HttpClient client,
        (int LayerId, long CogId, string StagedReference) target)
    {
        using var remoteSidecarResp = await client.PostAsJsonAsync(
            "/api/v1/admin/import/raster/staged",
            new RasterImportEndpoints.SubmitStagedRasterImportRequest
            {
                LayerId = target.LayerId,
                Name = "cog-with-sidecar",
                SourceLayerId = target.LayerId,
                SourceCogRasterId = target.CogId,
                WorldFileContent = "0.001\n0\n0\n-0.001\n-122.5\n38.0\n",
            },
            RasterImportJsonContext.Default.SubmitStagedRasterImportRequest);
        remoteSidecarResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using var oversizedSidecarResp = await client.PostAsJsonAsync(
            "/api/v1/admin/import/raster/staged",
            new RasterImportEndpoints.SubmitStagedRasterImportRequest
            {
                LayerId = target.LayerId,
                Name = "oversized-prj",
                StagedReference = target.StagedReference,
                PrjFileContent = new string('W', StagedRasterImportConstants.MaxSidecarBytes + 1),
            },
            RasterImportJsonContext.Default.SubmitStagedRasterImportRequest);
        oversizedSidecarResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private static long MeasureManagedHeapBytes()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return GC.GetTotalMemory(forceFullCollection: true);
    }
}

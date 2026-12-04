// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using static Honua.Server.Tests.Import.UploadRequestTestHost;

namespace Honua.Server.Tests.Import;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class ImportUploadIdempotencyTests
{
    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_RetriedWithSameKey_ReturnsFirstResultWithoutAppendingAgain()
    {
        var fixture = await StartAsync();
        try
        {
            var key = Guid.NewGuid().ToString("N");
            var client = new ImportClient(fixture.Client, key);
            var table = $"idem_up_{key[..12]}";
            var file = GeoJson(3);

            using var first = await client.PostAsync(Upload, Form("data.geojson", file, ("TableName", table)));
            var firstBody = await first.Content.ReadAsStringAsync();
            first.StatusCode.Should().Be(HttpStatusCode.OK, firstBody);
            using var retry = await client.PostAsync(Upload, Form("data.geojson", file, ("TableName", table)));

            retry.StatusCode.Should().Be(HttpStatusCode.OK);
            (await retry.Content.ReadAsStringAsync()).Should().Be(firstBody);
            (await DurableImportTestData.CountImportedRowsAsync(fixture, table)).Should().Be(3);

            using var changed = await client.PostAsync(Upload, Form("data.geojson", file, ("TableName", table), ("OverwriteExisting", "true")));
            changed.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await DurableImportTestData.CountImportedRowsAsync(fixture, table)).Should().Be(3);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_RefusedRequest_DoesNotHoldTheKey()
    {
        var fixture = await StartAsync();
        try
        {
            var key = Guid.NewGuid().ToString("N");
            var client = new ImportClient(fixture.Client, key);
            var table = $"idem_fix_{key[..12]}";

            using var refused = await client.PostAsync(Upload, Form("data.geojson", GeoJson(1), ("TableName", table), ("OverwriteExisting", "yes")));
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            using var corrected = await client.PostAsync(Upload, Form("data.geojson", GeoJson(1), ("TableName", table)));

            var body = await corrected.Content.ReadAsStringAsync();
            corrected.StatusCode.Should().Be(HttpStatusCode.OK, body);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster")]
    public async Task Raster_RetriedWithSameKey_ImportsOnce()
    {
        var rasterImportService = Substitute.For<IRasterImportService>();
        rasterImportService.DetectFormat("test.tif").Returns(SupportedRasterFormat.GeoTiff);
        rasterImportService.ImportAsync(Arg.Any<RasterImportRequest>(), Arg.Any<IProgress<RasterImportProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(RasterImportResult.CreateSuccess(
                rasterId: 42, layerId: 1, name: "idem-raster", format: SupportedRasterFormat.GeoTiff, srid: 4326,
                width: 1, height: 1, bandCount: 1, statisticsBands: 1, tilesGenerated: 0, duration: TimeSpan.Zero)));
        var fixture = await StartAsync(services =>
        {
            services.RemoveAll<IRasterImportService>();
            services.AddSingleton(rasterImportService);
        });
        try
        {
            var key = Guid.NewGuid().ToString("N");
            var client = new ImportClient(fixture.Client, key);

            using var first = await client.PostAsync(Raster, RasterForm("idem-raster"));
            var firstBody = await first.Content.ReadAsStringAsync();
            first.StatusCode.Should().Be(HttpStatusCode.OK, firstBody);
            using var retry = await client.PostAsync(Raster, RasterForm("idem-raster"));
            using var changed = await client.PostAsync(Raster, RasterForm("other-raster"));

            (await retry.Content.ReadAsStringAsync()).Should().Be(firstBody);
            changed.StatusCode.Should().Be(HttpStatusCode.Conflict);
            await rasterImportService.Received(1).ImportAsync(
                Arg.Any<RasterImportRequest>(), Arg.Any<IProgress<RasterImportProgress>?>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/tile-package")]
    public async Task TilePackage_RetriedWithSameKey_ReturnsFirstResultAndRefusesADifferentPackageRequest()
    {
        var fixture = await StartAsync();
        try
        {
            var key = Guid.NewGuid().ToString("N");
            var client = new ImportClient(fixture.Client, key);
            var package = TileCachePackageEndpointTests.BuildCompactV2Package([(2, 5, Encoding.ASCII.GetBytes("PNGDATA"))], level: 3);

            using var first = await client.PostAsync(TilePackage + "?tilesetId=idem-demo&fileName=demo.tpkx&dryRun=true", Raw(package));
            var firstBody = await first.Content.ReadAsStringAsync();
            first.StatusCode.Should().Be(HttpStatusCode.OK, firstBody);
            using var retry = await client.PostAsync(TilePackage + "?tilesetId=idem-demo&fileName=demo.tpkx&dryRun=true", Raw(package));
            using var changed = await client.PostAsync(TilePackage + "?tilesetId=idem-other&fileName=demo.tpkx&dryRun=true", Raw(package));

            retry.StatusCode.Should().Be(HttpStatusCode.OK);
            (await retry.Content.ReadAsStringAsync()).Should().Be(firstBody);
            changed.StatusCode.Should().Be(HttpStatusCode.Conflict);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "MultipartFormDataContent owns and disposes its parts.")]
    private static MultipartFormDataContent RasterForm(string name)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(RasterImportEndpointTests.CreateMinimalGeoTiffBytes());
        file.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "file", FileName = "test.tif" };
        form.Add(file);
        form.Add(new StringContent("1"), "layerId");
        form.Add(new StringContent(name), "name");
        return form;
    }

    private static ByteArrayContent Raw(byte[] package)
    {
        var content = new ByteArrayContent(package);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return content;
    }
}
